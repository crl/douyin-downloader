using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using DouyinDownloader.Models;

namespace DouyinDownloader.Services.Parsing;

public sealed class QishuiShareParser(MediaClient media) : IShareParser
{
    private const string Site = "https://www.qishui.com/";
    private const string InvalidPage = "汽水音乐未返回这首歌曲的信息，请重新复制单曲分享链接。";
    private static readonly Regex Links = new(@"https?://[A-Za-z0-9_.~:/?#@!$&*+,;=%-]+", RegexOptions.IgnoreCase);
    private static readonly Regex ShortPath = new(@"\A/s/[A-Za-z0-9_-]+/?\z");
    private static readonly Regex TrackId = new(@"\A[1-9][0-9]{0,19}\z");
    private static readonly Regex RouterState = new(@"<script\b[^>]*>\s*(?:window\.)?_ROUTER_DATA\s*=\s*", RegexOptions.IgnoreCase);

    public bool CanHandle(string text) => TryFindLink(text, out _, out _);

    public async Task<WorkInfo> ParseAsync(string text, CancellationToken cancellationToken = default)
    {
        if (!TryFindLink(text, out var url, out var requestedId))
            throw new MediaException("未找到有效的汽水音乐单曲链接。");

        using var request = media.CreateRequest(url.AbsoluteUri, Site);
        using var response = await media.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new MediaException($"汽水音乐分享页返回 {(int)response.StatusCode}，请检查歌曲是否仍可访问。");

        var finalUrl = response.RequestMessage?.RequestUri ?? url;
        if (!TryIdentify(finalUrl, out var finalId) || finalId is null || (requestedId is not null && requestedId != finalId))
            throw new MediaException("汽水音乐链接未跳转到对应的单曲分享页。");

        var html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ParsePage(html, finalId, finalUrl.GetLeftPart(UriPartial.Path));
    }

    private static bool TryFindLink(string text, out Uri url, out string? trackId)
    {
        url = null!;
        trackId = null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var plain = WebUtility.HtmlDecode(text.Replace(@"\&", "&").Replace(@"\:", ":").Replace(@"\.", "."));
        foreach (Match match in Links.Matches(plain))
        {
            if (!Uri.TryCreate(match.Value.TrimEnd('.', ',', ';', '!'), UriKind.Absolute, out var candidate) ||
                !TryIdentify(candidate, out trackId)) continue;
            url = new UriBuilder(candidate) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            return true;
        }
        return false;
    }

    private static bool TryIdentify(Uri uri, out string? id)
    {
        id = null;
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https") || !uri.IsDefaultPort || uri.UserInfo.Length > 0) return false;
        if (uri.Host == "qishui.douyin.com") return ShortPath.IsMatch(uri.AbsolutePath);
        var path = uri.AbsolutePath.TrimEnd('/');
        if (!((uri.Host is "www.qishui.com" or "qishui.com" && path == "/share/track") ||
              (uri.Host == "music.douyin.com" && path == "/qishui/share/track"))) return false;
        var queryId = HttpUtility.ParseQueryString(uri.Query)["track_id"];
        if (queryId is null || !TrackId.IsMatch(queryId)) return false;
        id = queryId;
        return true;
    }

    private static WorkInfo ParsePage(string html, string trackId, string pagePath)
    {
        var assignment = RouterState.Match(html);
        if (!assignment.Success) throw new MediaException(InvalidPage);
        try
        {
            // The JSON object is followed by executable JavaScript in the same script element.
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(html[(assignment.Index + assignment.Length)..]));
            using var state = JsonDocument.ParseValue(ref reader);
            var page = Field(Field(state.RootElement, "loaderData"), "track_page");
            var selected = Field(page, "audioWithLyricsOption");
            var track = Field(selected, "trackInfo");
            var ids = new[] { Text(page, "track_id"), Text(selected, "track_id"), Text(track, "id") }.OfType<string>().ToArray();
            if (ids.Length == 0 || ids.Any(id => id != trackId) || selected.ValueKind != JsonValueKind.Object ||
                (Number(selected, "status_code") is { } status && status != 0))
                throw new MediaException(InvalidPage);
            var name = Text(selected, "trackName") ?? Text(track, "name") ?? throw new MediaException(InvalidPage);

            return new WorkInfo
            {
                Type = WorkType.Audio,
                AwemeId = trackId,
                Title = name,
                Author = Text(selected, "artistName") ?? "",
                CoverUrl = PublicUrl(Text(selected, "coverURL")),
                MediaReferer = $"{pagePath}?track_id={trackId}",
                Audio = ReadAudio(selected, track)
            };
        }
        catch (JsonException ex)
        {
            throw new MediaException(InvalidPage, ex);
        }
    }

    private static AudioTrackInfo ReadAudio(JsonElement selected, JsonElement track)
    {
        var full = Duration(track, "duration", milliseconds: true) ?? Duration(selected, "duration");
        var vid = Text(selected, "vid");
        var preview = Field(track, "preview");
        var audition = Field(track, "audition_info");
        var offset = Number(selected, "offsetStart");
        var length = Duration(selected, "offsetDuration");
        var matchesPreview = vid is not null && vid == Text(preview, "vid");
        var matchesAudition = vid is not null && vid == Text(audition, "vid");
        var tolerance = TimeSpan.FromMilliseconds(100);
        var coversWholeTrack = offset == 0 && full.HasValue && length >= full.Value - tolerance;
        var shortRange = offset > 0 || (full.HasValue && length < full.Value - tolerance);
        if (!coversWholeTrack && (shortRange || matchesPreview || matchesAudition))
        {
            var start = Number(selected, "previewStart");
            var end = Number(selected, "previewEnd");
            // The page can describe a separate preview even while serving a different recording.
            var sameWindow = start >= 0 && end > start && (offset is { } selectedStart
                ? Math.Abs(start.Value - selectedStart) <= tolerance.TotalSeconds
                : matchesPreview || matchesAudition);
            var clip = length ?? (sameWindow ? FromMilliseconds((end - start) * 1000) : null) ??
                       (matchesPreview ? Duration(preview, "duration", milliseconds: true) : null) ??
                       (matchesAudition ? Duration(audition, "duration_ms", milliseconds: true) : null);
            return new(full, clip, null, "分享页仅提供试听片段，无法获取完整歌曲。");
        }

        if (Field(selected, "hasCopyright").ValueKind == JsonValueKind.False ||
            RestrictedLevel(selected, "group_playable_level") || RestrictedLevel(selected, "group_download_level"))
            return new(full, null, null, "这首歌曲的完整音频受平台权限限制。");
        if (Field(selected, "encrypt").ValueKind is not (JsonValueKind.False or JsonValueKind.Undefined) || Text(selected, "kid") is not null)
            return new(full, null, null, "分享页未提供可确认的无加密音源。");

        var source = PublicUrl(Text(selected, "url"));
        if (source is null) return new(full, null, null, "分享页未提供可下载的完整音源。");
        if (full is null)
            return new(full, null, null, "分享页信息不足，无法确认音源覆盖整首歌曲。");
        // The downloader checks the actual audio duration before publishing a candidate.
        return new(full, null, source, null);
    }

    private static bool RestrictedLevel(JsonElement selected, string name) =>
        Text(selected, name) is { } level && !level.Equals("free", StringComparison.OrdinalIgnoreCase);

    private static string? PublicUrl(string? raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || uri.HostNameType != UriHostNameType.Dns || uri.IsLoopback) return null;
        var host = uri.IdnHost.TrimEnd('.');
        if (!host.Contains('.') || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase)) return null;
        return uri.AbsoluteUri;
    }

    private static JsonElement Field(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement node, string name)
    {
        var field = Field(node, name);
        var value = field.ValueKind switch
        {
            JsonValueKind.String => field.GetString(),
            JsonValueKind.Number => field.GetRawText(),
            _ => null
        };
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static double? Number(JsonElement node, string name) =>
        Field(node, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;

    private static TimeSpan? Duration(JsonElement node, string name, bool milliseconds = false) =>
        FromMilliseconds(Number(node, name) * (milliseconds ? 1 : 1000));

    private static TimeSpan? FromMilliseconds(double? durationMs)
    {
        if (durationMs is null) return null;
        var rounded = Math.Round(durationMs.Value);
        return rounded > 0 && rounded < TimeSpan.MaxValue.TotalMilliseconds ? TimeSpan.FromMilliseconds(rounded) : null;
    }
}
