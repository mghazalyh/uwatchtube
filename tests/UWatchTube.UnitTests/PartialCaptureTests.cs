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
/// A stream killed mid-capture (e.g. YouTube ToS removal) must finalize the
/// recorded partial as a playable video — never delete it. Regression test
/// for the xVv3FxBeYXM incident.
/// </summary>
public sealed class PartialCaptureTests
{
    private sealed class KillingYtDlp : IYtDlpService
    {
        public bool WritePartial;
        public bool SucceedWithFile;
        public bool SucceedDownload;
        public Func<string, VideoProbeResult>? LiveFunc;
        public (bool Available, string? Error) VodResult = (true, null);
        public Task<VideoProbeResult> ProbeAsync(string url, CancellationToken ct = default)
            => Task.FromResult(new VideoProbeResult(true, "vid", "title", "none", false, null, "UC1", "Ch"));
        public Task<DownloadResult> DownloadAsync(string url, string tmp, string? fmt, IProgress<DownloadProgress>? prog, CancellationToken ct = default)
        {
            if (!SucceedDownload)
                return Task.FromResult(new DownloadResult(false, null, null, null, 1, "unused", false));
            return DownloadAsyncOk(tmp, ct);
        }
        private static async Task<DownloadResult> DownloadAsyncOk(string tmp, CancellationToken ct)
        {
            await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 }, ct);
            return new DownloadResult(true, tmp, 4, 60, 0, null, false);
        }
        public Task<VideoProbeResult> ProbeLiveAsync(string url, CancellationToken ct = default)
            => Task.FromResult(LiveFunc?.Invoke(url) ?? new VideoProbeResult(false, null, null, "not_live", false, null, null, null));
        public async Task<DownloadResult> RecordLiveAsync(string url, string tmp, IProgress<DownloadProgress>? prog, Action<string>? onLiveMode = null, CancellationToken ct = default)
        {
            onLiveMode?.Invoke("FromStart");
            if (SucceedWithFile)
            {
                // Recorder exits 0 with a truncated file (early death).
                await File.WriteAllBytesAsync(tmp, new byte[512 * 1024], ct);
                return new DownloadResult(true, tmp, 512 * 1024, null, 0, null, false);
            }
            if (WritePartial)
            {
                // Simulate yt-dlp's .part file with 3.5h of recorded media,
                // returned the way the real recorder does after interruption.
                var part = tmp + ".part";
                await File.WriteAllBytesAsync(part, new byte[1024 * 1024], ct);
                return new DownloadResult(false, part, 1024 * 1024, null, 1, "ERROR: [youtube] xyz: This video has been removed for violating YouTube's Terms of Service", false) { PartialCapture = true };
            }
            return new DownloadResult(false, null, null, null, 1, "ERROR: [youtube] xyz: This video has been removed for violating YouTube's Terms of Service", false);
        }
        public Task<IReadOnlyList<CaptionDownload>> DownloadCaptionsAsync(string url, string dir, string? lang, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CaptionDownload>>(Array.Empty<CaptionDownload>());
        public Task<(bool Available, string? Error)> CheckVodAvailableAsync(string youtubeVideoId, CancellationToken ct = default)
            => Task.FromResult(VodResult);
    }

    private sealed class OkThumbs : IThumbnailService
    {
        public Task<ThumbnailResult> FetchAndStoreAsync(Guid videoId, string? jobId = null, CancellationToken ct = default)
            => Task.FromResult(new ThumbnailResult(false, null, null, null, "skipped in test", false));
    }

    private static (ServiceProvider sp, UWatchTubeDbContext db, string tempRoot, KillingYtDlp yt) Create(bool writePartial, bool succeedWithFile = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "uwt-partial-" + Guid.NewGuid().ToString("N"));
        var media = Path.Combine(root, "media");
        var temp = Path.Combine(root, "temp");
        Directory.CreateDirectory(media);
        Directory.CreateDirectory(temp);
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var yt = new KillingYtDlp { WritePartial = writePartial, SucceedWithFile = succeedWithFile };
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton(Options.Create(new UWatchTubeOptions()));
        services.AddSingleton<IStorageHealth>(new TestStorageHealth(media, temp));
        services.AddDbContext<UWatchTubeDbContext>(o => o.UseSqlite(conn));
        services.AddScoped<IYouTubeApiClient>(_ => new FakeYouTubeClient());
        services.AddScoped<IYtDlpService>(_ => yt);
        services.AddScoped<IFfmpegService>(_ => new FakeFfmpeg());
        services.AddScoped<IThumbnailService>(_ => new OkThumbs());
        services.AddScoped<IStorageService>(sp => new StorageService(
            Options.Create(new UWatchTubeOptions { MediaRoot = media, TempRoot = temp, LogsRoot = Path.Combine(root, "logs") }),
            new TestStorageHealth(media, temp),
            sp.GetRequiredService<ILogger<StorageService>>()));
        services.AddScoped<IJobQueue>(sp => new EfJobQueue(
            sp.GetRequiredService<UWatchTubeDbContext>(), sp.GetRequiredService<ILogger<EfJobQueue>>(), sp.GetRequiredService<IServiceScopeFactory>()));
        services.AddScoped<ISettingsService>(sp => new SettingsService(
            sp.GetRequiredService<UWatchTubeDbContext>(),
            Options.Create(new UWatchTubeOptions()),
            sp.GetRequiredService<ILogger<SettingsService>>()));
        services.AddScoped<JobDispatcher>(sp => new JobDispatcher(sp, sp.GetRequiredService<ILogger<JobDispatcher>>()));
        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<UWatchTubeDbContext>();
        db.Database.EnsureCreated();
        return (sp, db, temp, yt);
    }

    private static async Task<(Video video, Job job)> SeedLiveAsync(UWatchTubeDbContext db)
    {
        var ch = new Channel { YouTubeChannelId = "UC1234567890123456789012", Name = "C", StorageKey = "UC1234567890123456789012" };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var v = new Video
        {
            YouTubeVideoId = "killedlive1", ChannelId = ch.Id, Title = "Killed live",
            VideoType = VideoType.Live, LiveStatus = "is_live",
            ActualLiveStartAtUtc = DateTimeOffset.UtcNow.AddHours(-3),
            DownloadState = "Downloading", ProcessingState = "RecordingLive",
        };
        db.Videos.Add(v);
        await db.SaveChangesAsync();
        var j = new Job
        {
            Type = JobType.RecordLiveStream, Status = JobStatus.Queued, MaxAttempts = 3,
            DedupeKey = "record-live:killedlive1", ChannelId = ch.Id, VideoId = v.Id,
        };
        db.Jobs.Add(j);
        await db.SaveChangesAsync();
        return (v, j);
    }

    [Fact]
    public void FindPartialCapture_Prefers_Largest_Media_File()
    {
        var dir = Path.Combine(Path.GetTempPath(), "uwt-find-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var target = Path.Combine(dir, "vid_live_abc123.mp4");
            File.WriteAllBytes(Path.Combine(dir, "vid_live_abc123.mp4.ytdl"), new byte[10]);
            File.WriteAllBytes(target + ".part", new byte[100]);
            File.WriteAllBytes(Path.Combine(dir, "vid_live_abc123.f137.mp4.part"), new byte[5000]);
            File.WriteAllBytes(Path.Combine(dir, "unrelated.mp4.part"), new byte[99999]);
            var found = YtDlpService.FindPartialCapture(target);
            Assert.Equal(Path.Combine(dir, "vid_live_abc123.f137.mp4.part"), found);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void FindPartialCapture_Returns_Null_When_Nothing_Recorded()
    {
        var dir = Path.Combine(Path.GetTempPath(), "uwt-find-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var target = Path.Combine(dir, "vid_live_empty.mp4");
            File.WriteAllBytes(target + ".part", Array.Empty<byte>());
            Assert.Null(YtDlpService.FindPartialCapture(target));
            Assert.Null(YtDlpService.FindPartialCapture(Path.Combine(dir, "vid_live_missing.mp4")));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void DeleteLiveLeftovers_Keeps_Media_Removes_Sidecars()
    {
        var dir = Path.Combine(Path.GetTempPath(), "uwt-left-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var target = Path.Combine(dir, "vid_live_abc123.mp4");
            var part = target + ".part";
            var frag = Path.Combine(dir, "vid_live_abc123.f137.mp4.part");
            var ytdl = target + ".ytdl";
            var done = Path.Combine(dir, "vid_live_abc123.mp4");
            File.WriteAllBytes(part, new byte[100]);
            File.WriteAllBytes(frag, new byte[100]);
            File.WriteAllBytes(ytdl, new byte[10]);
            File.WriteAllBytes(done, new byte[100]);
            YtDlpService.DeleteLiveLeftovers(target);
            Assert.True(File.Exists(part));
            Assert.True(File.Exists(frag));
            Assert.True(File.Exists(done));
            Assert.False(File.Exists(ytdl));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task Killed_Stream_Finalizes_Partial_As_Playable_Video()
    {
        var (sp, db, temp, _) = Create(writePartial: true);
        try
        {
            var (v, j) = await SeedLiveAsync(db);
            var dispatcher = sp.GetRequiredService<JobDispatcher>();
            await dispatcher.ExecuteAsync(new ClaimedJob(j.Id, JobType.RecordLiveStream, v.ChannelId, v.Id, null, 1, j.DedupeKey), CancellationToken.None);

            using var verify = sp.CreateScope();
            var db2 = verify.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            var got = await db2.Videos.AsNoTracking().FirstAsync(x => x.Id == v.Id);
            Assert.True(got.IsDownloaded);
            Assert.Equal("Downloaded", got.DownloadState);
            Assert.Equal("was_live", got.LiveStatus);
            Assert.NotNull(got.ActualLiveEndAtUtc);
            Assert.True(got.IsPartialCapture);
            Assert.Contains("violating", got.CaptureNote);
            Assert.NotNull(got.RelativeVideoPath);
            var storage = verify.ServiceProvider.GetRequiredService<IStorageService>();
            Assert.True(File.Exists(storage.ToAbsolute(got.RelativeVideoPath!)));
            var jj = await db2.Jobs.AsNoTracking().FirstAsync(x => x.Id == j.Id);
            Assert.Equal(JobStatus.Succeeded, jj.Status);
            // No orphaned partial left behind in temp.
            Assert.Empty(Directory.GetFiles(temp, "*killedlive1*"));
        }
        finally
        {
            await sp.DisposeAsync();
            try { Directory.Delete(Path.GetDirectoryName(temp)!, true); } catch { }
        }
    }

    [Fact]
    public async Task Recorder_Exit_With_Truncated_File_Retries_While_Live()
    {
        // yt-dlp exits 0 with a 10-minute file while the stream is still live:
        // keep the partial, stay live, and retry instead of closing.
        var (sp, db, temp, yt) = Create(writePartial: false, succeedWithFile: true);
        try
        {
            yt.LiveFunc = url => url.Contains("watch?v=")
                ? new VideoProbeResult(true, "killedlive1", "Live", "is_live", true, DateTimeOffset.UtcNow.AddHours(-1), null, null)
                : new VideoProbeResult(false, null, null, "not_live", false, null, null, null);
            var (v, j) = await SeedLiveAsync(db);
            var dispatcher = sp.GetRequiredService<JobDispatcher>();
            await dispatcher.ExecuteAsync(new ClaimedJob(j.Id, JobType.RecordLiveStream, v.ChannelId, v.Id, null, 1, j.DedupeKey), CancellationToken.None);

            using var verify = sp.CreateScope();
            var db2 = verify.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            var got = await db2.Videos.AsNoTracking().FirstAsync(x => x.Id == v.Id);
            Assert.True(got.IsDownloaded);
            Assert.True(got.IsPartialCapture);
            Assert.Equal("is_live", got.LiveStatus);
            Assert.Null(got.ActualLiveEndAtUtc);
            var jj = await db2.Jobs.AsNoTracking().FirstAsync(x => x.Id == j.Id);
            Assert.Equal(JobStatus.RetryWaiting, jj.Status);

            // Stream ends; the retry finalizes cleanly.
            yt.LiveFunc = _ => new VideoProbeResult(false, null, null, "not_live", false, null, null, null);
            var dispatcher2 = verify.ServiceProvider.GetRequiredService<JobDispatcher>();
            var retry = await db2.Jobs.AsNoTracking().FirstAsync(x => x.Id == j.Id);
            await dispatcher2.ExecuteAsync(new ClaimedJob(retry.Id, JobType.RecordLiveStream, v.ChannelId, v.Id, null, retry.AttemptCount, retry.DedupeKey), CancellationToken.None);
            using var verify2 = sp.CreateScope();
            var db3 = verify2.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            var done = await db3.Videos.AsNoTracking().FirstAsync(x => x.Id == v.Id);
            Assert.Equal("was_live", done.LiveStatus);
            Assert.NotNull(done.ActualLiveEndAtUtc);
            var jj2 = await db3.Jobs.AsNoTracking().FirstAsync(x => x.Id == j.Id);
            Assert.Equal(JobStatus.Succeeded, jj2.Status);
        }
        finally
        {
            await sp.DisposeAsync();
            try { Directory.Delete(Path.GetDirectoryName(temp)!, true); } catch { }
        }
    }

    [Fact]
    public async Task Monitor_Finds_Premiere_Invisible_To_Channel_Probe()
    {
        var (sp, db, temp, yt) = Create(writePartial: false);
        try
        {
            var ch = new Channel { YouTubeChannelId = "UC1234567890123456789012", Name = "C", StorageKey = "UC1234567890123456789012", IsEnabled = true, MonitorLive = true, MonitorUploads = false };
            db.Channels.Add(ch);
            await db.SaveChangesAsync();
            var prem = new Video
            {
                YouTubeVideoId = "premlive1", ChannelId = ch.Id, Title = "Premiere",
                VideoType = VideoType.Premiere, LiveStatus = "upcoming",
            };
            db.Videos.Add(prem);
            await db.SaveChangesAsync();
            var monitor = new Job { Type = JobType.MonitorLiveChannel, Status = JobStatus.Running, MaxAttempts = 2, DedupeKey = "monitor-live:test", ChannelId = ch.Id };
            db.Jobs.Add(monitor);
            await db.SaveChangesAsync();
            // Channel /live sees nothing; the premiere watch URL is live.
            yt.LiveFunc = url => url.Contains("watch?v=premlive1")
                ? new VideoProbeResult(true, "premlive1", "Premiere live", "is_live", true, DateTimeOffset.UtcNow.AddMinutes(-5), null, null)
                : new VideoProbeResult(false, null, null, "not_live", false, null, null, null);

            var dispatcher = sp.GetRequiredService<JobDispatcher>();
            await dispatcher.ExecuteAsync(new ClaimedJob(monitor.Id, JobType.MonitorLiveChannel, ch.Id, null, null, 1, monitor.DedupeKey), CancellationToken.None);

            using var verify = sp.CreateScope();
            var db2 = verify.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            var cap = await db2.Jobs.AsNoTracking().FirstOrDefaultAsync(x => x.Type == JobType.RecordLiveStream && x.DedupeKey == "record-live:premlive1");
            Assert.NotNull(cap);
            var pv = await db2.Videos.AsNoTracking().FirstAsync(x => x.Id == prem.Id);
            Assert.Equal("is_live", pv.LiveStatus);
        }
        finally
        {
            await sp.DisposeAsync();
            try { Directory.Delete(Path.GetDirectoryName(temp)!, true); } catch { }
        }
    }

    [Fact]
    public async Task No_Bytes_Still_Fails_Honestly()
    {
        var (sp, db, _, _) = Create(writePartial: false);
        try
        {
            var (v, j) = await SeedLiveAsync(db);
            var dispatcher = sp.GetRequiredService<JobDispatcher>();
            await dispatcher.ExecuteAsync(new ClaimedJob(j.Id, JobType.RecordLiveStream, v.ChannelId, v.Id, null, 1, j.DedupeKey), CancellationToken.None);

            using var verify = sp.CreateScope();
            var db2 = verify.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            var got = await db2.Videos.AsNoTracking().FirstAsync(x => x.Id == v.Id);
            Assert.False(got.IsDownloaded);
            Assert.False(got.IsPartialCapture);
            Assert.Null(got.RelativeVideoPath);
            var jj = await db2.Jobs.AsNoTracking().FirstAsync(x => x.Id == j.Id);
            // Permanent removal error: honest terminal failure, nothing kept.
            Assert.Equal(JobStatus.Failed, jj.Status);
        }
        finally
        {
            await sp.DisposeAsync();
        }
    }

    [Fact]
    public async Task FetchLiveVod_Enqueues_Download_When_Available()
    {
        var (sp, db, _, yt) = Create(writePartial: false);
        try
        {
            yt.VodResult = (true, null);
            var (v, _) = await SeedLiveAsync(db);
            using (var s = sp.CreateScope())
            {
                var d = s.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
                var row = await d.Videos.FirstAsync(x => x.Id == v.Id);
                row.IsPartialCapture = true;
                row.CaptureNote = "interrupted";
                row.IsDownloaded = true;
                row.DownloadState = "Downloaded";
                await d.SaveChangesAsync();
            }
            var fetch = new Job { Type = JobType.FetchLiveVod, Status = JobStatus.Queued, MaxAttempts = 8, DedupeKey = "fetch-live-vod:killedlive1", ChannelId = v.ChannelId, VideoId = v.Id };
            using (var s = sp.CreateScope())
            {
                var d = s.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
                d.Jobs.Add(fetch);
                await d.SaveChangesAsync();
            }
            var dispatcher = sp.GetRequiredService<JobDispatcher>();
            await dispatcher.ExecuteAsync(new ClaimedJob(fetch.Id, JobType.FetchLiveVod, v.ChannelId, v.Id, null, 1, fetch.DedupeKey), CancellationToken.None);

            using var verify = sp.CreateScope();
            var db2 = verify.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            Assert.True(await db2.Jobs.AnyAsync(x => x.Type == JobType.DownloadVideo && x.VideoId == v.Id && x.Status == JobStatus.Queued));
            Assert.Equal(JobStatus.Succeeded, (await db2.Jobs.AsNoTracking().FirstAsync(x => x.Id == fetch.Id)).Status);
        }
        finally { await sp.DisposeAsync(); }
    }

    [Fact]
    public async Task FetchLiveVod_Quiet_When_MembersOnly()
    {
        var (sp, db, _, yt) = Create(writePartial: false);
        try
        {
            yt.VodResult = (false, "ERROR: [youtube] xyz: Join this channel to get access to members-only content like this video");
            var (v, _) = await SeedLiveAsync(db);
            var fetch = new Job { Type = JobType.FetchLiveVod, Status = JobStatus.Queued, MaxAttempts = 8, DedupeKey = "fetch-live-vod:killedlive1", ChannelId = v.ChannelId, VideoId = v.Id };
            using (var s = sp.CreateScope())
            {
                var d = s.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
                d.Jobs.Add(fetch);
                await d.SaveChangesAsync();
            }
            var dispatcher = sp.GetRequiredService<JobDispatcher>();
            await dispatcher.ExecuteAsync(new ClaimedJob(fetch.Id, JobType.FetchLiveVod, v.ChannelId, v.Id, null, 1, fetch.DedupeKey), CancellationToken.None);

            using var verify = sp.CreateScope();
            var db2 = verify.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            Assert.False(await db2.Jobs.AnyAsync(x => x.Type == JobType.DownloadVideo && x.VideoId == v.Id));
            Assert.Equal(JobStatus.Succeeded, (await db2.Jobs.AsNoTracking().FirstAsync(x => x.Id == fetch.Id)).Status);
        }
        finally { await sp.DisposeAsync(); }
    }

    [Fact]
    public async Task FetchLiveVod_Retries_When_Processing()
    {
        var (sp, db, _, yt) = Create(writePartial: false);
        try
        {
            yt.VodResult = (false, "transient: network timeout");
            var (v, _) = await SeedLiveAsync(db);
            var fetch = new Job { Type = JobType.FetchLiveVod, Status = JobStatus.Queued, MaxAttempts = 8, DedupeKey = "fetch-live-vod:killedlive1", ChannelId = v.ChannelId, VideoId = v.Id };
            using (var s = sp.CreateScope())
            {
                var d = s.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
                d.Jobs.Add(fetch);
                await d.SaveChangesAsync();
            }
            var dispatcher = sp.GetRequiredService<JobDispatcher>();
            await dispatcher.ExecuteAsync(new ClaimedJob(fetch.Id, JobType.FetchLiveVod, v.ChannelId, v.Id, null, 1, fetch.DedupeKey), CancellationToken.None);

            using var verify = sp.CreateScope();
            var db2 = verify.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            Assert.Equal(JobStatus.RetryWaiting, (await db2.Jobs.AsNoTracking().FirstAsync(x => x.Id == fetch.Id)).Status);
        }
        finally { await sp.DisposeAsync(); }
    }

    [Fact]
    public async Task Download_Clears_Partial_Flag()
    {
        var (sp, db, _, yt) = Create(writePartial: false);
        try
        {
            yt.SucceedDownload = true;
            var (v, j) = await SeedLiveAsync(db);
            using (var s = sp.CreateScope())
            {
                var d = s.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
                var row = await d.Videos.FirstAsync(x => x.Id == v.Id);
                row.IsPartialCapture = true;
                row.CaptureNote = "interrupted";
                row.DurationSeconds = 300;
                await d.SaveChangesAsync();
            }
            // FakeYtDlp.DownloadAsync writes bytes + succeeds; FakeFfmpeg probes 60s.
            var dl = new Job { Type = JobType.DownloadVideo, Status = JobStatus.Queued, MaxAttempts = 3, DedupeKey = JobDedupeKeys.DownloadVideo(v.Id), ChannelId = v.ChannelId, VideoId = v.Id };
            using (var s = sp.CreateScope())
            {
                var d = s.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
                d.Jobs.Add(dl);
                await d.SaveChangesAsync();
            }
            // Swap the yt-dlp fake for one that succeeds downloads.
            var dispatcher = sp.GetRequiredService<JobDispatcher>();
            await dispatcher.ExecuteAsync(new ClaimedJob(dl.Id, JobType.DownloadVideo, v.ChannelId, v.Id, null, 1, dl.DedupeKey), CancellationToken.None);

            using var verify = sp.CreateScope();
            var db2 = verify.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            var got = await db2.Videos.AsNoTracking().FirstAsync(x => x.Id == v.Id);
            Assert.True(got.IsDownloaded);
            Assert.False(got.IsPartialCapture);
            Assert.Contains("VOD fetch", got.CaptureNote);
        }
        finally { await sp.DisposeAsync(); }
    }

    [Fact]
    public async Task RepairFaststart_Normalizes_File()
    {
        var (sp, db, _, _) = Create(writePartial: false);
        try
        {
            var (v, _) = await SeedLiveAsync(db);
            var storage = sp.GetRequiredService<IStorageService>();
            var dir = Path.Combine(storage.MediaRoot, "UC1234567890123456789012", "killedlive1");
            Directory.CreateDirectory(dir);
            var rel = "UC1234567890123456789012/killedlive1/video.mp4";
            await File.WriteAllBytesAsync(Path.Combine(dir, "video.mp4"), new byte[4096]);
            using (var s = sp.CreateScope())
            {
                var d = s.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
                var row = await d.Videos.FirstAsync(x => x.Id == v.Id);
                row.RelativeVideoPath = rel;
                row.IsDownloaded = true;
                row.DownloadState = "Downloaded";
                await d.SaveChangesAsync();
            }
            var rep = new Job { Type = JobType.RepairFaststart, Status = JobStatus.Queued, MaxAttempts = 3, DedupeKey = JobDedupeKeys.RepairFaststart(v.Id), ChannelId = v.ChannelId, VideoId = v.Id };
            using (var s = sp.CreateScope())
            {
                var d = s.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
                d.Jobs.Add(rep);
                await d.SaveChangesAsync();
            }
            var dispatcher = sp.GetRequiredService<JobDispatcher>();
            await dispatcher.ExecuteAsync(new ClaimedJob(rep.Id, JobType.RepairFaststart, v.ChannelId, v.Id, null, 1, rep.DedupeKey), CancellationToken.None);

            using var verify = sp.CreateScope();
            var db2 = verify.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            Assert.Equal(JobStatus.Succeeded, (await db2.Jobs.AsNoTracking().FirstAsync(x => x.Id == rep.Id)).Status);
            Assert.True(File.Exists(Path.Combine(dir, "video.mp4")));
        }
        finally { await sp.DisposeAsync(); }
    }

    [Fact]
    public void IsFastStart_Detects_Atom_Order()
    {
        var dir = Path.Combine(Path.GetTempPath(), "uwt-fs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            static void WriteAtom(string path, params (string type, byte[] payload)[] atoms)
            {
                using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
                foreach (var (type, payload) in atoms)
                {
                    var size = (uint)(8 + payload.Length);
                    fs.Write(new[] { (byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size }, 0, 4);
                    fs.Write(System.Text.Encoding.ASCII.GetBytes(type), 0, 4);
                    fs.Write(payload, 0, payload.Length);
                }
            }
            var good = Path.Combine(dir, "good.mp4");
            WriteAtom(good, ("ftyp", new byte[8]), ("moov", new byte[8]), ("mdat", new byte[8]));
            Assert.True(FfmpegService.IsFastStart(good));
            var bad = Path.Combine(dir, "bad.mp4");
            WriteAtom(bad, ("ftyp", new byte[8]), ("mdat", new byte[8]), ("moov", new byte[8]));
            Assert.False(FfmpegService.IsFastStart(bad));
            var empty = Path.Combine(dir, "empty.mp4");
            File.WriteAllBytes(empty, Array.Empty<byte>());
            Assert.False(FfmpegService.IsFastStart(empty));
            Assert.False(FfmpegService.IsFastStart(Path.Combine(dir, "missing.mp4")));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task Cleanup_Requeues_Stale_Duplicate_Checks()
    {
        var (sp, db, _, _) = Create(writePartial: false);
        try
        {
            var ch = new Channel { YouTubeChannelId = "UC1234567890123456789012", Name = "C", StorageKey = "UC1234567890123456789012" };
            db.Channels.Add(ch);
            await db.SaveChangesAsync();
            // Stale: downloaded, usable captions, never conclusively checked.
            var stale = new Video
            {
                YouTubeVideoId = "stale1", ChannelId = ch.Id, Title = "Stale",
                DurationSeconds = 3600, IsDownloaded = true, DownloadState = "Downloaded",
                ProcessingState = "Downloaded", DuplicateState = DuplicateState.Unknown,
                UpdatedAtUtc = DateTimeOffset.UtcNow.AddDays(-30),
            };
            // Fresh unique: must not be requeued.
            var fresh = new Video
            {
                YouTubeVideoId = "fresh1", ChannelId = ch.Id, Title = "Fresh",
                DurationSeconds = 3600, IsDownloaded = true, DownloadState = "Downloaded",
                ProcessingState = "Ready", DuplicateState = DuplicateState.Unique,
            };
            // No usable captions: must not be requeued.
            var nocaps = new Video
            {
                YouTubeVideoId = "nocaps1", ChannelId = ch.Id, Title = "NoCaps",
                DurationSeconds = 3600, IsDownloaded = true, DownloadState = "Downloaded",
                ProcessingState = "Ready", DuplicateState = DuplicateState.Unknown,
            };
            db.Videos.AddRange(stale, fresh, nocaps);
            await db.SaveChangesAsync();
            db.Captions.Add(new Caption
            {
                VideoId = stale.Id, Language = "en", Kind = CaptionKind.Manual,
                NormalizedText = "some transcript words here", NormalizedHash = "abc123",
                MinHashSignature = new string('0', 64), WordCount = 5, RawText = "raw",
            });
            await db.SaveChangesAsync();
            var cleanup = new Job { Type = JobType.Cleanup, Status = JobStatus.Queued, MaxAttempts = 2, DedupeKey = "cleanup:test" };
            db.Jobs.Add(cleanup);
            await db.SaveChangesAsync();

            var dispatcher = sp.GetRequiredService<JobDispatcher>();
            await dispatcher.ExecuteAsync(new ClaimedJob(cleanup.Id, JobType.Cleanup, null, null, null, 1, cleanup.DedupeKey), CancellationToken.None);

            using var verify = sp.CreateScope();
            var db2 = verify.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            Assert.True(await db2.Jobs.AnyAsync(j => j.Type == JobType.DetectDuplicate && j.VideoId == stale.Id));
            Assert.False(await db2.Jobs.AnyAsync(j => j.Type == JobType.DetectDuplicate && j.VideoId == fresh.Id));
            Assert.False(await db2.Jobs.AnyAsync(j => j.Type == JobType.DetectDuplicate && j.VideoId == nocaps.Id));
        }
        finally { await sp.DisposeAsync(); }
    }
}
