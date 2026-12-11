using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.UnitTests;

/// <summary>
/// Regression coverage for the scheduled-broadcast lifecycle bug: a livestream
/// or premiere discovered before it airs reports zero duration, used to be
/// classified as a "short video", persisted, and then never revisited because
/// dedupe excluded it from later discovery. These tests pin down discovery vs
/// reconciliation, the minimum-duration policy, replay states, idempotency and
/// the MonitorLive=false contract.
/// </summary>
public sealed class LifecycleReconciliationTests
{
    private sealed record Harness(
        UWatchTubeDbContext Db,
        FakeYouTubeClient Yt,
        FakeYtDlp YtDlp,
        EfJobQueue Queue,
        ChannelScanner Scanner,
        VideoLifecycleReconciler Reconciler,
        Channel Channel);

    private static Harness Create(int minSeconds = 720, int backfill = 0, bool monitorUploads = true, bool monitorLive = false, bool enabled = true)
    {
        var opts = new DbContextOptionsBuilder<UWatchTubeDbContext>()
            .UseSqlite("DataSource=:memory:").Options;
        var db = new UWatchTubeDbContext(opts);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();

        var yt = new FakeYouTubeClient();
        var ytdlp = new FakeYtDlp();
        var scopes = new ServiceCollection().AddScoped(_ => db).BuildServiceProvider();
        var queue = new EfJobQueue(db, NullLogger<EfJobQueue>.Instance, scopes.GetRequiredService<IServiceScopeFactory>());
        var settings = new SettingsService(db,
            Options.Create(new UWatchTubeOptions { InitialBackfillCount = backfill, MinimumVideoDurationSeconds = minSeconds }),
            NullLogger<SettingsService>.Instance);
        var reconciler = new VideoLifecycleReconciler(db, yt, ytdlp, queue, NullLogger<VideoLifecycleReconciler>.Instance);
        var scanner = new ChannelScanner(db, yt, queue, settings, reconciler, NullLogger<ChannelScanner>.Instance);

        var channel = new Channel
        {
            YouTubeChannelId = "UC" + Guid.NewGuid().ToString("N")[..22],
            Name = "Lifecycle",
            StorageKey = "UC" + Guid.NewGuid().ToString("N")[..22],
            UploadsPlaylistId = "UU" + Guid.NewGuid().ToString("N")[..22],
            IsEnabled = enabled,
            IsSubscribed = true,
            MonitorUploads = monitorUploads,
            MonitorLive = monitorLive,
        };
        db.Channels.Add(channel);
        db.SaveChanges();
        return new Harness(db, yt, ytdlp, queue, scanner, reconciler, channel);
    }

    private static YouTubeVideoDetails Upcoming(string id, string title = "Scheduled") =>
        new(id, title, "desc", DateTimeOffset.UtcNow.AddHours(-1), 0, 0, 0, 0, "upcoming", null,
            ScheduledStartAtUtc: DateTimeOffset.UtcNow.AddHours(2));

    private static YouTubeVideoDetails Completed(string id, long durationSeconds, string title = "Replay") =>
        new(id, title, "desc", DateTimeOffset.UtcNow.AddDays(-1), durationSeconds, 0, 0, 0, "was_live", null,
            ScheduledStartAtUtc: DateTimeOffset.UtcNow.AddDays(-2),
            ActualStartAtUtc: DateTimeOffset.UtcNow.AddDays(-2),
            ActualEndAtUtc: DateTimeOffset.UtcNow.AddDays(-1),
            Availability: "public");

    private static async Task<Video> SeedPendingAsync(Harness h, string ytId, long? duration, string? liveStatus, string? availability = null)
    {
        var video = new Video
        {
            YouTubeVideoId = ytId,
            ChannelId = h.Channel.Id,
            Title = ytId,
            DurationSeconds = duration,
            LiveStatus = liveStatus,
            Availability = availability,
            DownloadState = "Pending",
            ProcessingState = "Discovered",
            VideoType = VideoType.Premiere,
        };
        h.Db.Videos.Add(video);
        await h.Db.SaveChangesAsync();
        return video;
    }

    private static Task<int> DownloadJobs(Harness h) =>
        h.Db.Jobs.CountAsync(j => j.Type == JobType.DownloadVideo);

    // ---- new discovery -----------------------------------------------------

    [Fact]
    public async Task Upcoming_Livestream_With_Zero_Duration_Is_Deferred_Not_Short()
    {
        var h = Create(backfill: 0);
        // Not the first scan ever (a known video exists) so new uploads are candidates.
        await SeedPendingAsync(h, "old", 3600, "none");
        h.Yt.Playlists[h.Channel.UploadsPlaylistId!] = [new("up1", DateTimeOffset.UtcNow, "Upcoming")];
        h.Yt.Details["up1"] = Upcoming("up1");

        await h.Scanner.ScanChannelAsync(h.Channel.Id);

        var v = await h.Db.Videos.SingleAsync(x => x.YouTubeVideoId == "up1");
        Assert.Equal(0, await DownloadJobs(h));
        Assert.Equal("upcoming", v.LiveStatus);
        Assert.Equal("Discovered", v.ProcessingState);
        Assert.NotNull(v.NextMetadataRefreshAtUtc);      // revisited later
        Assert.Null(v.DownloadedAtUtc);
    }

    [Fact]
    public async Task Upcoming_Premiere_With_Zero_Duration_Is_Deferred()
    {
        var h = Create();
        await SeedPendingAsync(h, "old", 3600, "none");
        h.Yt.Playlists[h.Channel.UploadsPlaylistId!] = [new("prem1", DateTimeOffset.UtcNow, "Premiere")];
        h.Yt.Details["prem1"] = Upcoming("prem1", "Premiere");

        await h.Scanner.ScanChannelAsync(h.Channel.Id);

        Assert.Equal(0, await DownloadJobs(h));
        var v = await h.Db.Videos.SingleAsync(x => x.YouTubeVideoId == "prem1");
        Assert.Equal(VideoType.Premiere, v.VideoType);
        Assert.NotNull(v.NextMetadataRefreshAtUtc);
    }

    // ---- the production bug ------------------------------------------------

    [Fact]
    public async Task Upcoming_Becomes_Completed_And_Is_Reconciled_Exactly_Once()
    {
        var h = Create(monitorUploads: true, monitorLive: false);
        await SeedPendingAsync(h, "old", 3600, "none");
        h.Yt.Playlists[h.Channel.UploadsPlaylistId!] = [new("vvwgVpLmBYs", DateTimeOffset.UtcNow.AddDays(-1), "HIJABI")];
        h.Yt.Details["vvwgVpLmBYs"] = Upcoming("vvwgVpLmBYs", "HIJABI");

        await h.Scanner.ScanChannelAsync(h.Channel.Id);
        var v = await h.Db.Videos.SingleAsync(x => x.YouTubeVideoId == "vvwgVpLmBYs");
        Assert.Null(v.DurationSeconds);   // zero on an unstarted broadcast = unknown, not short
        Assert.Equal("upcoming", v.LiveStatus);
        Assert.Equal(0, await DownloadJobs(h));

        // Broadcast finished; provider now reports the final replay metadata.
        h.Yt.Details["vvwgVpLmBYs"] = Completed("vvwgVpLmBYs", 12565, "HIJABI");
        await h.Scanner.ScanChannelAsync(h.Channel.Id);

        v = await h.Db.Videos.SingleAsync(x => x.YouTubeVideoId == "vvwgVpLmBYs");
        Assert.Equal(1, await h.Db.Videos.CountAsync(x => x.YouTubeVideoId == "vvwgVpLmBYs"));
        Assert.Equal(12565, v.DurationSeconds);
        Assert.NotEqual("upcoming", v.LiveStatus);
        Assert.Equal(1, await DownloadJobs(h));
        Assert.Equal("QueuedForDownload", v.ProcessingState);

        // Idempotent: more scans never duplicate the job.
        await h.Scanner.ScanChannelAsync(h.Channel.Id);
        await h.Scanner.ScanChannelAsync(h.Channel.Id);
        Assert.Equal(1, await DownloadJobs(h));
    }

    // ---- duration policy ---------------------------------------------------

    [Fact]
    public async Task Completed_Replay_Below_Minimum_Is_Excluded()
    {
        var h = Create();
        await SeedPendingAsync(h, "old", 3600, "none");
        h.Yt.Playlists[h.Channel.UploadsPlaylistId!] = [new("short1", DateTimeOffset.UtcNow, "Short replay")];
        h.Yt.Details["short1"] = Completed("short1", 110);

        await h.Scanner.ScanChannelAsync(h.Channel.Id);

        Assert.Equal(0, await DownloadJobs(h));
        var v = await h.Db.Videos.SingleAsync(x => x.YouTubeVideoId == "short1");
        Assert.Equal(110, v.DurationSeconds);
        Assert.Null(v.NextMetadataRefreshAtUtc);   // confirmed short: no more polling
    }

    [Fact]
    public async Task Completed_Replay_Above_Minimum_Is_Queued()
    {
        var h = Create();
        await SeedPendingAsync(h, "old", 3600, "none");
        h.Yt.Playlists[h.Channel.UploadsPlaylistId!] = [new("long1", DateTimeOffset.UtcNow, "Long replay")];
        h.Yt.Details["long1"] = Completed("long1", 3600);

        await h.Scanner.ScanChannelAsync(h.Channel.Id);

        Assert.Equal(1, await DownloadJobs(h));
    }

    [Fact]
    public async Task Zero_Minimum_Duration_Allows_Short_Videos()
    {
        var h = Create(minSeconds: 0);
        await SeedPendingAsync(h, "old", 3600, "none");
        h.Yt.Playlists[h.Channel.UploadsPlaylistId!] = [new("tiny", DateTimeOffset.UtcNow, "Tiny")];
        h.Yt.Details["tiny"] = new YouTubeVideoDetails("tiny", "Tiny", null, DateTimeOffset.UtcNow, 30, 0, 0, 0, "none", null);

        await h.Scanner.ScanChannelAsync(h.Channel.Id);

        Assert.Equal(1, await DownloadJobs(h));
    }

    // ---- replay readiness --------------------------------------------------

    [Fact]
    public async Task Missing_Duration_Is_Resolved_By_YtDlp_For_Finished_Broadcast()
    {
        var h = Create();
        await SeedPendingAsync(h, "old", 3600, "none");
        h.Yt.Playlists[h.Channel.UploadsPlaylistId!] = [new("replay1", DateTimeOffset.UtcNow, "Replay")];
        // Provider says was_live but has no duration yet; yt-dlp knows the length.
        h.Yt.Details["replay1"] = new YouTubeVideoDetails("replay1", "Replay", null, DateTimeOffset.UtcNow,
            0, 0, 0, 0, "was_live", null,
            ScheduledStartAtUtc: DateTimeOffset.UtcNow.AddDays(-2),
            ActualStartAtUtc: DateTimeOffset.UtcNow.AddDays(-2),
            ActualEndAtUtc: DateTimeOffset.UtcNow.AddDays(-1));
        h.YtDlp.ProbeFunc = (_, _) => Task.FromResult(new VideoProbeResult(true, "replay1", "Replay", "was_live", false,
            null, null, null, 12565, "public"));

        await h.Scanner.ScanChannelAsync(h.Channel.Id);

        var v = await h.Db.Videos.SingleAsync(x => x.YouTubeVideoId == "replay1");
        Assert.Equal(12565, v.DurationSeconds);
        Assert.Equal(1, await DownloadJobs(h));
    }

    [Fact]
    public async Task Replay_Not_Ready_Is_Deferred_Then_Queued_When_Available()
    {
        var h = Create();
        await SeedPendingAsync(h, "old", 3600, "none");
        h.Yt.Playlists[h.Channel.UploadsPlaylistId!] = [new("replay2", DateTimeOffset.UtcNow, "Replay")];
        h.Yt.Details["replay2"] = new YouTubeVideoDetails("replay2", "Replay", null, DateTimeOffset.UtcNow,
            0, 0, 0, 0, "was_live", null,
            ScheduledStartAtUtc: DateTimeOffset.UtcNow.AddDays(-2),
            ActualStartAtUtc: DateTimeOffset.UtcNow.AddDays(-2),
            ActualEndAtUtc: DateTimeOffset.UtcNow.AddMinutes(-30));
        h.YtDlp.ProbeFunc = (_, _) => Task.FromResult(new VideoProbeResult(false, null, null, null, false, null, null, null));

        await h.Scanner.ScanChannelAsync(h.Channel.Id);
        Assert.Equal(0, await DownloadJobs(h));
        var v = await h.Db.Videos.SingleAsync(x => x.YouTubeVideoId == "replay2");
        Assert.NotNull(v.NextMetadataRefreshAtUtc);

        // Later the replay is processed and the duration becomes available.
        h.Yt.Details["replay2"] = Completed("replay2", 4000);
        await h.Scanner.ScanChannelAsync(h.Channel.Id);
        Assert.Equal(1, await DownloadJobs(h));
    }

    [Fact]
    public async Task Permanently_Unavailable_Video_Stops_Being_Retried()
    {
        var h = Create();
        var video = await SeedPendingAsync(h, "gone1", 0, "none", availability: "private");
        video.NextMetadataRefreshAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        await h.Db.SaveChangesAsync();
        h.Yt.Details["gone1"] = new YouTubeVideoDetails("gone1", "Gone", null, DateTimeOffset.UtcNow,
            0, 0, 0, 0, "none", null, Availability: "private");

        for (var i = 0; i < VideoLifecyclePolicy.MaxRefreshAttempts + 2; i++)
            await h.Reconciler.ReconcileChannelAsync(h.Channel, 720);

        Assert.Equal(0, await DownloadJobs(h));
        Assert.Null(video.NextMetadataRefreshAtUtc);          // bounded: gave up
        Assert.Equal("Unavailable", video.ProcessingState);   // and stops being polled
    }

    // ---- reconciliation scope ----------------------------------------------

    [Fact]
    public async Task Pending_Video_Outside_Recent_Uploads_Is_Still_Reconciled()
    {
        var h = Create();
        // The affected video is old enough to be outside the playlist window.
        var old = await SeedPendingAsync(h, "outsider", 0, "upcoming");
        old.ScheduledStartAtUtc = DateTimeOffset.UtcNow.AddHours(-6);
        old.NextMetadataRefreshAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        await h.Db.SaveChangesAsync();

        // Playlist only contains unrelated new uploads.
        h.Yt.Playlists[h.Channel.UploadsPlaylistId!] = [new("fresh1", DateTimeOffset.UtcNow, "Fresh")];
        h.Yt.Details["fresh1"] = new YouTubeVideoDetails("fresh1", "Fresh", null, DateTimeOffset.UtcNow, 3600, 0, 0, 0, "none", null);
        h.Yt.Details["outsider"] = Completed("outsider", 9000);

        var report = await h.Reconciler.ReconcileChannelAsync(h.Channel, 720);

        Assert.Equal(9000, old.DurationSeconds);
        Assert.True(report.DownloadsQueued >= 1);
        Assert.Equal(1, await h.Db.Jobs.CountAsync(j => j.Type == JobType.DownloadVideo && j.VideoId == old.Id));
    }

    [Fact]
    public async Task Periodic_Reconcile_Handles_Due_Videos_Without_A_Scan()
    {
        var h = Create();
        var video = await SeedPendingAsync(h, "due1", 0, "was_live");
        video.ActualLiveStartAtUtc = DateTimeOffset.UtcNow.AddHours(-2);
        video.ActualLiveEndAtUtc = DateTimeOffset.UtcNow.AddHours(-1);
        video.NextMetadataRefreshAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5);
        await h.Db.SaveChangesAsync();
        h.Yt.Details["due1"] = Completed("due1", 3600);

        var report = await h.Reconciler.ReconcileDueAsync(10, 720);

        Assert.Equal(1, report.Examined);
        Assert.Equal(1, report.DownloadsQueued);
        Assert.Equal(3600, video.DurationSeconds);
    }

    // ---- configuration contracts ------------------------------------------

    [Fact]
    public async Task MonitorUploads_True_And_MonitorLive_False_Downloads_Completed_Replay()
    {
        var h = Create(monitorUploads: true, monitorLive: false);
        await SeedPendingAsync(h, "old", 3600, "none");
        h.Yt.Playlists[h.Channel.UploadsPlaylistId!] = [new("rep", DateTimeOffset.UtcNow, "Replay")];
        h.Yt.Details["rep"] = Completed("rep", 3000);

        await h.Scanner.ScanChannelAsync(h.Channel.Id);

        Assert.Equal(1, await DownloadJobs(h));
        Assert.Equal(0, await h.Db.Jobs.CountAsync(j => j.Type == JobType.RecordLiveStream));
    }

    [Fact]
    public async Task MonitorUploads_False_Does_Not_Download()
    {
        var h = Create(monitorUploads: false);
        h.Yt.Playlists[h.Channel.UploadsPlaylistId!] = [new("rep", DateTimeOffset.UtcNow, "Replay")];
        h.Yt.Details["rep"] = Completed("rep", 3000);

        await h.Scanner.ScanChannelAsync(h.Channel.Id);

        Assert.Equal(0, await DownloadJobs(h));
    }

    [Fact]
    public async Task Disabled_Channel_Does_Not_Enqueue()
    {
        var h = Create(enabled: false);
        h.Yt.Playlists[h.Channel.UploadsPlaylistId!] = [new("rep", DateTimeOffset.UtcNow, "Replay")];
        h.Yt.Details["rep"] = Completed("rep", 3000);

        await h.Scanner.ScanChannelAsync(h.Channel.Id);

        Assert.Equal(0, await DownloadJobs(h));
    }

    // ---- idempotency / safety ---------------------------------------------

    [Fact]
    public async Task Already_Downloaded_Video_Is_Never_Queued_Again()
    {
        var h = Create();
        var done = new Video
        {
            YouTubeVideoId = "done1",
            ChannelId = h.Channel.Id,
            Title = "Done",
            DurationSeconds = 3600,
            IsDownloaded = true,
            DownloadedAtUtc = DateTimeOffset.UtcNow,
            DownloadState = "Downloaded",
            RelativeVideoPath = "x/y/video.mp4",
        };
        h.Db.Videos.Add(done);
        await h.Db.SaveChangesAsync();
        h.Yt.Playlists[h.Channel.UploadsPlaylistId!] = [new("done1", DateTimeOffset.UtcNow, "Done")];
        h.Yt.Details["done1"] = new YouTubeVideoDetails("done1", "Done", null, DateTimeOffset.UtcNow, 3600, 0, 0, 0, "none", null);

        await h.Scanner.ScanChannelAsync(h.Channel.Id);

        Assert.Equal(0, await DownloadJobs(h));
    }

    [Fact]
    public async Task User_Cancelled_Download_Is_Not_Recreated_By_Reconciliation()
    {
        var h = Create();
        var video = await SeedPendingAsync(h, "cancel1", 3600, "none");
        video.NextMetadataRefreshAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        h.Db.Jobs.Add(new Job
        {
            Type = JobType.DownloadVideo,
            Status = JobStatus.Canceled,
            VideoId = video.Id,
            ChannelId = h.Channel.Id,
            DedupeKey = JobDedupeKeys.DownloadVideo(video.Id),
            MaxAttempts = 5,
        });
        await h.Db.SaveChangesAsync();
        h.Yt.Details["cancel1"] = new YouTubeVideoDetails("cancel1", "C", null, DateTimeOffset.UtcNow, 3600, 0, 0, 0, "none", null);

        await h.Scanner.ScanChannelAsync(h.Channel.Id);

        Assert.Equal(0, await h.Db.Jobs.CountAsync(j => j.VideoId == video.Id && j.Type == JobType.DownloadVideo && j.Status != JobStatus.Canceled));
        Assert.Null(video.NextMetadataRefreshAtUtc);
    }

    [Fact]
    public async Task Upcoming_Premiere_Becomes_Completed_And_Queues()
    {
        var h = Create();
        await SeedPendingAsync(h, "old", 3600, "none");
        h.Yt.Playlists[h.Channel.UploadsPlaylistId!] = [new("prem2", DateTimeOffset.UtcNow, "Premiere")];
        h.Yt.Details["prem2"] = Upcoming("prem2", "Premiere");

        await h.Scanner.ScanChannelAsync(h.Channel.Id);
        Assert.Equal(0, await DownloadJobs(h));

        h.Yt.Details["prem2"] = Completed("prem2", 5400);
        await h.Scanner.ScanChannelAsync(h.Channel.Id);

        Assert.Equal(1, await DownloadJobs(h));
        var v = await h.Db.Videos.SingleAsync(x => x.YouTubeVideoId == "prem2");
        Assert.Equal(5400, v.DurationSeconds);
    }

    [Fact]
    public async Task Metadata_Provider_Failure_Does_Not_Wipe_Valid_Metadata()
    {
        var h = Create();
        var video = await SeedPendingAsync(h, "keep1", 3600, "none");
        video.NextMetadataRefreshAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        await h.Db.SaveChangesAsync();
        h.Yt.ThrowOnDetails = true;

        var report = await h.Reconciler.ReconcileChannelAsync(h.Channel, 720);

        Assert.Equal(0, report.MetadataRefreshed);
        Assert.True(report.RefreshFailures >= 1);
        Assert.Equal(3600, video.DurationSeconds);       // untouched
        Assert.Equal("none", video.LiveStatus);
    }

    [Fact]
    public async Task Baseline_Scan_Records_Metadata_But_Does_Not_Mass_Download()
    {
        var h = Create(backfill: 0);
        h.Yt.Playlists[h.Channel.UploadsPlaylistId!] =
        [
            new("b1", DateTimeOffset.UtcNow, "B1"),
            new("b2", DateTimeOffset.UtcNow.AddHours(-1), "B2"),
            new("b3", DateTimeOffset.UtcNow.AddHours(-2), "B3"),
        ];
        foreach (var id in new[] { "b1", "b2", "b3" })
            h.Yt.Details[id] = new YouTubeVideoDetails(id, id, null, DateTimeOffset.UtcNow, 3600, 0, 0, 0, "none", null);

        await h.Scanner.ScanChannelAsync(h.Channel.Id);

        Assert.Equal(3, await h.Db.Videos.CountAsync());
        Assert.Equal(0, await DownloadJobs(h));
        Assert.All(await h.Db.Videos.ToListAsync(), v => Assert.Equal(VideoLifecycleReconciler.BaselineProcessingState, v.ProcessingState));

        // A later scan still does not auto-download the historical baseline.
        await h.Scanner.ScanChannelAsync(h.Channel.Id);
        Assert.Equal(0, await DownloadJobs(h));
    }
}
