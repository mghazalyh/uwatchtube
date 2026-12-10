using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.UnitTests;

public sealed class ThumbnailWorkflowTests : IDisposable
{
    private static readonly byte[] Jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05 };
    private static readonly byte[] Webp = new byte[] { 0x52, 0x49, 0x46, 0x46, 0x24, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50, 0x56, 0x50, 0x20, 0x20 };
    private static readonly byte[] Html = System.Text.Encoding.ASCII.GetBytes("<html><body>denied</body></html>.....");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "uwt-thumb-" + Guid.NewGuid().ToString("N"));
    private int _requests;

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

    private static HttpResponseMessage Img(byte[] bytes, string mediaType = "image/jpeg")
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) { Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType) } } };

    private (UWatchTubeDbContext db, ThumbnailService svc, Video video) Create(Func<HttpRequestMessage, HttpResponseMessage> fn)
    {
        var opts = new DbContextOptionsBuilder<UWatchTubeDbContext>().UseSqlite("DataSource=:memory:").Options;
        var db = new UWatchTubeDbContext(opts);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        var storageOpts = Options.Create(new UWatchTubeOptions
        {
            MediaRoot = Path.Combine(_root, "media"),
            TempRoot = Path.Combine(_root, "temp"),
            LogsRoot = Path.Combine(_root, "logs"),
        });
        var storage = new StorageService(storageOpts, new TestStorageHealth(), NullLogger<StorageService>.Instance);
        var http = new HttpClient(new StubHandler(req => { Interlocked.Increment(ref _requests); return fn(req); }));
        var svc = new ThumbnailService(db, http, storage, NullLogger<ThumbnailService>.Instance);
        var ch = new Channel { YouTubeChannelId = "UC" + Guid.NewGuid().ToString("N")[..22], Name = "C", StorageKey = "UC" + Guid.NewGuid().ToString("N")[..22] };
        db.Channels.Add(ch);
        var video = new Video { YouTubeVideoId = "vid" + Guid.NewGuid().ToString("N")[..8], ChannelId = ch.Id, Title = "V" };
        db.Videos.Add(video);
        db.SaveChanges();
        return (db, svc, video);
    }

    [Fact]
    public async Task Success_Stores_Jpeg_And_Marks_Available()
    {
        var (db, svc, video) = Create(_ => Img(Jpeg));
        var r = await svc.FetchAndStoreAsync(video.Id, "job1");
        Assert.True(r.Success);
        Assert.Equal("image/jpeg", r.ContentType);
        Assert.EndsWith("thumbnail.jpg", r.RelativePath);
        Assert.False(r.FilePreexisted);
        var reloaded = await db.Videos.FindAsync(video.Id);
        Assert.Equal(ThumbnailState.Available, reloaded!.ThumbnailState);
        Assert.Equal(r.RelativePath, reloaded.RelativeThumbnailPath);
        Assert.Null(reloaded.ThumbnailLastError);
        Assert.NotNull(reloaded.ThumbnailUpdatedAtUtc);
    }

    [Fact]
    public async Task First_Candidate_404_Falls_Back_To_Next()
    {
        var (db, svc, video) = Create(req =>
            req.RequestUri!.AbsolutePath.Contains("maxresdefault") || req.RequestUri.AbsolutePath.Contains("sddefault")
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : Img(Jpeg));
        var r = await svc.FetchAndStoreAsync(video.Id);
        Assert.True(r.Success);
        Assert.True(_requests >= 3);
        Assert.Equal(ThumbnailState.Available, (await db.Videos.FindAsync(video.Id))!.ThumbnailState);
    }

    [Fact]
    public async Task Invalid_Html_Body_Falls_Back_To_Next_Candidate()
    {
        var first = true;
        var (db, svc, video) = Create(_ =>
        {
            if (first) { first = false; return Img(Html, "text/html"); }
            return Img(Jpeg);
        });
        var r = await svc.FetchAndStoreAsync(video.Id);
        Assert.True(r.Success);
        Assert.Equal("image/jpeg", r.ContentType);
    }

    [Fact]
    public async Task WebP_Stored_With_WebP_Extension_And_Mime()
    {
        var (db, svc, video) = Create(_ => Img(Webp, "image/webp"));
        var r = await svc.FetchAndStoreAsync(video.Id);
        Assert.True(r.Success);
        Assert.EndsWith("thumbnail.webp", r.RelativePath);
        Assert.Equal("image/webp", r.ContentType);
        Assert.Equal(r.RelativePath, (await db.Videos.FindAsync(video.Id))!.RelativeThumbnailPath);
    }

    [Fact]
    public async Task All_404_Records_Missing_Without_Throwing()
    {
        var (db, svc, video) = Create(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var r = await svc.FetchAndStoreAsync(video.Id);
        Assert.False(r.Success);
        var reloaded = await db.Videos.FindAsync(video.Id);
        Assert.Equal(ThumbnailState.Missing, reloaded!.ThumbnailState);
        Assert.NotNull(reloaded.ThumbnailLastError);
    }

    [Fact]
    public async Task Persistent_500_Throws_For_Retry()
    {
        var (_, svc, video) = Create(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.FetchAndStoreAsync(video.Id));
        // State recorded as Failed (not Missing) so the job retries.
    }

    [Fact]
    public async Task Existing_Valid_File_Is_Adopted_Without_Http()
    {
        var (db, svc, video) = Create(_ => throw new InvalidOperationException("must not call HTTP"));
        var rel = StoragePaths.ThumbnailRelativePath(
            (await db.Channels.FindAsync(video.ChannelId))!.StorageKey, video.YouTubeVideoId);
        var storageOpts = Options.Create(new UWatchTubeOptions
        {
            MediaRoot = Path.Combine(_root, "media"),
            TempRoot = Path.Combine(_root, "temp"),
            LogsRoot = Path.Combine(_root, "logs"),
        });
        var storage = new StorageService(storageOpts, new TestStorageHealth(), NullLogger<StorageService>.Instance);
        await storage.EnsureVideoDirectoryAsync((await db.Channels.FindAsync(video.ChannelId))!.StorageKey, video.YouTubeVideoId);
        await File.WriteAllBytesAsync(storage.ToAbsolute(rel), Jpeg);
        video.RelativeThumbnailPath = rel;
        video.ThumbnailState = ThumbnailState.Pending;
        await db.SaveChangesAsync();

        var r = await svc.FetchAndStoreAsync(video.Id);
        Assert.True(r.Success);
        Assert.True(r.FilePreexisted);
        Assert.Equal(ThumbnailState.Available, (await db.Videos.FindAsync(video.Id))!.ThumbnailState);
    }

    [Fact]
    public async Task Null_Db_Path_With_Legacy_File_Adopts_Without_Http()
    {
        var (db, svc, video) = Create(_ => throw new InvalidOperationException("must not call HTTP"));
        var ch = await db.Channels.FindAsync(video.ChannelId);
        var storageOpts = Options.Create(new UWatchTubeOptions
        {
            MediaRoot = Path.Combine(_root, "media"),
            TempRoot = Path.Combine(_root, "temp"),
            LogsRoot = Path.Combine(_root, "logs"),
        });
        var storage = new StorageService(storageOpts, new TestStorageHealth(), NullLogger<StorageService>.Instance);
        await storage.EnsureVideoDirectoryAsync(ch!.StorageKey, video.YouTubeVideoId);
        var rel = StoragePaths.ThumbnailRelativePath(ch.StorageKey, video.YouTubeVideoId);
        await File.WriteAllBytesAsync(storage.ToAbsolute(rel), Jpeg);
        Assert.Null(video.RelativeThumbnailPath);

        var r = await svc.FetchAndStoreAsync(video.Id);
        Assert.True(r.Success);
        Assert.True(r.FilePreexisted);
        Assert.Equal(rel, (await db.Videos.FindAsync(video.Id))!.RelativeThumbnailPath);
    }

    [Fact]
    public async Task Zero_Byte_File_Refetches()
    {
        var (db, svc, video) = Create(_ => Img(Jpeg));
        var ch = await db.Channels.FindAsync(video.ChannelId);
        var storageOpts = Options.Create(new UWatchTubeOptions
        {
            MediaRoot = Path.Combine(_root, "media"),
            TempRoot = Path.Combine(_root, "temp"),
            LogsRoot = Path.Combine(_root, "logs"),
        });
        var storage = new StorageService(storageOpts, new TestStorageHealth(), NullLogger<StorageService>.Instance);
        await storage.EnsureVideoDirectoryAsync(ch!.StorageKey, video.YouTubeVideoId);
        var rel = StoragePaths.ThumbnailRelativePath(ch.StorageKey, video.YouTubeVideoId);
        await File.WriteAllBytesAsync(storage.ToAbsolute(rel), Array.Empty<byte>());
        video.RelativeThumbnailPath = rel;
        await db.SaveChangesAsync();

        var r = await svc.FetchAndStoreAsync(video.Id);
        Assert.True(r.Success);
        Assert.False(r.FilePreexisted);
    }

    [Fact]
    public async Task Repair_Is_Idempotent()
    {
        var (db, svc, video) = Create(_ => Img(Jpeg));
        var first = await svc.FetchAndStoreAsync(video.Id);
        Assert.True(first.Success);
        var before = (await db.Videos.AsNoTracking().FirstAsync(v => v.Id == video.Id)).ThumbnailUpdatedAtUtc;
        var second = await svc.FetchAndStoreAsync(video.Id);
        Assert.True(second.Success);
        Assert.True(second.FilePreexisted);
        Assert.Equal(first.RelativePath, second.RelativePath);
        var after = (await db.Videos.AsNoTracking().FirstAsync(v => v.Id == video.Id)).ThumbnailUpdatedAtUtc;
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task Partial_Failure_Recovery_Succeeds_After_Transient()
    {
        // Video fetch itself is unaffected by thumbnail trouble: simulate a
        // transient outage first (job would retry), then recovery.
        bool outage = true;
        var (db, svc, video) = Create(_ => outage
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Img(Jpeg));
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.FetchAndStoreAsync(video.Id));
        Assert.Equal(ThumbnailState.Failed, (await db.Videos.FindAsync(video.Id))!.ThumbnailState);
        outage = false;
        var r = await svc.FetchAndStoreAsync(video.Id);
        Assert.True(r.Success);
        Assert.Equal(ThumbnailState.Available, (await db.Videos.FindAsync(video.Id))!.ThumbnailState);
    }
}
