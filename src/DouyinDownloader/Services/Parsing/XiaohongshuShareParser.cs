using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using DouyinDownloader.Models;
using DouyinDownloader.Services;

namespace DouyinDownloader.Services.Parsing;

public sealed class XiaohongshuShareParser : IShareParser, IDisposable
{
    private const string MediaReferer = "https://www.xiaohongshu.com/";

    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    private static readonly Regex UrlRegex = new(
        @"https?://(?:www\.)?xiaohongshu\.com/(?:explore|discovery/item)/([0-9a-fA-F]+)(?:\?[A-Za-z0-9\-._~%!$&'()*+,;=:@/?]*)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UndefinedRegex = new(
        @"\bundefined\b",
        RegexOptions.Compiled);

    private readonly HttpClient _http;

    public XiaohongshuShareParser()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All
        };
        _http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(45)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        _http.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml");
        _http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9,en;q=0.8");
    }

    public bool CanHandle(string text) => TryExtract(text, out _);

    public async Task<WorkInfo> ParseAsync(string text, CancellationToken cancellationToken = default)
    {
        if (!TryExtract(text, out var link))
        {
            throw new MediaException("未在文本中找到小红书链接。");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, link.Url);
            request.Headers.Referrer = new Uri(MediaReferer);
            using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new MediaException($"解析小红书笔记失败（HTTP {(int)response.StatusCode}）。");
            }

            var html = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            var state = ExtractInitialState(html);
            var note = FindNote(state, link.NoteId)
                       ?? throw new MediaException("链接可能已失效，请重新复制小红书分享文案。");
            return BuildWork(note, link.NoteId);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MediaException("解析超时，请检查网络后重试。");
        }
        catch (HttpRequestException ex)
        {
            throw new MediaException("网络请求失败，请检查网络后重试。", ex);
        }
        catch (JsonException ex)
        {
            throw new MediaException("小红书页面数据无法解析，请重新复制分享文案。", ex);
        }
    }

    public void Dispose() => _http.Dispose();

    private static WorkInfo BuildWork(JsonElement note, string noteId)
    {
        var images = ReadImages(note);
        var qualities = ReadQualities(note);
        var title = GetString(note, "title");
        if (string.IsNullOrWhiteSpace(title))
        {
            title = GetString(note, "desc") ?? string.Empty;
        }

        title = title.Replace('\r', ' ').Replace('\n', ' ').Trim();
        var author = string.Empty;
        if (note.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object)
        {
            author = GetString(user, "nickname") ?? string.Empty;
        }

        var cover = images.Count > 0 ? images[0] : null;
        if (qualities.Count > 0)
        {
            return new WorkInfo
            {
                AwemeId = noteId,
                Title = title,
                Author = author,
                Type = WorkType.Video,
                CoverUrl = cover,
                Qualities = qualities,
                MediaReferer = MediaReferer
            };
        }

        if (images.Count > 0)
        {
            return new WorkInfo
            {
                AwemeId = noteId,
                Title = title,
                Author = author,
                Type = WorkType.Gallery,
                CoverUrl = cover,
                ImageUrls = images,
                MediaReferer = MediaReferer
            };
        }

        throw new MediaException("这条笔记没有可下载的视频或图片。");
    }

    private static List<VideoQuality> ReadQualities(JsonElement note)
    {
        if (!note.TryGetProperty("video", out var video)
            || video.ValueKind != JsonValueKind.Object
            || !video.TryGetProperty("media", out var media)
            || media.ValueKind != JsonValueKind.Object
            || !media.TryGetProperty("stream", out var stream)
            || stream.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var collected = new List<(int Rank, string Label, string Url)>();
        foreach (var codec in new[] { "h264", "h265", "av1" })
        {
            if (!stream.TryGetProperty(codec, out var items) || items.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var item in items.EnumerateArray())
            {
                var url = NormalizeUrl(GetString(item, "masterUrl"));
                if (string.IsNullOrWhiteSpace(url))
                {
                    continue;
                }

                var height = GetInt(item, "height");
                var bitrate = GetInt(item, "videoBitrate");
                if (bitrate <= 0)
                {
                    bitrate = GetInt(item, "avgBitrate");
                }

                var qualityType = GetString(item, "qualityType");
                var label = height > 0
                    ? $"{height}p"
                    : string.IsNullOrWhiteSpace(qualityType) ? "原画" : qualityType;
                var rank = height > 0 ? height : Math.Max(bitrate, 0);
                collected.Add((rank, label, url));
            }
        }

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var qualities = new List<VideoQuality>();
        foreach (var item in collected.OrderByDescending(entry => entry.Rank))
        {
            var id = item.Label;
            var unique = id;
            var suffix = 2;
            while (!used.Add(unique))
            {
                unique = $"{id}-{suffix++}";
            }

            qualities.Add(new VideoQuality
            {
                Id = unique,
                Label = item.Label,
                Rank = item.Rank,
                Ratio = unique,
                DirectUrls = [item.Url]
            });
        }

        return qualities;
    }

    private static List<string> ReadImages(JsonElement note)
    {
        var urls = new List<string>();
        if (!note.TryGetProperty("imageList", out var images) || images.ValueKind != JsonValueKind.Array)
        {
            return urls;
        }

        foreach (var image in images.EnumerateArray())
        {
            string? url = null;
            foreach (var name in new[] { "urlDefault", "url", "urlPre" })
            {
                url = NormalizeUrl(GetString(image, name));
                if (!string.IsNullOrWhiteSpace(url))
                {
                    break;
                }
            }

            if (!string.IsNullOrWhiteSpace(url) && !urls.Contains(url, StringComparer.Ordinal))
            {
                urls.Add(url);
            }
        }

        return urls;
    }

    private static JsonElement? FindNote(JsonElement state, string noteId)
    {
        if (!state.TryGetProperty("note", out var noteRoot)
            || noteRoot.ValueKind != JsonValueKind.Object
            || !noteRoot.TryGetProperty("noteDetailMap", out var map)
            || map.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (map.TryGetProperty(noteId, out var matched))
        {
            var note = UnwrapNote(matched);
            if (note is not null)
            {
                return note;
            }
        }

        foreach (var item in map.EnumerateObject())
        {
            var note = UnwrapNote(item.Value);
            if (note is null)
            {
                continue;
            }

            var id = GetString(note.Value, "noteId") ?? GetString(note.Value, "id");
            if (string.Equals(id, noteId, StringComparison.OrdinalIgnoreCase))
            {
                return note;
            }
        }

        return null;
    }

    private static JsonElement? UnwrapNote(JsonElement detail)
    {
        if (detail.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (detail.TryGetProperty("note", out var note) && note.ValueKind == JsonValueKind.Object)
        {
            return note;
        }

        if (detail.TryGetProperty("noteId", out _) || detail.TryGetProperty("imageList", out _))
        {
            return detail;
        }

        return null;
    }

    private static JsonElement ExtractInitialState(string html)
    {
        const string marker = "window.__INITIAL_STATE__";
        var markerIndex = html.IndexOf(marker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            throw new MediaException("链接可能已失效，请重新复制小红书分享文案。");
        }

        var equalIndex = html.IndexOf('=', markerIndex + marker.Length);
        if (equalIndex < 0)
        {
            throw new MediaException("链接可能已失效，请重新复制小红书分享文案。");
        }

        var jsonStart = equalIndex + 1;
        var scriptEnd = html.IndexOf("</script>", jsonStart, StringComparison.OrdinalIgnoreCase);
        if (scriptEnd < 0)
        {
            throw new MediaException("小红书页面数据无法解析，请重新复制分享文案。");
        }

        var raw = html[jsonStart..scriptEnd].Trim().TrimEnd(';').Trim();
        raw = WebUtility.HtmlDecode(raw);
        raw = UndefinedRegex.Replace(raw, "null");
        using var document = JsonDocument.Parse(raw);
        return document.RootElement.Clone();
    }

    private static bool TryExtract(string text, out XhsLink link)
    {
        link = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var match = UrlRegex.Match(text);
        if (!match.Success)
        {
            return false;
        }

        link = new XhsLink(match.Value, match.Groups[1].Value);
        return true;
    }

    private static string? GetString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static int GetInt(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return 0;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String
               && int.TryParse(value.GetString(), out var parsed)
            ? parsed
            : 0;
    }

    private static string? NormalizeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        return url.StartsWith("//", StringComparison.Ordinal) ? "https:" + url : url;
    }

    private readonly record struct XhsLink(string Url, string NoteId);
}
