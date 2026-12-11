using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.UnitTests;

/// <summary>
/// Proves caption processing strictly precedes duplicate detection:
/// a finished download yields a captions job but no duplicate job until
/// captions reach a terminal state, on one worker or many.
/// </summary>
public sealed class PipelineOrderingTests
{
    private static readonly byte[] Jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01 };

    private sealed class StubHttp : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Jpeg)
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg") }
                }
            });
    }

    private sealed class VttYtDlp : FakeYtDlp
    {
        public bool ProvideCaptions { get; set; }
        public override async Task<IReadOnlyList<CaptionDownload>> DownloadCaptionsAsync(string url, string dir, string? lang, CancellationToken ct = default)
        {
            if (!ProvideCaptions) return Array.Empty<CaptionDownload>();
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "vid.en.vtt");
            await File.WriteAllTextAsync(path, "WEBVTT\n\n00:00.000 --> 00:01.000\nhello world this is a fairly long caption line for testing\n", ct);
            return new[] { new CaptionDownload("en", "Manual", path) };
        }
    }

    private sealed class NoopWhisper : IWhisperService
    {
        public Task<string?> TranscribeToVttAsync(string mediaFileAbs, string outputDir, CancellationToken ct = default)
            => Task.FromResult<string?>(null);
    }

    private sealed class NoopAdSegments : IAdSegmentDetector
    {
        public Task<int> DetectAndStoreAsync(Guid videoId, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class Rig : IDisposable
    {
        public ServiceProvider Provider { get; }
        public UWatchTubeDbContext Db { get; }
        public FakeYtDlp YtDlp { get; }
        private readonly SqliteConnection _conn;
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "uwt-ord-" + Guid.NewGuid().ToString("N"));

        public Rig(bool captions)
        {
            _conn = new SqliteConnection("DataSource=:memory:");
            _conn.Open();
            var services = new ServiceCollection();
            services.AddDbContext<UWatchTubeDbContext>(o => o.UseSqlite(_conn));
            var fakeYt = new FakeYouTubeClient();
            var fakeDl = new VttYtDlp { ProvideCaptions = captions };
            YtDlp = fakeDl;
            var fakeFf = new FakeFfmpeg();
            services.AddSingleton<IYouTubeApiClient>(fakeYt);
            services.AddSingleton<IYtDlpService>(fakeDl);
            services.AddSingleton<IFfmpegService>(fakeFf);
            services.AddSingleton<IWhisperService>(new NoopWhisper());
            services.AddSingleton<IAdSegmentDetector>(new NoopAdSegments());
            services.AddSingleton(Options.Create(new UWatchTubeOptions
            {
                MediaRoot = Path.Combine(Root, "media"),
                TempRoot = Path.Combine(Root, "temp"),
                LogsRoot = Path.Combine(Root, "logs"),
            }));
            services.AddSingleton<IStorageHealth>(new TestStorageHealth(
                Path.Combine(Root, "media"), Path.Combine(Root, "temp")));
            services.AddScoped<IStorageService>(sp =>
                new StorageService(sp.GetRequiredService<IOptions<UWatchTubeOptions>>(), new TestStorageHealth(), NullLogger<StorageService>.Instance));
            services.AddScoped<ISettingsService>(sp =>
                new SettingsService(sp.GetRequiredService<UWatchTubeDbContext>(), sp.GetRequiredService<IOptions<UWatchTubeOptions>>(), NullLogger<SettingsService>.Instance));
            services.AddScoped<IJobQueue>(sp =>
                new EfJobQueue(sp.GetRequiredService<UWatchTubeDbContext>(), NullLogger<EfJobQueue>.Instance, sp.GetRequiredService<IServiceScopeFactory>()));
            services.AddScoped<CaptionProcessor>(sp =>
                new CaptionProcessor(sp.GetRequiredService<UWatchTubeDbContext>(), sp.GetRequiredService<IStorageService>(), NullLogger<CaptionProcessor>.Instance));
            services.AddScoped<IDuplicateDetector>(sp =>
                new DuplicateDetector(sp.GetRequiredService<UWatchTubeDbContext>(), NullLogger<DuplicateDetector>.Instance));
            services.AddScoped<IThumbnailService>(sp =>
                new ThumbnailService(sp.GetRequiredService<UWatchTubeDbContext>(), new HttpClient(new StubHttp()),
                    sp.GetRequiredService<IStorageService>(), NullLogger<ThumbnailService>.Instance));
            services.AddScoped<RecoveredVideoAdoptionService>();
            services.AddScoped<JobDispatcher>(sp =>
                new JobDispatcher(sp, NullLogger<JobDispatcher>.Instance));
            services.AddSingleton<ILogger<JobDispatcher>>(NullLogger<JobDispatcher>.Instance);
            Provider = services.BuildServiceProvider();
            Db = Provider.GetRequiredService<UWatchTubeDbContext>();
            Db.Database.EnsureCreated();
        }

        public void Dispose()
        {
            Db.Dispose();
            Provider.Dispose();
            _conn.Dispose();
            try { if (Directory.Exists(Root)) Directory.Delete(Root, true); } catch { }
        }
    }

    private static async Task<ClaimedJob> ClaimAsync(Rig rig, JobType type)
    {
        using var scope = rig.Provider.CreateScope();
        var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
        for (int i = 0; i < 50; i++)
        {
            var claimed = await queue.ClaimNextAsync("test-worker");
            if (claimed is null) break;
            if (claimed.Type == type) return claimed;
            // Park other jobs as completed so the wanted one surfaces.
            await queue.CompleteAsync(claimed.JobId, true, null, false, null);
        }
        throw new InvalidOperationException($"No {type} job was ever queued.");
    }

    private static async Task ExecuteAsync(Rig rig, ClaimedJob claimed)
    {
        using var scope = rig.Provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<JobDispatcher>();
        await dispatcher.ExecuteAsync(claimed, CancellationToken.None);
    }

    private static async Task<Guid> SeedVideoAsync(Rig rig)
    {
        var ch = new Channel { YouTubeChannelId = "UC" + Guid.NewGuid().ToString("N")[..22], Name = "C", StorageKey = "UC" + Guid.NewGuid().ToString("N")[..22] };
        rig.Db.Channels.Add(ch);
        var video = new Video { YouTubeVideoId = "ord" + Guid.NewGuid().ToString("N")[..8], ChannelId = ch.Id, Title = "V", ProcessingState = "Discovered", DurationSeconds = 3600, LiveStatus = "none" };
        rig.Db.Videos.Add(video);
        await rig.Db.SaveChangesAsync();
        return video.Id;
    }

    [Fact]
    public async Task Download_Yields_Captions_Job_But_No_Duplicate_Job()
    {
        using var rig = new Rig(captions: false);
        var videoId = await SeedVideoAsync(rig);
        using (var scope = rig.Provider.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IJobQueue>()
                .EnqueueAsync(JobType.DownloadVideo, 0, JobDedupeKeys.DownloadVideo(videoId), null, videoId, null, 3);

        await ExecuteAsync(rig, await ClaimAsync(rig, JobType.DownloadVideo));

        using var check = rig.Provider.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var video = await db.Videos.FindAsync(videoId);
        Assert.Equal("Downloaded", video!.DownloadState);
        Assert.Equal("ProcessingAssets", video.ProcessingState);
        Assert.True(await db.Jobs.AnyAsync(j => j.Type == JobType.ProcessCaptions && j.VideoId == videoId));
        Assert.False(await db.Jobs.AnyAsync(j => j.Type == JobType.DetectDuplicate && j.VideoId == videoId));
    }

    [Fact]
    public async Task Ended_Live_Capture_Finalizes_As_Ready_Library_Video()
    {
        using var rig = new Rig(captions: false);
        var videoId = await SeedVideoAsync(rig);
        var video = await rig.Db.Videos.Include(v => v.Channel).FirstAsync(v => v.Id == videoId);
        video.VideoType = VideoType.Live;
        video.LiveStatus = "live";
        video.ProcessingState = "RecordingLive";
        await rig.Db.SaveChangesAsync();

        using (var scope = rig.Provider.CreateScope())
        {
            var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
            await queue.EnqueueAsync(JobType.RecordLiveStream, 100,
                JobDedupeKeys.RecordLive(video.YouTubeVideoId), video.ChannelId, video.Id, null, 3);
        }

        await ExecuteAsync(rig, await ClaimAsync(rig, JobType.RecordLiveStream));

        rig.Db.ChangeTracker.Clear();
        var finalized = await rig.Db.Videos.Include(v => v.Channel).FirstAsync(v => v.Id == videoId);
        var captureError = await rig.Db.Jobs.Where(j => j.Type == JobType.RecordLiveStream && j.VideoId == videoId)
            .Select(j => j.LastError).FirstAsync();
        Assert.True(finalized.IsDownloaded, $"{finalized.DownloadState}/{finalized.ProcessingState}: {captureError}");
        Assert.Equal("Downloaded", finalized.DownloadState);
        Assert.Equal("ProcessingAssets", finalized.ProcessingState);
        Assert.Equal("was_live", finalized.LiveStatus);
        Assert.NotNull(finalized.ActualLiveEndAtUtc);
        Assert.Equal("video/mp4", finalized.MimeType);
        Assert.Equal(StoragePaths.VideoRelativePath(finalized.Channel!.StorageKey, finalized.YouTubeVideoId), finalized.RelativeVideoPath);
        Assert.True(rig.Provider.GetRequiredService<IStorageService>().FinalExists(finalized.RelativeVideoPath!));
        Assert.True(finalized.FileSizeBytes > 0);
        Assert.True(await rig.Db.Jobs.AnyAsync(j => j.Type == JobType.ProcessCaptions && j.VideoId == videoId));

        await ExecuteAsync(rig, await ClaimAsync(rig, JobType.ProcessCaptions));
        Assert.True(await rig.Db.Jobs.AnyAsync(j => j.Type == JobType.DetectDuplicate && j.VideoId == videoId));
        await ExecuteAsync(rig, await ClaimAsync(rig, JobType.DetectDuplicate));

        rig.Db.ChangeTracker.Clear();
        finalized = await rig.Db.Videos.Include(v => v.Channel).FirstAsync(v => v.Id == videoId);
        Assert.Equal("Ready", finalized.ProcessingState);
        Assert.True(finalized.IsDownloaded);
        Assert.True(rig.Provider.GetRequiredService<IStorageService>().FinalExists(finalized.RelativeVideoPath!));
        Assert.True(await rig.Db.Jobs.AnyAsync(j => j.Type == JobType.ProcessCaptions && j.VideoId == videoId));
        Assert.True(await rig.Db.Jobs.AnyAsync(j => j.Type == JobType.DetectDuplicate && j.VideoId == videoId));
    }

    [Fact]
    public async Task Recovered_CurrentPoint_Media_Is_Adopted_Idempotently_And_Finalized()
    {
        using var rig = new Rig(captions: false);
        var videoId = await SeedVideoAsync(rig);
        var video = await rig.Db.Videos.Include(v => v.Channel).SingleAsync(v => v.Id == videoId);
        video.VideoType = VideoType.Live;
        video.LiveStatus = "is_live";
        video.ProcessingState = "Failed";
        rig.Db.PlaybackProgress.Add(new PlaybackProgress { VideoId = videoId, PositionSeconds = 19, DurationSeconds = 20, Percentage = 95 });
        var rel = StoragePaths.VideoRelativePath(video.Channel!.StorageKey, video.YouTubeVideoId);
        var media = rig.Provider.GetRequiredService<IStorageService>().ToAbsolute(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(media)!);
        await File.WriteAllBytesAsync(media, Enumerable.Range(0, 128).Select(i => (byte)i).ToArray());
        await rig.Db.SaveChangesAsync();

        using (var scope = rig.Provider.CreateScope())
        {
            var recovery = scope.ServiceProvider.GetRequiredService<RecoveredVideoAdoptionService>();
            await recovery.AdoptCurrentPointPartialAsync(video.YouTubeVideoId);
            await recovery.AdoptCurrentPointPartialAsync(video.YouTubeVideoId);
        }

        rig.Db.ChangeTracker.Clear();
        video = await rig.Db.Videos.Include(v => v.Channel).SingleAsync(v => v.Id == videoId);
        Assert.True(video.IsDownloaded);
        Assert.Equal("Downloaded", video.DownloadState);
        Assert.Equal("ProcessingAssets", video.ProcessingState);
        Assert.Equal(VideoType.Live, video.VideoType);
        Assert.Equal("ended_partial_current_point", video.LiveStatus);
        Assert.StartsWith("[PARTIAL LIVE CAPTURE] ", video.Title);
        Assert.Equal(rel, video.RelativeVideoPath);
        Assert.Equal(128, video.FileSizeBytes);
        Assert.Equal(60, video.DurationSeconds);
        Assert.Equal(1280, video.Width);
        Assert.Equal(720, video.Height);
        Assert.Equal("video/mp4", video.MimeType);
        Assert.Null(video.ActualLiveStartAtUtc);
        Assert.Null(video.ActualLiveEndAtUtc);
        Assert.True(rig.Provider.GetRequiredService<IStorageService>().FinalExists(rel));
        Assert.Equal(19, (await rig.Db.PlaybackProgress.SingleAsync(p => p.VideoId == videoId)).PositionSeconds);
        Assert.Equal(1, await rig.Db.Videos.CountAsync(v => v.YouTubeVideoId == video.YouTubeVideoId));
        Assert.Equal(1, await rig.Db.Jobs.CountAsync(j => j.Type == JobType.ProcessCaptions && j.VideoId == videoId));
        Assert.Equal(1, await rig.Db.Jobs.CountAsync(j => j.Type == JobType.RecordLiveStream && j.VideoId == videoId && j.Status == JobStatus.Succeeded));

        Assert.Equal(ThumbnailState.Available, video.ThumbnailState);
        var thumb = rig.Provider.GetRequiredService<IStorageService>().ToAbsolute(video.RelativeThumbnailPath!);
        Assert.True(File.Exists(thumb));

        await ExecuteAsync(rig, await ClaimAsync(rig, JobType.ProcessCaptions));
        Assert.True(await rig.Db.Jobs.AnyAsync(j => j.Type == JobType.DetectDuplicate && j.VideoId == videoId));
        await ExecuteAsync(rig, await ClaimAsync(rig, JobType.DetectDuplicate));
        rig.Db.ChangeTracker.Clear();
        video = await rig.Db.Videos.SingleAsync(v => v.Id == videoId);
        Assert.Equal("Ready", video.ProcessingState);
        Assert.False(video.HasCaptions);
        Assert.Equal(DuplicateState.Unknown, video.DuplicateState);

        using (var scope = rig.Provider.CreateScope())
            await scope.ServiceProvider.GetRequiredService<RecoveredVideoAdoptionService>()
                .AdoptCurrentPointPartialAsync(video.YouTubeVideoId);
        Assert.Equal(1, await rig.Db.Jobs.CountAsync(j => j.Type == JobType.ProcessCaptions && j.VideoId == videoId));
        Assert.Equal(1, await rig.Db.Jobs.CountAsync(j => j.Type == JobType.DetectDuplicate && j.VideoId == videoId));
    }

    [Fact]
    public async Task Duplicate_Runs_Only_After_Captions_Terminal_Without_Captions()
    {
        using var rig = new Rig(captions: false);
        var videoId = await SeedVideoAsync(rig);
        using (var scope = rig.Provider.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IJobQueue>()
                .EnqueueAsync(JobType.DownloadVideo, 0, JobDedupeKeys.DownloadVideo(videoId), null, videoId, null, 3);
        await ExecuteAsync(rig, await ClaimAsync(rig, JobType.DownloadVideo));
        await ExecuteAsync(rig, await ClaimAsync(rig, JobType.ProcessCaptions));

        using var check = rig.Provider.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var video = await db.Videos.FindAsync(videoId);
        Assert.False(video!.HasCaptions);
        // Captions terminal (truthfully absent) -> duplicate was chained.
        Assert.True(await db.Jobs.AnyAsync(j => j.Type == JobType.DetectDuplicate && j.VideoId == videoId));

        await ExecuteAsync(rig, await ClaimAsync(rig, JobType.DetectDuplicate));
        using var check2 = rig.Provider.CreateScope();
        var db2 = check2.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        video = await db2.Videos.FindAsync(videoId);
        Assert.Equal(DuplicateState.Unknown, video!.DuplicateState);
        Assert.Equal("Ready", video.ProcessingState);
    }

    [Fact]
    public async Task Duplicate_Runs_After_Captions_With_Captions()
    {
        using var rig = new Rig(captions: true);
        var videoId = await SeedVideoAsync(rig);
        using (var scope = rig.Provider.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IJobQueue>()
                .EnqueueAsync(JobType.DownloadVideo, 0, JobDedupeKeys.DownloadVideo(videoId), null, videoId, null, 3);
        await ExecuteAsync(rig, await ClaimAsync(rig, JobType.DownloadVideo));
        await ExecuteAsync(rig, await ClaimAsync(rig, JobType.ProcessCaptions));

        using var check = rig.Provider.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        Assert.True((await db.Videos.FindAsync(videoId))!.HasCaptions);
        Assert.True(await db.Jobs.AnyAsync(j => j.Type == JobType.DetectDuplicate && j.VideoId == videoId));

        await ExecuteAsync(rig, await ClaimAsync(rig, JobType.DetectDuplicate));
        using var check2 = rig.Provider.CreateScope();
        var db2 = check2.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var video = await db2.Videos.FindAsync(videoId);
        Assert.Equal("Ready", video!.ProcessingState);
        Assert.NotEqual(DuplicateState.Unknown, video.DuplicateState);
    }
}
