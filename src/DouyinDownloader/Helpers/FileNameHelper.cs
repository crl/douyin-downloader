using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace DouyinDownloader.Helpers;

public static class FileNameHelper
{
    private static readonly Regex MultiUnderscore = new(@"_+", RegexOptions.Compiled);

    public static string Sanitize(string name, int maxLength = 80)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "douyin";
        }

        var builder = new StringBuilder(name.Length);
        foreach (var ch in name.Trim())
        {
            if (ch < 32 || Path.GetInvalidFileNameChars().Contains(ch))
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(ch);
            }
        }

        var cleaned = MultiUnderscore.Replace(builder.ToString(), "_").Trim('_', ' ', '.');
        if (string.IsNullOrEmpty(cleaned))
        {
            return "douyin";
        }

        return cleaned.Length > maxLength ? cleaned[..maxLength].Trim('_', ' ', '.') : cleaned;
    }

    public static string BuildVideoFileName(string author, string title, string awemeId, string quality = "1080p")
        => $"{BuildMediaStem(author, title, $"{awemeId}_{quality}")}.mp4";

    public static string BuildGifFileName(string author, string title, string id)
        => $"{BuildMediaStem(author, title, id)}.gif";

    public static string BuildAudioFileName(string author, string title, string trackId, string extension)
        => $"{BuildMediaStem(author, title, trackId)}.{extension.TrimStart('.')}";

    public static string BuildImageFileName(string author, string title, string awemeId, int index, int total, string extension)
    {
        var ext = string.IsNullOrWhiteSpace(extension) ? ".jpg" : extension;
        if (!ext.StartsWith('.'))
        {
            ext = "." + ext;
        }

        var width = Math.Max(2, total.ToString().Length);
        return $"{BuildMediaStem(author, title, awemeId)}_{index.ToString().PadLeft(width, '0')}{ext}";
    }

    private static string BuildMediaStem(string author, string title, string suffix)
    {
        var fullName = Sanitize($"{author}_{title}_{suffix}", int.MaxValue);
        if (fullName.Length <= 80) return fullName;
        return BuildStemWithSuffix(author, title, Sanitize(suffix, 64));
    }

    private static string BuildStemWithSuffix(string author, string title, string suffix)
    {
        // Keep the work ID and quality when a long title must be truncated.
        var prefix = Sanitize($"{author}_{title}", 79 - suffix.Length);
        if (char.IsHighSurrogate(prefix[^1])) prefix = prefix[..^1];
        return $"{prefix}_{suffix}";
    }

    public static string GuessImageExtension(string url)
    {
        var path = url.Split('?', '#')[0].ToLowerInvariant();
        if (path.EndsWith(".png"))
        {
            return ".png";
        }

        if (path.EndsWith(".webp"))
        {
            return ".webp";
        }

        if (path.EndsWith(".jpeg"))
        {
            return ".jpeg";
        }

        return ".jpg";
    }
}
