using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace DouyinDownloader.Services;

internal static class GifConverter
{
    public static string? FindExecutable()
    {
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var entry in directories.Prepend(AppContext.BaseDirectory))
        {
            var directory = entry.Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue;
            var path = Path.Combine(directory, "ffmpeg.exe");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    public static async Task ConvertAsync(string executable, string source, string output, CancellationToken cancellationToken)
    {
        // Generate a palette per frame so conversion never queues the entire animation in memory.
        const string filter = "[0:v:0]split[a][b];[a]palettegen=stats_mode=single[p];" +
                              "[b][p]paletteuse=new=1:dither=bayer:bayer_scale=3";
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList =
            {
                "-nostdin", "-loglevel", "error", "-n", "-protocol_whitelist", "file",
                "-f", "mov", "-i", source, "-an", "-filter_complex", filter,
                "-loop", "0", "-f", "gif", output
            }
        };

        cancellationToken.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) throw new MediaException("无法启动 FFmpeg。");
        }
        catch (Win32Exception ex)
        {
            throw new MediaException("无法启动 FFmpeg，请检查安装或选择原始 MP4。", ex);
        }

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }

        if (process.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length == 0)
            throw new MediaException("GIF 转换失败，请检查 FFmpeg 或选择原始 MP4。");
    }
}
