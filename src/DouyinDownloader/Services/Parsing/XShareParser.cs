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
        @"/status/([0-9]+)(?:/(video|photo)/([0-9]+))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DimensionsRegex = new(
        @"/([1-9][0-9]{0,4})x([1-9][0-9]{0,4})/",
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
            throw new MediaException("未在文本中找到 X 帖子链接。");
        }

        var token = SyndicationToken(link.Id)
                    ?? throw new MediaException("无法计算 X 帖子的访问参数。");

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
            if (fxDocument.RootElement.ValueKind != JsonValueKind.Object
                || !fxDocument.RootElement.TryGetProperty("tweet", out var fxTweet)
                || fxTweet.ValueKind != JsonValueKind.Object)
            {
                throw new MediaException("备用 X 接口未返回帖子信息。");
            }

            return BuildWork(fxTweet, link);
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

        var media = ReadMedia(tweet);
        var photos = media.Where(IsPhoto).ToList();
        var videos = media.Where(item => GetString(item, "type") is "video" or "gif" or "animated_gif")
            .Except(photos).ToList();
        if (photos.Count == 0 && videos.Count == 0)
        {
            throw new MediaException("这条帖子没有可下载的图片或视频。");
        }

        if (!tweet.TryGetProperty("user", out var user))
        {
            tweet.TryGetProperty("author", out user);
        }

        var author = GetString(user, "name") ?? GetString(user, "screen_name") ?? string.Empty;
        var title = (GetString(tweet, "text") ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (link.IsPhoto || videos.Count == 0)
        {
            var selectedPhotos = link.Index is { } index
                ? new[] { SelectMedia(media, photos, index, "张图片") }
                : photos.ToArray();
            var urls = selectedPhotos.Select(OriginalPhotoUrl).ToArray();
            return new WorkInfo
            {
                AwemeId = link.Index is not null && photos.Count > 1 ? $"{link.Id}_photo_{link.Index}" : link.Id,
                Title = title,
                Author = author,
                Type = WorkType.Gallery,
                CoverUrl = GetPhotoUrl(selectedPhotos[0]),
                ImageUrls = urls,
                MediaReferer = "https://x.com/"
            };
        }

        var videoIndex = link.Index ?? 1;
        var selected = SelectMedia(media, videos, videoIndex, "个视频");
        var qualities = ReadQualities(selected);
        if (qualities.Count == 0)
        {
            throw new MediaException("未找到可下载的 MP4 视频。");
        }

        var animated = GetString(selected, "type") is "gif" or "animated_gif";
        return new WorkInfo
        {
            AwemeId = videos.Count > 1 ? $"{link.Id}_{videoIndex}" : link.Id,
            Title = title,
            Author = author,
            Type = animated ? WorkType.Animation : WorkType.Video,
            CoverUrl = GetString(selected, "media_url_https") ?? GetString(selected, "thumbnail_url"),
            Qualities = qualities,
            MediaReferer = "https://x.com/"
        };
    }

    private static List<JsonElement> ReadMedia(JsonElement tweet)
    {
        // Both providers expose an ordered list. Older responses split photos and videos.
        var details = ReadArray(tweet, "mediaDetails");
        if (details.Count > 0) return details;
        if (!tweet.TryGetProperty("media", out var media) || media.ValueKind != JsonValueKind.Object)
            return ReadArray(tweet, "photos");

        var all = ReadArray(media, "all");
        return all.Count > 0 ? all : [.. ReadArray(media, "photos"), .. ReadArray(media, "videos")];
    }

    private static List<JsonElement> ReadArray(JsonElement parent, string key)
        => parent.TryGetProperty(key, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object).ToList()
            : [];

    private static JsonElement SelectMedia(List<JsonElement> all, List<JsonElement> candidates, int index, string unit)
    {
        // X can number a mixed post by position in the whole post, or within one media type.
        if (index <= all.Count && candidates.Contains(all[index - 1])) return all[index - 1];
        if (index <= candidates.Count) return candidates[index - 1];
        throw new MediaException($"这条帖子没有第 {index} {unit}。");
    }

    private static bool IsPhoto(JsonElement item)
        => GetString(item, "type") == "photo"
           || (GetString(item, "type") is null or "gif" && GetPhotoUrl(item) is not null);

    private static string? GetPhotoUrl(JsonElement item)
    {
        var url = GetString(item, "media_url_https") ?? GetString(item, "url");
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
               && uri.Scheme == "https" && uri.Host == "pbs.twimg.com" ? url : null;
    }

    private static string OriginalPhotoUrl(JsonElement item)
    {
        var url = GetPhotoUrl(item) ?? throw new MediaException("X 未提供可下载的图片地址。");
        var builder = new UriBuilder(url);
        if (!builder.Path.StartsWith("/media/", StringComparison.Ordinal)) return url;

        var query = System.Web.HttpUtility.ParseQueryString(builder.Query);
        var ext = System.IO.Path.GetExtension(builder.Path);
        if (ext is ".jpg" or ".png" or ".webp" or ".gif" or ".jpeg")
        {
            query["format"] = ext[1..];
            builder.Path = builder.Path[..^ext.Length];
        }
        query["name"] = "orig";
        builder.Query = query.ToString();
        return builder.Uri.AbsoluteUri;
    }

    private static int ReadPositiveInt(JsonElement item, string key)
        => item.TryGetProperty(key, out var value)
           && int.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
           && parsed > 0 ? parsed : 0;

    private static (int Width, int Height)? ReadDimensions(JsonElement item, string url)
    {
        var width = ReadPositiveInt(item, "width");
        var height = ReadPositiveInt(item, "height");
        if (width > 0 && height > 0) return (width, height);

        // X often includes the encoded dimensions only in the MP4 path, e.g. /vid/avc1/1276x720/.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        var match = DimensionsRegex.Match(uri.AbsolutePath);
        return match.Success
            ? (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
               int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture))
            : null;
    }

    private static List<VideoQuality> ReadQualities(JsonElement media)
    {
        var variants = new Dictionary<string, (int Bitrate, (int Width, int Height)? Dimensions)>();
        var info = media.TryGetProperty("video_info", out var videoInfo)
                   && videoInfo.ValueKind == JsonValueKind.Object ? videoInfo : media;
        var directUrl = GetString(media, "url");
        foreach (var item in ReadArray(info, "formats").Concat(ReadArray(info, "variants")))
        {
            if (GetString(item, "content_type") != "video/mp4" && GetString(item, "container") != "mp4")
                continue;

            var url = GetString(item, "url");
            if (string.IsNullOrWhiteSpace(url)) continue;
            variants.TryGetValue(url, out var existing);
            var dimensions = existing.Dimensions ?? ReadDimensions(item, url);
            // The parent dimensions describe only the direct rendition, not every quality.
            if (url == directUrl) dimensions ??= ReadDimensions(media, url);
            variants[url] = (Math.Max(existing.Bitrate, ReadPositiveInt(item, "bitrate")), dimensions);
        }

        if (variants.Count == 0 && Uri.TryCreate(directUrl, UriKind.Absolute, out var direct)
            && direct.Scheme == "https" && direct.Host == "video.twimg.com"
            && direct.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            variants[direct.AbsoluteUri] = (ReadPositiveInt(media, "bitrate"), ReadDimensions(media, direct.AbsoluteUri));
        }

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var qualities = new List<VideoQuality>();
        foreach (var (url, variant) in variants.OrderByDescending(item => item.Value.Bitrate))
        {
            var kbps = variant.Bitrate / 1000;
            var id = kbps > 0 ? $"{kbps}kbps" : "mp4";
            var unique = id;
            var suffix = 2;
            while (!used.Add(unique))
            {
                unique = $"{id}-{suffix++}";
            }

            qualities.Add(new VideoQuality
            {
                Id = unique,
                Label = variant.Dimensions is { } size ? $"{Math.Min(size.Width, size.Height)}p" : "尺寸未知",
                Width = variant.Dimensions?.Width,
                Height = variant.Dimensions?.Height,
                Bitrate = variant.Bitrate,
                Rank = variant.Bitrate,
                Ratio = unique,
                DirectUrls = [url]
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

        int? index = null;
        if (status.Groups[3].Success)
        {
            if (!int.TryParse(status.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                || parsed < 1) return false;
            index = parsed;
        }

        link = new XStatusLink(status.Groups[1].Value,
            status.Groups[2].Value.Equals("photo", StringComparison.OrdinalIgnoreCase), index);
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

    private readonly record struct XStatusLink(string Id, bool IsPhoto, int? Index);
}
