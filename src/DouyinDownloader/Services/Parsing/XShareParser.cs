using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DouyinDownloader.Models;
using DouyinDownloader.Services;

namespace DouyinDownloader.Services.Parsing;

public sealed class XShareParser : IShareParser, IDisposable
{
    private const string SyndicationUrl = "https://cdn.syndication.twimg.com/tweet-result";
    private const string FxTwitterApi = "https://api.fxtwitter.com";

    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    private static readonly Regex UrlRegex = new(
        @"https?://(?:(?:www|mobile|m)\.)?(?:x|twitter)\.com/[A-Za-z0-9_./?=&%\-]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StatusRegex = new(
        @"/status/(\d+)(?:/video/(\d+))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly HttpClient _http;

    public XShareParser()
    {
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(45)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public bool CanHandle(string text) => TryExtract(text, out _);

    public async Task<WorkInfo> ParseAsync(string text, CancellationToken cancellationToken = default)
    {
        if (!TryExtract(text, out var link))
        {
            throw new MediaException("未在文本中找到 X 视频链接。");
        }

        var token = SyndicationToken(link.Id)
                    ?? throw new MediaException("无法计算 X 视频的访问参数。");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));

        try
        {
            var requestUrl = $"{SyndicationUrl}?id={link.Id}&token={token}&lang=en";
            using var response = await _http.GetAsync(requestUrl, timeout.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token)
                    .ConfigureAwait(false);
                return BuildWork(document.RootElement, link);
            }

            var fxUrl = $"{FxTwitterApi}/i/status/{link.Id}";
            using var fxResponse = await _http.GetAsync(fxUrl, timeout.Token).ConfigureAwait(false);
            if (!fxResponse.IsSuccessStatusCode)
            {
                throw new MediaException($"X 解析接口均不可用（HTTP {(int)response.StatusCode} / {(int)fxResponse.StatusCode}）。");
            }

            await using var fxStream = await fxResponse.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var fxDocument = await JsonDocument.ParseAsync(fxStream, cancellationToken: timeout.Token)
                .ConfigureAwait(false);
            if (!fxDocument.RootElement.TryGetProperty("tweet", out var fxTweet))
            {
                throw new MediaException("备用 X 接口未返回帖子信息。");
            }

            return BuildFxWork(fxTweet, link);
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
            throw new MediaException("X 返回的数据无法解析。", ex);
        }
    }

    public void Dispose() => _http.Dispose();

    private static WorkInfo BuildFxWork(JsonElement tweet, XStatusLink link)
    {
        if (!tweet.TryGetProperty("media", out var media)
            || !media.TryGetProperty("videos", out var videos)
            || videos.ValueKind != JsonValueKind.Array
            || videos.GetArrayLength() == 0)
            throw new MediaException("这条帖子没有可下载的视频。");
        if (link.VideoIndex > videos.GetArrayLength())
            throw new MediaException($"这条帖子没有第 {link.VideoIndex} 个视频。");

        var video = videos[link.VideoIndex - 1];
        var qualities = ReadFxQualities(video);
        if (qualities.Count == 0) throw new MediaException("未找到可下载的 MP4 视频。");
        var author = tweet.TryGetProperty("author", out var authorElement) ? GetString(authorElement, "name") : null;
        return new WorkInfo
        {
            AwemeId = link.Id,
            Title = GetString(tweet, "text") ?? string.Empty,
            Author = author ?? string.Empty,
            Type = WorkType.Video,
            CoverUrl = GetString(video, "thumbnail_url"),
            Qualities = qualities,
            MediaReferer = "https://x.com/"
        };
    }

    private static List<VideoQuality> ReadFxQualities(JsonElement video)
    {
        var result = new List<VideoQuality>();
        if (!video.TryGetProperty("formats", out var formats) || formats.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in formats.EnumerateArray())
        {
            if (!string.Equals(GetString(item, "container"), "mp4", StringComparison.OrdinalIgnoreCase)) continue;
            var url = GetString(item, "url");
            if (string.IsNullOrWhiteSpace(url)) continue;
            var bitrate = item.TryGetProperty("bitrate", out var b) && b.TryGetInt32(out var parsed) ? parsed : 0;
            result.Add(new VideoQuality
            {
                Id = bitrate > 0 ? $"{bitrate / 1000}kbps" : $"mp4-{result.Count + 1}",
                Label = bitrate > 0 ? $"{bitrate / 1000} kbps" : "MP4",
                Rank = bitrate,
                Ratio = "default",
                DirectUrls = [url]
            });
        }
        return result.OrderByDescending(x => x.Rank).ToList();
    }

    internal static string? SyndicationToken(string id)
    {
        if (!double.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            || !double.IsFinite(number)
            || number <= 0)
        {
            return null;
        }

        var rendered = ToRadix36(number / 1e15 * Math.PI);
        var builder = new StringBuilder(rendered.Length);
        foreach (var ch in rendered)
        {
            if (ch is not ('0' or '.'))
            {
                builder.Append(ch);
            }
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    private static WorkInfo BuildWork(JsonElement tweet, XStatusLink link)
    {
        if (string.Equals(GetString(tweet, "__typename"), "TweetTombstone", StringComparison.Ordinal))
        {
            var tombstone = tweet.TryGetProperty("tombstone", out var stone)
                            && stone.TryGetProperty("text", out var textElement)
                            && textElement.TryGetProperty("text", out var textValue)
                ? textValue.GetString()
                : null;
            throw new MediaException(string.IsNullOrWhiteSpace(tombstone)
                ? "这条帖子无法查看，可能已删除、受保护或需要登录。"
                : tombstone);
        }

        var videos = new List<JsonElement>();
        if (tweet.TryGetProperty("mediaDetails", out var media) && media.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in media.EnumerateArray())
            {
                var type = GetString(item, "type");
                if (type is "video" or "animated_gif")
                {
                    videos.Add(item);
                }
            }
        }

        if (videos.Count == 0)
        {
            throw new MediaException("这条帖子没有可下载的视频。");
        }

        if (link.VideoIndex > videos.Count)
        {
            throw new MediaException($"这条帖子没有第 {link.VideoIndex} 个视频。");
        }

        var selected = videos[link.VideoIndex - 1];
        var qualities = ReadQualities(selected);
        if (qualities.Count == 0)
        {
            throw new MediaException("未找到可下载的 MP4 视频。");
        }

        var author = string.Empty;
        if (tweet.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object)
        {
            author = GetString(user, "name") ?? GetString(user, "screen_name") ?? string.Empty;
        }

        var title = (GetString(tweet, "text") ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return new WorkInfo
        {
            AwemeId = videos.Count > 1 ? $"{link.Id}_{link.VideoIndex}" : link.Id,
            Title = title,
            Author = author,
            Type = WorkType.Video,
            CoverUrl = GetString(selected, "media_url_https"),
            Qualities = qualities,
            MediaReferer = "https://x.com/"
        };
    }

    private static List<VideoQuality> ReadQualities(JsonElement media)
    {
        var variants = new List<(int Bitrate, string Url)>();
        if (!media.TryGetProperty("video_info", out var info)
            || !info.TryGetProperty("variants", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        foreach (var item in items.EnumerateArray())
        {
            if (!string.Equals(GetString(item, "content_type"), "video/mp4", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var url = GetString(item, "url");
            if (string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            var bitrate = 0;
            if (item.TryGetProperty("bitrate", out var bitrateElement) && bitrateElement.TryGetInt32(out var parsed))
            {
                bitrate = parsed;
            }

            variants.Add((bitrate, url));
        }

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var qualities = new List<VideoQuality>();
        foreach (var variant in variants.OrderByDescending(item => item.Bitrate))
        {
            var kbps = variant.Bitrate / 1000;
            var id = kbps > 0 ? $"{kbps}kbps" : "gif";
            var unique = id;
            var suffix = 2;
            while (!used.Add(unique))
            {
                unique = $"{id}-{suffix++}";
            }

            qualities.Add(new VideoQuality
            {
                Id = unique,
                Label = kbps > 0 ? $"{kbps} kbps" : "GIF",
                Rank = variant.Bitrate,
                Ratio = unique,
                DirectUrls = [variant.Url]
            });
        }

        return qualities;
    }

    private static bool TryExtract(string text, out XStatusLink link)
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

        var status = StatusRegex.Match(match.Value);
        if (!status.Success)
        {
            return false;
        }

        var index = 1;
        if (status.Groups[2].Success
            && int.TryParse(status.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0)
        {
            index = parsed;
        }

        link = new XStatusLink(status.Groups[1].Value, index);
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

        return value.GetString();
    }

    /// <summary>
    /// Matches JavaScript <c>Number.toString(36)</c> for the embed widget token.
    /// </summary>
    private static string ToRadix36(double value)
    {
        const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";

        static double NextUp(double current)
            => BitConverter.UInt64BitsToDouble(BitConverter.DoubleToUInt64Bits(current) + 1);

        var integer = Math.Truncate(value);
        var fraction = value - integer;
        var delta = Math.Max(0.5 * (NextUp(value) - value), NextUp(0));
        var fracDigits = new List<int>();
        if (fraction >= delta)
        {
            while (true)
            {
                fraction *= 36;
                delta *= 36;
                var digit = (int)fraction;
                fracDigits.Add(digit);
                fraction -= digit;
                if ((fraction > 0.5 || (fraction == 0.5 && (digit & 1) == 1)) && fraction + delta > 1)
                {
                    while (true)
                    {
                        if (fracDigits.Count == 0)
                        {
                            integer += 1;
                            break;
                        }

                        var previous = fracDigits[^1];
                        fracDigits.RemoveAt(fracDigits.Count - 1);
                        if (previous + 1 < 36)
                        {
                            fracDigits.Add(previous + 1);
                            break;
                        }
                    }

                    break;
                }

                if (fraction < delta)
                {
                    break;
                }
            }
        }

        var intChars = new List<char>();
        if (integer < 1)
        {
            intChars.Add('0');
        }

        while (integer >= 1)
        {
            intChars.Add(digits[(int)(integer % 36)]);
            integer = Math.Truncate(integer / 36);
        }

        intChars.Reverse();
        var builder = new StringBuilder(intChars.Count + fracDigits.Count + 1);
        foreach (var ch in intChars)
        {
            builder.Append(ch);
        }

        if (fracDigits.Count > 0)
        {
            builder.Append('.');
            foreach (var digit in fracDigits)
            {
                builder.Append(digits[digit]);
            }
        }

        return builder.ToString();
    }

    private readonly record struct XStatusLink(string Id, int VideoIndex);
}
