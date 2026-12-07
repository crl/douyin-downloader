using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DouyinDownloader.Models;
using DouyinDownloader.Services;
using DouyinDownloader.Services.Parsing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: Parallelize(Scope = ExecutionScope.ClassLevel)]

namespace DouyinDownloader.Tests;

[TestClass]
public class QishuiTests
{
    private const string TrackId = "7679030286451918894";
    private const string ShareUrl = "https://www.qishui.com/share/track?track_id=" + TrackId;
    private const string SourceUrl = "https://cdn.example.com/audio";
    private static byte[] Tone => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.m4a"));
    private readonly DirectoryInfo _output = Directory.CreateTempSubdirectory("qishui-test-");

    [TestCleanup]
    public void CleanUp() => _output.Delete(recursive: true);

    [TestMethod]
    [DataRow("7168842430639409164", "爱江山更爱美人", 319667, 226560, 30001, false)]
    [DataRow(TrackId, "很想讲你知", 175664, 102912, 60047, true)]
    public async Task SharedClipShowsDurationAndCannotBeDownloaded(string id, string title, int totalMs, int startMs, int clipMs, bool shortLink)
    {
        var page = Page(id, title, totalMs, startMs, clipMs, "pay");
        using var media = new MediaClient(new FixtureServer(page, () => throw new AssertFailedException("试听不应发起音频请求。"), id));
        var parser = new QishuiShareParser(media);
        var share = shortLink ? $"《{title}》@汽水音乐 https://qishui.douyin.com/s/i4LpyWsR/" :
            $"https://www.qishui.com/share/track?track_id={id}&share_platform=wechat";
        var track = await parser.ParseAsync(share);
        Assert.AreEqual("音乐", track.TypeLabel);
        Assert.IsFalse(track.IsVideo);
        Assert.AreEqual(title, track.Title);
        Assert.AreEqual(TimeSpan.FromMilliseconds(totalMs), track.Audio!.FullDuration);
        Assert.AreEqual(TimeSpan.FromMilliseconds(clipMs), track.Audio.PreviewDuration);
        StringAssert.Contains(track.Audio.StatusText, $"{clipMs / 1000} 秒试听");
        Assert.IsFalse(track.CanDownload);
        await Assert.ThrowsExactlyAsync<MediaException>(() => new DownloadService(media).DownloadAsync(track, _output.FullName));
        Assert.IsEmpty(_output.GetFiles());
    }

    [TestMethod]
    [DataRow("free", true)]
    [DataRow("pay", false)]
    public async Task ShortSongOfferedInFullRequiresDownloadAccess(string level, bool available)
    {
        var page = Page(totalMs: 4000, startMs: 0, clipMs: 4000, level: level);
        using var media = new MediaClient(new FixtureServer(page, () => Tone));
        var track = await new QishuiShareParser(media).ParseAsync(ShareUrl);
        Assert.AreEqual(available, track.CanDownload);
        Assert.IsNull(track.Audio!.PreviewDuration);
        if (!available) Assert.IsNull(track.Audio.SourceUrl);
    }

    [TestMethod]
    public async Task ShareRejectsMetadataBelongingToAnotherSong()
    {
        using var media = new MediaClient(new FixtureServer(Page(id: "111"), () => Tone));
        await Assert.ThrowsExactlyAsync<MediaException>(() => new QishuiShareParser(media).ParseAsync(ShareUrl));
    }

    [TestMethod]
    public async Task ShortLinkUsesTheLandingPageForMediaRequests()
    {
        using var media = new MediaClient(new FixtureServer(Page(), () => Tone));
        var track = await new QishuiShareParser(media).ParseAsync("https://qishui.douyin.com/s/i4LpyWsR/");
        Assert.AreEqual($"https://music.douyin.com/qishui/share/track?track_id={TrackId}", track.MediaReferer);
    }

    [TestMethod]
    public async Task SavesOriginalAudioAndRevalidatesExistingFiles()
    {
        var bytes = Tone;
        var requests = 0;
        using var media = new MediaClient(new FixtureServer(Page(), () => { requests++; return bytes; }));
        var track = await new QishuiShareParser(media).ParseAsync(ShareUrl);
        Assert.IsTrue(track.CanDownload);
        var downloads = new DownloadService(media);
        var result = await downloads.DownloadAsync(track, _output.FullName);
        Assert.AreEqual("测试歌手_测试曲_7679030286451918894.m4a", Path.GetFileName(result.PrimaryPath));
        CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(result.PrimaryPath));
        Assert.IsTrue((await downloads.DownloadAsync(track, _output.FullName)).WasSkipped);
        Assert.AreEqual(1, requests);

        await File.WriteAllBytesAsync(result.PrimaryPath, bytes[..^180]);
        Assert.IsFalse((await downloads.DownloadAsync(track, _output.FullName)).WasSkipped);
        CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(result.PrimaryPath));
        Assert.AreEqual(2, requests);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RejectsTruncatedPayloadOrShorterPlayableAudio(bool truncate)
    {
        var audio = Tone;
        var page = Page(totalMs: truncate ? 4000 : 10000);
        using var media = new MediaClient(new FixtureServer(page, () => truncate ? audio[..^180] : audio));
        var track = await new QishuiShareParser(media).ParseAsync(ShareUrl);
        Assert.IsTrue(track.CanDownload);
        await Assert.ThrowsExactlyAsync<MediaException>(() => new DownloadService(media).DownloadAsync(track, _output.FullName));
        Assert.IsEmpty(_output.GetFiles());
    }

    [TestMethod]
    public async Task CancelledTransferCanBeRetried()
    {
        using var media = new MediaClient(new FixtureServer(Page(), () => Tone));
        var track = await new QishuiShareParser(media).ParseAsync(ShareUrl);
        using var cancel = new CancellationTokenSource();
        var downloads = new DownloadService(media);
        await Assert.ThrowsAsync<OperationCanceledException>(() => downloads.DownloadAsync(track, _output.FullName,
            progress: new CancelAfterFirstChunk(cancel), cancellationToken: cancel.Token));
        Assert.IsEmpty(_output.GetFiles());
        var result = await downloads.DownloadAsync(track, _output.FullName);
        CollectionAssert.AreEqual(Tone, await File.ReadAllBytesAsync(result.PrimaryPath));
    }

    private static string Page(string id = TrackId, string title = "测试曲", int totalMs = 4000,
        int startMs = 0, int? clipMs = null, string level = "free")
    {
        var selected = new
        {
            track_id = id, trackName = title, artistName = "测试歌手", coverURL = "https://cdn.example.com/cover",
            trackInfo = new { id, duration = totalMs, vid = "song", preview = new { vid = "clip", start = startMs, duration = clipMs ?? 1000 } },
            status_code = 0, hasCopyright = true, encrypt = false, kid = "", url = SourceUrl,
            vid = clipMs.HasValue ? "clip" : "song", group_download_level = level, group_playable_level = level,
            offsetStart = startMs / 1000d, offsetDuration = (clipMs ?? totalMs) / 1000d
        };
        var state = new { loaderData = new { track_page = new { track_id = id, audioWithLyricsOption = selected } } };
        return $"<html><script>_ROUTER_DATA = {JsonSerializer.Serialize(state)};</script></html>";
    }

    private sealed class FixtureServer(string page, Func<byte[]> audio, string id = TrackId) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.RequestUri!.AbsoluteUri == SourceUrl)
            {
                var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(audio()) };
                result.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mp4");
                return Task.FromResult(result);
            }

            var finalRequest = request.RequestUri.Host == "qishui.douyin.com"
                ? new HttpRequestMessage(HttpMethod.Get, $"https://music.douyin.com/qishui/share/track?track_id={id}")
                : request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = finalRequest, Content = new StringContent(page, Encoding.UTF8, "text/html")
            });
        }
    }

    private sealed class CancelAfterFirstChunk(CancellationTokenSource cancellation) : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value)
        {
            if (value.BytesReceived > 0) cancellation.Cancel();
        }
    }
}
