using System.IO;
using System.Net.Http;
using DouyinDownloader.Helpers;
using DouyinDownloader.Models;
using DouyinDownloader.Services.Audio;

namespace DouyinDownloader.Services;

public sealed class DownloadProgress
{
    public DownloadProgress(long bytesReceived, long? totalBytes, string? message = null)
    {
        BytesReceived = bytesReceived;
        TotalBytes = totalBytes;
        Message = message;
    }

    public long BytesReceived { get; }

    public long? TotalBytes { get; }

    public string? Message { get; }

    public double? Percent => TotalBytes is > 0 ? Math.Min(100, BytesReceived * 100.0 / TotalBytes.Value) : null;
}

public sealed class DownloadResult
{
    public required IReadOnlyList<string> Files { get; init; }

    public bool WasSkipped { get; init; }

    public string PrimaryPath => Files[0];

    public string Directory => Path.GetDirectoryName(PrimaryPath) ?? string.Empty;
}

public sealed class DownloadService
{
    private readonly MediaClient _media;

    public DownloadService(MediaClient media)
    {
        _media = media;
    }

    public async Task<DownloadResult> DownloadAsync(
        WorkInfo work,
        string directory,
        string ratio = "1080p",
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default,
        AnimationFormat animationFormat = AnimationFormat.Gif)
    {
        Directory.CreateDirectory(directory);

        if (work.Type == WorkType.Audio)
        {
            return await DownloadAudioAsync(work, directory, progress, cancellationToken).ConfigureAwait(false);
        }

        if (work.Type == WorkType.Gallery)
        {
            return await DownloadImagesAsync(work, work.ImageUrls, directory, progress, cancellationToken).ConfigureAwait(false);
        }

        if (work.IsAnimation && animationFormat == AnimationFormat.Cover)
        {
            if (string.IsNullOrWhiteSpace(work.CoverUrl))
                throw new MediaException("这条动图没有可下载的封面。");
            return await DownloadImagesAsync(work, [work.CoverUrl], directory, progress, cancellationToken).ConfigureAwait(false);
        }

        var saveGif = work.IsAnimation && animationFormat == AnimationFormat.Gif;
        var quality = string.IsNullOrWhiteSpace(ratio) ? "1080p" : ratio;
        var fileName = saveGif
            ? FileNameHelper.BuildGifFileName(work.Author, work.Title, work.AwemeId)
            : FileNameHelper.BuildVideoFileName(work.Author, work.Title, work.AwemeId, quality);
        var filePath = Path.Combine(directory, fileName);

        if (File.Exists(filePath) && new FileInfo(filePath).Length > 1024)
        {
            progress?.Report(new DownloadProgress(0, null, "文件已存在，跳过下载。"));
            return new DownloadResult { Files = [filePath], WasSkipped = true };
        }

        var urls = work.GetVideoUrls(quality);
        var qualityLabel = work.IsAnimation ? "动图" : work.Qualities.FirstOrDefault(q => q.Id == quality)?.Label ?? quality;
        Exception? lastError = null;

        for (var i = 0; i < urls.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new DownloadProgress(0, null, $"正在下载 {qualityLabel}（线路 {i + 1}/{urls.Count}）…"));
            try
            {
                if (saveGif)
                    await DownloadGifAsync(urls[i], filePath, work.MediaReferer, progress, cancellationToken).ConfigureAwait(false);
                else
                    await DownloadFileAsync(urls[i], filePath, work.MediaReferer, progress, cancellationToken, requireVideo: true)
                        .ConfigureAwait(false);
                return new DownloadResult { Files = [filePath] };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        throw lastError ?? new MediaException("下载失败：没有可用的视频地址。");
    }

    private async Task DownloadGifAsync(string url, string path, string? referer,
        IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
    {
        var ffmpeg = GifConverter.FindExecutable()
            ?? throw new MediaException("保存 GIF 需要 FFmpeg。请安装后重试，或选择原始 MP4、静态封面。");
        var id = Guid.NewGuid().ToString("N");
        var source = Path.Combine(Path.GetTempPath(), $"{id}.mp4");
        var output = $"{path}.{id}.part";
        try
        {
            await DownloadFileAsync(url, source, referer, progress, cancellationToken, requireVideo: true)
                .ConfigureAwait(false);
            progress?.Report(new DownloadProgress(0, null, "正在生成 GIF 动图…"));
            await GifConverter.ConvertAsync(ffmpeg, source, output, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(output, path, overwrite: true);
        }
        finally
        {
            TryDelete(source);
            TryDelete(output);
        }
    }

    private async Task<DownloadResult> DownloadAudioAsync(WorkInfo work, string directory,
        IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
    {
        var audio = work.Audio;
        if (!work.CanDownload || audio?.SourceUrl is not { } url || audio.FullDuration is not { } duration)
        {
            throw new MediaException(audio?.StatusText ?? "分享页未提供可下载的完整音频。");
        }

        string AudioPath(string extension) => Path.Combine(directory,
            FileNameHelper.BuildAudioFileName(work.Author, work.Title, work.AwemeId, extension));

        foreach (var extension in AudioFileValidator.Extensions)
        {
            var path = AudioPath(extension);
            if (!File.Exists(path)) continue;
            progress?.Report(new DownloadProgress(0, null, "正在校验已保存的音轨…"));
            try
            {
                if (await AudioFileValidator.CheckAsync(path, duration, cancellationToken).ConfigureAwait(false) == extension)
                    return new DownloadResult { Files = [path], WasSkipped = true };
            }
            catch (InvalidDataException) { /* Replace a damaged copy only after a successful download. */ }
        }

        using var request = _media.CreateRequest(url, work.MediaReferer);
        using var response = await _media.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        CheckMediaResponse(response);
        var total = response.Content.Headers.ContentLength;
        var range = response.Content.Headers.ContentRange;
        if (response.StatusCode == System.Net.HttpStatusCode.PartialContent || range is not null)
        {
            if (range?.Unit != "bytes" || range.From != 0 || range.Length is not > 0 ||
                range.To != range.Length - 1 || (total.HasValue && total != range.Length))
                throw new MediaException("下载地址只返回了部分音频，请重新解析。");
            total = range.Length;
        }
        var tempPath = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            await SaveResponseAsync(response, tempPath, total, false, progress, cancellationToken, minimumBytes: 1)
                .ConfigureAwait(false);
            if (total is { } expectedBytes && new FileInfo(tempPath).Length != expectedBytes)
                throw new MediaException("音频传输不完整，请重新下载。");

            progress?.Report(new DownloadProgress(0, null, "正在校验完整音轨…"));
            var extension = await AudioFileValidator.CheckAsync(tempPath, duration, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var path = AudioPath(extension);
            File.Move(tempPath, path, overwrite: true);
            return new DownloadResult { Files = [path] };
        }
        catch (InvalidDataException ex)
        {
            throw new MediaException(ex.Message, ex);
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    private async Task<DownloadResult> DownloadImagesAsync(
        WorkInfo work,
        IReadOnlyList<string> imageUrls,
        string directory,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var files = new List<string>();
        var total = imageUrls.Count;

        for (var i = 0; i < total; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var url = imageUrls[i];
            var ext = Helpers.FileNameHelper.GuessImageExtension(url);
            var fileName = Helpers.FileNameHelper.BuildImageFileName(work.Author, work.Title, work.AwemeId, i + 1, total, ext);
            var filePath = Path.Combine(directory, fileName);
            var cached = ExistingImagePath(filePath);
            if (cached is not null)
            {
                files.Add(cached);
                continue;
            }

            progress?.Report(new DownloadProgress(0, null, $"正在下载图集 {i + 1}/{total}…"));
            var saved = await DownloadFileAsync(url, filePath, work.MediaReferer, progress, cancellationToken, requireVideo: false)
                .ConfigureAwait(false);
            files.Add(saved);
        }

        return new DownloadResult { Files = files };
    }

    // Image CDNs can serve the same format from both extensionless URLs and image templates.
    private static readonly Dictionary<string, string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image/jpeg"] = ".jpg",
        ["image/png"] = ".png",
        ["image/webp"] = ".webp",
        ["image/gif"] = ".gif",
        ["image/avif"] = ".avif"
    };

    private static string? ExistingImagePath(string path)
    {
        if (File.Exists(path) && new FileInfo(path).Length > 1024) return path;
        foreach (var ext in ImageExtensions.Values)
        {
            var candidate = Path.ChangeExtension(path, ext);
            if (File.Exists(candidate) && new FileInfo(candidate).Length > 1024) return candidate;
        }
        return null;
    }

    private async Task<string> DownloadFileAsync(
        string url,
        string filePath,
        string? referer,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken,
        bool requireVideo)
    {
        using var request = _media.CreateRequest(url, referer);
        using var response = await _media
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        var mediaType = CheckMediaResponse(response);
        var total = response.Content.Headers.ContentLength;
        if (!requireVideo && ImageExtensions.TryGetValue(mediaType, out var extension) &&
            !(extension == ".jpg" && Path.GetExtension(filePath).Equals(".jpeg", StringComparison.OrdinalIgnoreCase)))
        {
            filePath = Path.ChangeExtension(filePath, extension);
        }

        // Publish the final name only after a complete transfer. A cancelled download can be retried.
        var tempPath = filePath + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await SaveResponseAsync(response, tempPath, total, requireVideo, progress, cancellationToken)
                .ConfigureAwait(false);
            File.Move(tempPath, filePath, overwrite: true);
            return filePath;
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    private static string CheckMediaResponse(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            throw new MediaException($"下载失败（HTTP {(int)response.StatusCode}）。");
        var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (mediaType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Contains("html", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Contains("text", StringComparison.OrdinalIgnoreCase))
            throw new MediaException("下载地址返回了网页而不是媒体文件，可能已失效。");
        return mediaType;
    }

    private static async Task SaveResponseAsync(HttpResponseMessage response, string tempPath, long? total,
        bool requireVideo, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken, int minimumBytes = 1024)
    {
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var destination = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer = new byte[81920];
        long received = 0;
        int read;
        var headerChecked = !requireVideo;

        while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (!headerChecked)
            {
                if (!LooksLikeMp4(buffer.AsSpan(0, read)))
                {
                    throw new MediaException("下载内容不是有效的 MP4 视频。");
                }

                headerChecked = true;
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            received += read;
            progress?.Report(new DownloadProgress(received, total));
        }

        if (received < minimumBytes)
        {
            throw new MediaException("下载文件过小，可能不是有效媒体。");
        }
    }

    private static bool LooksLikeMp4(ReadOnlySpan<byte> header)
    {
        if (header.Length < 8)
        {
            return true;
        }

        // ISO BMFF: size(4) + 'ftyp'
        for (var i = 0; i <= header.Length - 4; i++)
        {
            if (header[i] == (byte)'f' &&
                header[i + 1] == (byte)'t' &&
                header[i + 2] == (byte)'y' &&
                header[i + 3] == (byte)'p')
            {
                return true;
            }
        }

        return false;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // ignore
        }
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.##} {units[unit]}";
    }
}
