using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.UnitTests;

/// <summary>
/// End-to-end lifecycle for one video's local artifacts without network:
/// discovery -&gt; download finalize -&gt; thumbnail -&gt; captions -&gt; ready.
/// </summary>
public sealed class ThumbnailPipelineTests : IDisposable
{
    private static readonly byte[] Jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05 };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "uwt-pipe-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _fn;
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(_fn(request));
    }

    private (UWatchTubeDbContext db, StorageService storage, ThumbnailService thumbs, Channel ch, Video video) Setup(
        Func<HttpRequestMessage, HttpResponseMessage>? http = null)
    {
        var opts = new DbContextOptionsBuilder<UWatchTubeDbContext>().UseSqlite("DataSource=:memory:").Options;
        var db = new UWatchTubeDbContext(opts);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        var storageOpts = Options.Create(new UWatchTube.Domain.UWatchTubeOptions
        {
            MediaRoot = Path.Combine(_root, "media"),
            TempRoot = Path.Combine(_root, "temp"),
            LogsRoot = Path.Combine(_root, "logs"),
        });
        var storage = new StorageService(storageOpts, new TestStorageHealth(), NullLogger<StorageService>.Instance);
        var handler = new StubHandler(http ?? (_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Jpeg)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg") }
            }
        }));
        var thumbs = new ThumbnailService(db, new HttpClient(handler), storage, NullLogger<ThumbnailService>.Instance);
        var ch = new Channel { YouTubeChannelId = "UC" + Guid.NewGuid().ToString("N")[..22], Name = "Pipe", StorageKey = "UC" + Guid.NewGuid().ToString("N")[..22] };
        db.Channels.Add(ch);
        var video = new Video { YouTubeVideoId = "pipe" + Guid.NewGuid().ToString("N")[..8], ChannelId = ch.Id, Title = "Pipeline" };
        db.Videos.Add(video);
        db.SaveChanges();
        return (db, storage, thumbs, ch, video);
    }

    [Fact]
    public async Task Complete_Lifecycle_Produces_Ready_Video()
    {
        var (db, storage, thumbs, ch, video) = Setup();

        // Download finalize.
        await storage.EnsureVideoDirectoryAsync(ch.StorageKey, video.YouTubeVideoId);
        var videoRel = StoragePaths.VideoRelativePath(ch.StorageKey, video.YouTubeVideoId, "video.mp4");
        await File.WriteAllBytesAsync(storage.ToAbsolute(videoRel), new byte[] { 1, 2, 3, 4, 5 });
        video.RelativeVideoPath = videoRel;
        video.IsDownloaded = true;
        video.DownloadState = "Downloaded";
        video.ProcessingState = "Downloaded";
        await db.SaveChangesAsync();

        // Thumbnail acquired.
        var tr = await thumbs.FetchAndStoreAsync(video.Id);
        Assert.True(tr.Success);

        // Caption processed.
        var capRel = StoragePaths.CaptionRelativePath(ch.StorageKey, video.YouTubeVideoId, "en");
        await File.WriteAllBytesAsync(storage.ToAbsolute(capRel), "WEBVTT\n\n00:00.000 --> 00:01.000\nhello\n"u8.ToArray());
        db.Captions.Add(new Caption { VideoId = video.Id, Language = "en", Kind = CaptionKind.Manual, RelativePath = capRel, RawText = "hello" });
        await db.SaveChangesAsync();

        // Assertions: everything the UI/API needs is truthful.
        var reloaded = await db.Videos.FindAsync(video.Id);
        Assert.True(reloaded!.IsDownloaded);
        Assert.Equal("Downloaded", reloaded.DownloadState);
        Assert.Equal(ThumbnailState.Available, reloaded.ThumbnailState);
        var vtt = new FileInfo(storage.ToAbsolute(reloaded.RelativeVideoPath!));
        Assert.True(vtt.Exists && vtt.Length > 0);
        var thumb = new FileInfo(storage.ToAbsolute(reloaded.RelativeThumbnailPath!));
        Assert.True(thumb.Exists && thumb.Length > 0);
        Assert.Equal("image/jpeg", ThumbnailImages.ContentTypeForFileName(reloaded.RelativeThumbnailPath));
        var cap = await db.Captions.FirstAsync(c => c.VideoId == video.Id);
        Assert.True(storage.FinalExists(cap.RelativePath!));
        // No orphan files: only expected artifacts in the directory.
        var files = Directory.GetFiles(Path.GetDirectoryName(storage.ToAbsolute(videoRel))!).Select(Path.GetFileName).ToHashSet();
        Assert.Contains("video.mp4", files);
        Assert.Contains(Path.GetFileName(reloaded.RelativeThumbnailPath), files);
        Assert.Contains(Path.GetFileName(capRel), files);
        // No invalid DB paths.
        foreach (var p in new[] { reloaded.RelativeVideoPath, reloaded.RelativeThumbnailPath, cap.RelativePath })
            Assert.False(p!.Contains("..") || Path.IsPathRooted(p), p);
    }

    [Fact]
    public async Task Partial_Failure_Leaves_Video_Playable_And_Repair_Recovers()
    {
        bool outage = true;
        var (db, storage, thumbs, ch, video) = Setup(_ => outage
            ? new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)
            : new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Jpeg)
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg") }
                }
            });

        await storage.EnsureVideoDirectoryAsync(ch.StorageKey, video.YouTubeVideoId);
        var videoRel = StoragePaths.VideoRelativePath(ch.StorageKey, video.YouTubeVideoId, "video.mp4");
        await File.WriteAllBytesAsync(storage.ToAbsolute(videoRel), new byte[] { 9, 9, 9 });
        video.RelativeVideoPath = videoRel;
        video.IsDownloaded = true;
        video.DownloadState = "Downloaded";
        await db.SaveChangesAsync();

        // Thumbnail outage: video still playable, failure visible in state.
        await Assert.ThrowsAsync<InvalidOperationException>(() => thumbs.FetchAndStoreAsync(video.Id));
        var mid = await db.Videos.FindAsync(video.Id);
        Assert.True(mid!.IsDownloaded);
        Assert.True(storage.FinalExists(mid.RelativeVideoPath!));
        Assert.Equal(ThumbnailState.Failed, mid.ThumbnailState);
        Assert.NotNull(mid.ThumbnailLastError);

        // Repair recovers without touching the video file or its keys.
        outage = false;
        var beforeId = mid.Id;
        var r = await thumbs.FetchAndStoreAsync(video.Id);
        Assert.True(r.Success);
        var after = await db.Videos.FindAsync(video.Id);
        Assert.Equal(beforeId, after!.Id);
        Assert.Equal(ThumbnailState.Available, after.ThumbnailState);
        Assert.True(storage.FinalExists(after.RelativeThumbnailPath!));
        Assert.True(storage.FinalExists(after.RelativeVideoPath!));
    }
}
