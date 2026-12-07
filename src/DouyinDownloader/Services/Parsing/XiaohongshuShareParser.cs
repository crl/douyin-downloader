using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DouyinDownloader.Models;

namespace DouyinDownloader.Services.Parsing;

public sealed class XiaohongshuShareParser : IShareParser, IDisposable
{
    private const string Site = "https://www.xiaohongshu.com/";
    private const string Unavailable = "小红书未返回这篇笔记的公开内容。请确认笔记仍然可见，并重新复制完整的分享链接。";

    private static readonly Regex WebLinks = new(
        @"https?://[A-Za-z0-9_.~:/?#@!$&*+,;=%-]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NotePath = new(
        @"\A/(?:explore|discovery/item)/([0-9a-fA-F]{24})/?\z", RegexOptions.Compiled);
    private static readonly Regex StateAssignment = new(
        @"window\s*\.\s*__(?:INITIAL_STATE|SETUP_SERVER_STATE)__\s*=\s*", RegexOptions.Compiled);
    private static readonly Regex JavaScriptValues = new(
        @"""(?:[^""\\]|\\.)*""|\bundefined\b", RegexOptions.Compiled);

    private readonly HttpClient _http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(45) };

    public XiaohongshuShareParser()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(MediaClient.UserAgent);
        _http.DefaultRequestHeaders.Referrer = new Uri(Site);
        _http.DefaultRequestHeaders.Accept.ParseAdd("text/html");
    }

    public bool CanHandle(string text) => TryExtract(text, out _, out _);

    internal static bool TryExtract(string text, out Uri url, out string noteId)
    {
        url = null!;
        noteId = "";
        if (string.IsNullOrWhiteSpace(text)) return false;

        // Links pasted from Markdown may escape the colon, hostname dots and ampersands.
        var plain = WebUtility.HtmlDecode(text.Replace(@"\:", ":").Replace(@"\.", ".").Replace(@"\&", "&"));
        foreach (Match match in WebLinks.Matches(plain))
        {
            if (!Uri.TryCreate(match.Value.TrimEnd('.', ',', ';', '!'), UriKind.Absolute, out var candidate)
                || !IsSiteUri(candidate))
            {
                continue;
            }

            var path = NotePath.Match(candidate.AbsolutePath);
            if (!path.Success) continue;
            url = new UriBuilder(candidate) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            noteId = path.Groups[1].Value;
            return true;
        }
        return false;
    }

    public async Task<WorkInfo> ParseAsync(string text, CancellationToken cancellationToken = default)
    {
        if (!TryExtract(text, out var url, out var noteId))
            throw new MediaException("未找到有效的小红书笔记链接。");

        try
        {
            for (var redirects = 0; redirects <= 5; redirects++)
            {
                using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    var location = response.Headers.Location;
                    if (location is null || !Uri.TryCreate(url, location, out var next) || !IsSiteUri(next))
                        throw new MediaException(Unavailable);
                    if (next.AbsolutePath.StartsWith("/login", StringComparison.OrdinalIgnoreCase))
                        throw new MediaException("小红书要求登录后查看这篇笔记。请确认分享的是可公开访问的笔记。");
                    var nextId = NotePath.Match(next.AbsolutePath);
                    if (!nextId.Success || !string.Equals(nextId.Groups[1].Value, noteId, StringComparison.OrdinalIgnoreCase))
                        throw new MediaException(Unavailable);
                    url = next;
                    continue;
                }
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    or HttpStatusCode.NotFound or HttpStatusCode.Gone)
                    throw new MediaException(Unavailable);
                if (!response.IsSuccessStatusCode)
                    throw new MediaException($"解析小红书笔记失败（HTTP {(int)response.StatusCode}）。");

                var html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return ParsePage(html, noteId);
            }
            throw new MediaException("小红书笔记重定向次数过多，请重新复制分享链接。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MediaException("解析小红书笔记超时，请检查网络后重试。");
        }
        catch (HttpRequestException ex)
        {
            throw new MediaException("无法连接小红书，请检查网络后重试。", ex);
        }
    }

    public void Dispose() => _http.Dispose();

    private static bool IsSiteUri(Uri uri) =>
        uri.Scheme is "http" or "https" && uri.Host is "www.xiaohongshu.com" or "xiaohongshu.com"
        && uri.UserInfo.Length == 0 && uri.IsDefaultPort;

    internal static WorkInfo ParsePage(string html, string noteId)
    {
        foreach (Match assignment in StateAssignment.Matches(html))
        {
            var start = assignment.Index + assignment.Length;
            var end = html.IndexOf("</script", start, StringComparison.OrdinalIgnoreCase);
            if (end < 0) continue;
            var script = html[start..end];
            // The state is JSON apart from bare JS undefined values. Preserve quoted text verbatim.
            if (script.Contains("undefined", StringComparison.Ordinal))
                script = JavaScriptValues.Replace(script, m => m.Value == "undefined" ? "null" : m.Value);

            try
            {
                var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(script));
                using var state = JsonDocument.ParseValue(ref reader);
                var root = state.RootElement;
                var entry = Field(Field(Field(root, "note"), "noteDetailMap"), noteId);
                var note = Field(entry, "note");
                if (note.ValueKind == JsonValueKind.Object &&
                    (StringField(note, "noteId") is null || IsRequestedNote(note, noteId)))
                    return BuildWork(note, noteId);

                var mobileNote = Field(Field(Field(root, "noteData"), "data"), "noteData");
                if (IsRequestedNote(mobileNote, noteId)) return BuildWork(mobileNote, noteId);
                var serverNote = Field(Field(root, "LAUNCHER_SSR_STORE_PAGE_DATA"), "noteData");
                if (IsRequestedNote(serverNote, noteId)) return BuildWork(serverNote, noteId);
            }
            catch (JsonException)
            {
                // The mobile page can contain a second, independently usable state assignment.
            }
        }
        throw new MediaException(Unavailable);
    }

    private static bool IsRequestedNote(JsonElement note, string noteId) =>
        string.Equals(StringField(note, "noteId"), noteId, StringComparison.OrdinalIgnoreCase);

    private static WorkInfo BuildWork(JsonElement note, string noteId)
    {
        var title = StringField(note, "title");
        var user = Field(note, "user");
        var images = Items(Field(note, "imageList")).Select(ImageUrl).ToList();
        var cover = images.FirstOrDefault() ?? ImageUrl(Field(note, "cover"));
        var isVideo = StringField(note, "type") == "video";
        var qualities = isVideo ? VideoQualities(Field(note, "video")) : [];
        if (isVideo && qualities.Count == 0)
            throw new MediaException("这篇小红书视频笔记没有可下载的 MP4 地址。");
        if (!isVideo && (images.Count == 0 || images.Any(url => url is null)))
            throw new MediaException("小红书未提供这篇图文笔记的完整图片地址，请重新复制分享链接。");

        return new WorkInfo
        {
            AwemeId = noteId,
            Title = string.IsNullOrWhiteSpace(title) ? StringField(note, "desc") ?? "" : title,
            Author = StringField(user, "nickName") ?? StringField(user, "nickname") ?? "",
            Type = isVideo ? WorkType.Video : WorkType.Gallery,
            CoverUrl = cover,
            ImageUrls = isVideo ? [] : images.Select(url => url!).ToArray(),
            Qualities = qualities,
            MediaReferer = Site
        };
    }

    private static string? ImageUrl(JsonElement image)
    {
        var variants = Items(Field(image, "infoList"));
        var preferred = variants.FirstOrDefault(v => StringField(v, "imageScene") is "H5_DTL" or "WB_DFT");
        return MediaUrl(StringField(image, "urlDefault")) ?? MediaUrl(StringField(preferred, "url"))
            ?? MediaUrl(StringField(image, "url"))
            ?? variants.Select(v => MediaUrl(StringField(v, "url"))).FirstOrDefault(url => url is not null)
            ?? MediaUrl(StringField(image, "urlPre"));
    }

    private static List<VideoQuality> VideoQualities(JsonElement video)
    {
        var streams = Field(Field(video, "media"), "stream");
        var qualities = new Dictionary<string, VideoQuality>();
        // Prefer H.264 for playback, retaining equivalent streams and CDN backups for retries.
        foreach (var codec in new[] { "h264", "h265", "av1", "h266" })
        {
            foreach (var stream in Items(Field(streams, codec)))
            {
                var format = StringField(stream, "format");
                if (format is not null && !string.Equals(format, "mp4", StringComparison.OrdinalIgnoreCase))
                    continue;
                var urls = Items(Field(stream, "backupUrls")).Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() : null)
                    .Prepend(StringField(stream, "masterUrl")).Select(MediaUrl).OfType<string>()
                    .Where(url => !new Uri(url).AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.Ordinal).ToArray();
                if (urls.Length == 0) continue;

                var width = IntField(stream, "width");
                var height = IntField(stream, "height");
                var rank = width > 0 && height > 0 ? Math.Min(width, height) : Math.Max(width, height);
                var id = rank > 0 ? $"{rank}p" : "默认";
                var quality = new VideoQuality
                {
                    Id = id, Label = id, Rank = rank, Ratio = id, Width = width, Height = height,
                    DirectUrls = urls,
                    SizeBytes = Field(stream, "size") is { ValueKind: JsonValueKind.Number } size
                                && size.TryGetInt64(out var bytes) && bytes > 0 ? bytes : null
                };
                qualities[id] = qualities.TryGetValue(id, out var existing) ? existing.MergeFrom(quality) : quality;
            }
        }
        return qualities.Values.OrderByDescending(q => q.Rank).ToList();
    }

    private static string? MediaUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (value.StartsWith("//", StringComparison.Ordinal)) value = "https:" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || !uri.IsDefaultPort || uri.UserInfo.Length != 0
            || !(uri.Host.EndsWith(".xhscdn.com", StringComparison.OrdinalIgnoreCase)
                 || uri.Host.EndsWith(".xiaohongshu.com", StringComparison.OrdinalIgnoreCase)))
            return null;
        return uri.Scheme == "http" ? new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri.AbsoluteUri : uri.AbsoluteUri;
    }

    private static JsonElement Field(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var field) ? field : default;

    private static string? StringField(JsonElement element, string name) =>
        Field(element, name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;

    private static int IntField(JsonElement element, string name) =>
        Field(element, name) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt32(out var value) ? value : 0;

    private static IEnumerable<JsonElement> Items(JsonElement element) =>
        element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : [];
}
