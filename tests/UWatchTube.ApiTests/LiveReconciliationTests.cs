using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using UWatchTube.Application;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.ApiTests;

/// <summary>
/// Regression coverage for the stale-live lifecycle: when the canonical channel
/// probe reports NO current broadcast, a lingering Queued/RetryWaiting capture
/// must be terminated (not left as a two-hour "LIVE · RETRYING" timer) and the
/// old live video must be marked ended.
/// </summary>
public sealed class LiveReconciliationTests : IClassFixture<CustomFactory>
{
    private readonly CustomFactory _factory;
    public LiveReconciliationTests(CustomFactory factory) => _factory = factory;

    [Fact]
    public async Task No_Current_Live_Terminates_Stale_Capture_And_Ends_Video()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();

        var marker = "UCLR" + Guid.NewGuid().ToString("N")[..16];
        var ch = new Channel
        {
            YouTubeChannelId = marker,
            Handle = "@recon",
            Name = "Recon",
            StorageKey = marker,
            IsEnabled = true,
            MonitorLive = true,
            MonitorUploads = false,
        };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();

        var video = new Video
        {
            YouTubeVideoId = "stale" + Guid.NewGuid().ToString("N")[..6],
            ChannelId = ch.Id,
            Title = "Ended stream",
            VideoType = VideoType.Live,
            LiveStatus = "is_live",
            ActualLiveStartAtUtc = DateTimeOffset.UtcNow - TimeSpan.FromHours(5),
            ActualLiveEndAtUtc = null,
            DownloadState = "Failed",
            ProcessingState = "CaptureBlocked",
        };
        db.Videos.Add(video);
        await db.SaveChangesAsync();

        var queued = new Job
        {
            Type = JobType.RecordLiveStream, Status = JobStatus.Queued, MaxAttempts = 3,
            DedupeKey = "record-live:" + video.YouTubeVideoId, ChannelId = ch.Id, VideoId = video.Id,
        };
        var retry = new Job
        {
            Type = JobType.RecordLiveStream, Status = JobStatus.RetryWaiting, MaxAttempts = 3,
            AttemptCount = 1, NextAttemptAtUtc = DateTimeOffset.UtcNow + TimeSpan.FromHours(2),
            ProgressText = "Retrying capture at 06:59:44 UTC", LastError = "Canceled",
            DedupeKey = "record-live-2:" + video.YouTubeVideoId, ChannelId = ch.Id, VideoId = video.Id,
        };
        var monitor = new Job
        {
            Type = JobType.MonitorLiveChannel, Status = JobStatus.Running, MaxAttempts = 2,
            DedupeKey = "monitor-live:" + marker, ChannelId = ch.Id,
        };
        db.Jobs.AddRange(queued, retry, monitor);
        await db.SaveChangesAsync();

        var dispatcher = scope.ServiceProvider.GetRequiredService<JobDispatcher>();
        var claimed = new ClaimedJob(monitor.Id, JobType.MonitorLiveChannel, ch.Id, null, null, 1, monitor.DedupeKey);
        await dispatcher.ExecuteAsync(claimed, CancellationToken.None);

        using var verify = _factory.Services.CreateScope();
        var db2 = verify.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var q = await db2.Jobs.AsNoTracking().FirstAsync(j => j.Id == queued.Id);
        var r = await db2.Jobs.AsNoTracking().FirstAsync(j => j.Id == retry.Id);
        Assert.Equal(JobStatus.Canceled, q.Status);
        Assert.Equal(JobStatus.Canceled, r.Status);
        Assert.NotNull(r.CompletedAtUtc);
        Assert.True(r.CancellationRequested);

        var v = await db2.Videos.AsNoTracking().FirstAsync(x => x.Id == video.Id);
        Assert.Equal("was_live", v.LiveStatus);
        Assert.NotNull(v.ActualLiveEndAtUtc);

        // And the projection the API serves no longer claims a live capture.
        using var api = _factory.CreateClient();
        var body = await api.GetStringAsync("/api/v1/channels");
        Assert.DoesNotContain("LIVE · RETRYING", body);
        Assert.DoesNotContain("CaptureRetrying", body);
    }

    private async Task<Channel> SeedLiveChannelAsync(UWatchTubeDbContext db, string tag)
    {
        var marker = "UC" + tag + Guid.NewGuid().ToString("N")[..16];
        var ch = new Channel
        {
            YouTubeChannelId = marker,
            Handle = "@" + tag.ToLowerInvariant(),
            Name = tag,
            StorageKey = marker,
            IsEnabled = true,
            MonitorLive = true,
            MonitorUploads = false,
        };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        return ch;
    }

    private static void SetLiveProbe(string videoId)
        => FakeYtDlpForApi.ProbeLiveOverride = new VideoProbeResult(true, videoId, "Live " + videoId, "is_live", true, DateTimeOffset.UtcNow.AddHours(-1), null, null);

    // DB holds old live X, YouTube now shows new live Y → X retired, Y gets ONE lifecycle.
    [Fact]
    public async Task New_Live_Id_Retires_Old_And_Starts_One_Lifecycle()
    {
        var newId = "newlive" + Guid.NewGuid().ToString("N")[..6];
        var oldId = "oldlive" + Guid.NewGuid().ToString("N")[..6];
        try
        {
            SetLiveProbe(newId);
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            await db.Database.EnsureCreatedAsync();
            var ch = await SeedLiveChannelAsync(db, "SWITCH");

            var oldVideo = new Video
            {
                YouTubeVideoId = oldId, ChannelId = ch.Id, Title = "Old live",
                VideoType = VideoType.Live, LiveStatus = "is_live",
                ActualLiveStartAtUtc = DateTimeOffset.UtcNow - TimeSpan.FromHours(3),
                ActualLiveEndAtUtc = null, DownloadState = "Failed", ProcessingState = "CaptureBlocked",
            };
            db.Videos.Add(oldVideo);
            await db.SaveChangesAsync();
            var oldRetry = new Job
            {
                Type = JobType.RecordLiveStream, Status = JobStatus.RetryWaiting, MaxAttempts = 3,
                AttemptCount = 1, NextAttemptAtUtc = DateTimeOffset.UtcNow + TimeSpan.FromHours(2),
                DedupeKey = "record-live:" + oldId, ChannelId = ch.Id, VideoId = oldVideo.Id,
            };
            var monitor = new Job
            {
                Type = JobType.MonitorLiveChannel, Status = JobStatus.Running, MaxAttempts = 2,
                DedupeKey = "monitor-live:switch:" + Guid.NewGuid().ToString("N"), ChannelId = ch.Id,
            };
            db.Jobs.AddRange(oldRetry, monitor);
            await db.SaveChangesAsync();

            var dispatcher = scope.ServiceProvider.GetRequiredService<JobDispatcher>();
            await dispatcher.ExecuteAsync(new ClaimedJob(monitor.Id, JobType.MonitorLiveChannel, ch.Id, null, null, 1, monitor.DedupeKey), CancellationToken.None);

            using var verify = _factory.Services.CreateScope();
            var db2 = verify.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            var ov = await db2.Videos.AsNoTracking().FirstAsync(x => x.Id == oldVideo.Id);
            Assert.Equal("was_live", ov.LiveStatus);
            Assert.NotNull(ov.ActualLiveEndAtUtc);
            var oj = await db2.Jobs.AsNoTracking().FirstAsync(j => j.Id == oldRetry.Id);
            Assert.Equal(JobStatus.Canceled, oj.Status);

            var newJobs = await db2.Jobs.AsNoTracking()
                .Where(j => j.Type == JobType.RecordLiveStream && j.DedupeKey == "record-live:" + newId)
                .ToListAsync();
            Assert.Single(newJobs);
            var nv = await db2.Videos.AsNoTracking().FirstAsync(x => x.YouTubeVideoId == newId);
            Assert.Equal("is_live", nv.LiveStatus);
        }
        finally { FakeYtDlpForApi.ProbeLiveOverride = null; }
    }

    // Same live ID on consecutive monitor cycles → no duplicate capture job.
    [Fact]
    public async Task Same_Live_Id_Does_Not_Duplicate_Capture_Job()
    {
        var liveId = "samelive" + Guid.NewGuid().ToString("N")[..6];
        try
        {
            SetLiveProbe(liveId);
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            await db.Database.EnsureCreatedAsync();
            var ch = await SeedLiveChannelAsync(db, "SAME");
            var dispatcher = scope.ServiceProvider.GetRequiredService<JobDispatcher>();
            for (var i = 0; i < 2; i++)
            {
                var monitor = new Job
                {
                    Type = JobType.MonitorLiveChannel, Status = JobStatus.Running, MaxAttempts = 2,
                    DedupeKey = "monitor-live:same:" + Guid.NewGuid().ToString("N"), ChannelId = ch.Id,
                };
                db.Jobs.Add(monitor);
                await db.SaveChangesAsync();
                await dispatcher.ExecuteAsync(new ClaimedJob(monitor.Id, JobType.MonitorLiveChannel, ch.Id, null, null, 1, monitor.DedupeKey), CancellationToken.None);
            }

            using var verify = _factory.Services.CreateScope();
            var db2 = verify.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            var count = await db2.Jobs.AsNoTracking()
                .CountAsync(j => j.Type == JobType.RecordLiveStream && j.DedupeKey == "record-live:" + liveId);
            Assert.Equal(1, count);
        }
        finally { FakeYtDlpForApi.ProbeLiveOverride = null; }
    }

    // Extraction failure ("No video formats found") while the API still reports
    // the video live → RetryWaiting, never an ended state.
    [Fact]
    public async Task Extraction_Failure_While_Live_Stays_RetryWaiting()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var ch = await SeedLiveChannelAsync(db, "FAIL");
        var video = new Video
        {
            YouTubeVideoId = "faillive" + Guid.NewGuid().ToString("N")[..6],
            ChannelId = ch.Id, Title = "Failing live",
            VideoType = VideoType.Live, LiveStatus = "is_live",
            ActualLiveStartAtUtc = DateTimeOffset.UtcNow - TimeSpan.FromHours(1),
            ActualLiveEndAtUtc = null, DownloadState = "Downloading", ProcessingState = "RecordingLive",
        };
        db.Videos.Add(video);
        await db.SaveChangesAsync();
        var capture = new Job
        {
            Type = JobType.RecordLiveStream, Status = JobStatus.Queued, MaxAttempts = 3,
            AttemptCount = 1, DedupeKey = "record-live:" + video.YouTubeVideoId,
            ChannelId = ch.Id, VideoId = video.Id,
        };
        db.Jobs.Add(capture);
        await db.SaveChangesAsync();

        var dispatcher = scope.ServiceProvider.GetRequiredService<JobDispatcher>();
        await dispatcher.ExecuteAsync(new ClaimedJob(capture.Id, JobType.RecordLiveStream, ch.Id, video.Id, null, 1, capture.DedupeKey), CancellationToken.None);

        using var verify = _factory.Services.CreateScope();
        var db2 = verify.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var j = await db2.Jobs.AsNoTracking().FirstAsync(x => x.Id == capture.Id);
        Assert.Equal(JobStatus.RetryWaiting, j.Status);
        var v = await db2.Videos.AsNoTracking().FirstAsync(x => x.Id == video.Id);
        Assert.Null(v.ActualLiveEndAtUtc);
        Assert.Equal("is_live", v.LiveStatus);
    }

    [Fact]
    public void DatabaseProvider_Defaults_To_SqlServer_No_Sqlite_Fallback()
        => Assert.Equal("SqlServer", new UWatchTubeOptions().DatabaseProvider);
}
