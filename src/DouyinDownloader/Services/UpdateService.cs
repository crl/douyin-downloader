using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace DouyinDownloader.Services;

public sealed class UpdateProgress
{
    public UpdateProgress(double? percent, string message)
    {
        Percent = percent;
        Message = message;
    }

    public double? Percent { get; }

    public string Message { get; }
}

public sealed class UpdateInfo
{
    public required Version LatestVersion { get; init; }

    public required Version CurrentVersion { get; init; }

    public required string Notes { get; init; }

    public required string DownloadUrl { get; init; }

    public string CurrentLabel => FormatVersion(CurrentVersion);

    public string LatestLabel => FormatVersion(LatestVersion);

    public static string FormatVersion(Version version)
    {
        var build = version.Build < 0 ? 0 : version.Build;
        return $"{version.Major}.{version.Minor}.{build}";
    }
}

public sealed class UpdateService : IDisposable
{
    private const string LatestReleaseUrl = "https://api.github.com/repos/crl/douyin-downloader/releases/latest";

    private static readonly Regex AssetName = new(
        @"^DouyinDownloader-v.+-win-x64\.zip$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromMinutes(10)
    };

    public UpdateService()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("DouyinDownloader");
    }

    public static Version CurrentVersion
        => Normalize(Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0));

    public async Task<UpdateInfo?> CheckAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseUrl);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var root = document.RootElement;
            if (!TryReadVersion(root, out var latest))
            {
                return null;
            }

            var current = CurrentVersion;
            if (latest <= current)
            {
                return null;
            }

            var assetUrl = FindAssetUrl(root, latest);
            if (string.IsNullOrWhiteSpace(assetUrl))
            {
                return null;
            }

            var notes = root.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String
                ? body.GetString() ?? string.Empty
                : string.Empty;
            return new UpdateInfo
            {
                LatestVersion = latest,
                CurrentVersion = current,
                Notes = notes.Trim(),
                DownloadUrl = assetUrl
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public async Task ApplyAsync(
        UpdateInfo info,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var exePath = Environment.ProcessPath
                      ?? throw new InvalidOperationException("无法定位当前程序，不能自动更新。");
        var targetDir = Path.GetDirectoryName(exePath)
                        ?? throw new InvalidOperationException("无法定位当前程序所在目录。");

        var workDir = Path.Combine(Path.GetTempPath(), "DouyinDownloader", "update-" + info.LatestLabel);
        if (Directory.Exists(workDir))
        {
            Directory.Delete(workDir, recursive: true);
        }

        Directory.CreateDirectory(workDir);
        var zipPath = Path.Combine(workDir, "update.zip");
        progress?.Report(new UpdateProgress(null, "正在下载更新…"));
        await DownloadAsync(info.DownloadUrl, zipPath, progress, cancellationToken).ConfigureAwait(false);

        progress?.Report(new UpdateProgress(null, "正在解压…"));
        var extractDir = Path.Combine(workDir, "files");
        ExtractZip(zipPath, extractDir);
        var packedExe = Directory.EnumerateFiles(extractDir, "DouyinDownloader.exe", SearchOption.AllDirectories)
            .FirstOrDefault();
        if (packedExe is null)
        {
            throw new InvalidOperationException("更新包里没有程序文件。");
        }

        var sourceDir = Path.GetDirectoryName(packedExe)!;
        var restartPath = Path.Combine(targetDir, "DouyinDownloader.exe");
        progress?.Report(new UpdateProgress(100, "正在安装，程序将重新打开…"));
        StartReplacer(sourceDir, targetDir, restartPath);
    }

    public void Dispose() => _http.Dispose();

    private async Task DownloadAsync(
        string url,
        string zipPath,
        IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"下载更新失败（HTTP {(int)response.StatusCode}）。");
        }

        var total = response.Content.Headers.ContentLength;
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var destination = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        long received = 0;
        int read;
        while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            received += read;
            var percent = total is > 0 ? Math.Min(100, received * 100.0 / total.Value) : (double?)null;
            progress?.Report(new UpdateProgress(percent, "正在下载更新…"));
        }

        if (received < 1024)
        {
            throw new InvalidOperationException("下载的更新包不完整。");
        }
    }

    private static void ExtractZip(string zipPath, string extractDir)
    {
        Directory.CreateDirectory(extractDir);
        var root = Path.GetFullPath(extractDir + Path.DirectorySeparatorChar);
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            var relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            var target = Path.GetFullPath(Path.Combine(extractDir, relative));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
    }

    private static void StartReplacer(string sourceDir, string targetDir, string exePath)
    {
        var scriptPath = Path.Combine(Path.GetTempPath(), $"douyin-update-{Environment.ProcessId}.cmd");
        var pid = Environment.ProcessId;
        var script = string.Join("\r\n",
        [
            "@echo off",
            "chcp 65001 >nul",
            ":wait",
            $"tasklist /FI \"PID eq {pid}\" 2>nul | find \"{pid}\" >nul",
            "if not errorlevel 1 (",
            "  ping 127.0.0.1 -n 2 >nul",
            "  goto wait",
            ")",
            "set TRIES=0",
            ":copy",
            "set /a TRIES+=1",
            $"xcopy /E /Y /I \"{EscapeCmd(sourceDir)}\\*\" \"{EscapeCmd(targetDir)}\"",
            "if not errorlevel 1 goto copied",
            "if %TRIES% LSS 15 (",
            "  ping 127.0.0.1 -n 2 >nul",
            "  goto copy",
            ")",
            ":copied",
            $"start \"\" \"{EscapeCmd(exePath)}\"",
            "del \"%~f0\""
        ]);
        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c \"" + scriptPath + "\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }

    private static string EscapeCmd(string path) => path.Replace("%", "%%", StringComparison.Ordinal).Replace("\"", "", StringComparison.Ordinal);

    private static bool TryReadVersion(JsonElement root, out Version version)
    {
        version = new Version(0, 0);
        if (!root.TryGetProperty("tag_name", out var tagElement) || tagElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var tag = tagElement.GetString()?.Trim();
        if (string.IsNullOrEmpty(tag))
        {
            return false;
        }

        if (tag.StartsWith('v') || tag.StartsWith('V'))
        {
            tag = tag[1..];
        }

        if (!Version.TryParse(tag, out var parsed))
        {
            return false;
        }

        version = Normalize(parsed);
        return true;
    }

    private static string? FindAssetUrl(JsonElement root, Version latest)
    {
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? fallback = null;
        var preferredName = $"DouyinDownloader-v{UpdateInfo.FormatVersion(latest)}-win-x64.zip";
        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.TryGetProperty("name", out var nameElement) ? nameElement.GetString() : null;
            var url = asset.TryGetProperty("browser_download_url", out var urlElement) ? urlElement.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url) || !AssetName.IsMatch(name))
            {
                continue;
            }

            if (string.Equals(name, preferredName, StringComparison.OrdinalIgnoreCase))
            {
                return url;
            }

            fallback ??= url;
        }

        return fallback;
    }

    private static Version Normalize(Version version)
        => new(version.Major, Math.Max(version.Minor, 0), Math.Max(version.Build, 0));
}
