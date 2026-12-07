using System.Globalization;

namespace DouyinDownloader.Models;

public sealed record AudioTrackInfo(TimeSpan? FullDuration, TimeSpan? PreviewDuration, string? SourceUrl, string? UnavailableReason)
{
    public bool CanDownload => FullDuration is { Ticks: > 0 } && PreviewDuration is null &&
                               !string.IsNullOrWhiteSpace(SourceUrl) && UnavailableReason is null;

    public string DurationLabel => FullDuration is { } full
        ? $"{(long)full.TotalMinutes}:{full.Seconds:00}" +
          (full.Milliseconds == 0 ? "" : full.ToString(@"\.fff", CultureInfo.InvariantCulture).TrimEnd('0'))
        : "未知";

    public string StatusText => PreviewDuration is { } preview
        ? $"分享页仅提供 {Math.Max(1, Math.Round(preview.TotalSeconds))} 秒试听，全曲时长 {DurationLabel}。"
        : UnavailableReason ?? (CanDownload ? "可下载，保存前将核验整曲时长。" : "无法确认分享页提供了完整音轨。");
}
