using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure;

public sealed class StartupRecoveryService : IHostedService
{
    private readonly IServiceProvider _sp;
    private readonly ILogger<StartupRecoveryService> _logger;

    public StartupRecoveryService(IServiceProvider sp, ILogger<StartupRecoveryService> logger)
    {
        _sp = sp; _logger = logger;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _sp.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
            var yt = scope.ServiceProvider.GetRequiredService<IYtDlpService>();
            var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(5);
            var running = await db.Jobs.Where(j => j.Status == JobStatus.Running).ToListAsync(ct);
            foreach (var job in running)
            {
                try
                {
                    // Jobs from old process: mark interrupted, recover.
                    job.Status = JobStatus.Interrupted;
                    await db.SaveChangesAsync(ct);
                    await queue.AppendLogAsync(job.Id, "Warning", "Marked interrupted after restart", null, ct);
                    if (job.Type == JobType.RecordLiveStream && job.VideoId is not null)
                    {
                        var video = await db.Videos.FirstOrDefaultAsync(v => v.Id == job.VideoId, ct);
                        if (video is not null)
                        {
                            var probe = await yt.ProbeLiveAsync($"https://www.youtube.com/watch?v={video.YouTubeVideoId}", ct);
                            if (probe.Found)
                            {
                                var rej = new Job
                                {
                                    Type = JobType.RecordLiveStream, Status = JobStatus.Queued, Priority = 100,
                                    DedupeKey = JobDedupeKeys.RecordLive(video.YouTubeVideoId),
                                    ChannelId = job.ChannelId, VideoId = job.VideoId,
                                    QueuedAtUtc = DateTimeOffset.UtcNow, NextAttemptAtUtc = DateTimeOffset.UtcNow, MaxAttempts = 3
                                };
                                if (!await queue.HasActiveJobAsync(rej.DedupeKey!, ct))
                                {
                                    db.Jobs.Add(rej);
                                    await db.SaveChangesAsync(ct);
                                    _logger.LogInformation("Resumed live recording for {Video}", video.YouTubeVideoId);
                                }
                            }
                            else
                            {
                                // Final recovery attempt.
                                await queue.EnqueueAsync(JobType.DownloadVideo, 10, JobDedupeKeys.DownloadVideo(video.Id), job.ChannelId, video.Id, null, 3, ct);
                                _logger.LogInformation("Live ended during downtime; queued final download for {Video}", video.YouTubeVideoId);
                            }
                        }
                    }
                    else if (job.Type == JobType.DownloadVideo && job.VideoId is not null)
                    {
                        // Re-enqueue with a real dedupe key and FIFO priority:
                        // cloning with the old priority and no key multiplies
                        // duplicates on every restart.
                        var dlDedupe = JobDedupeKeys.DownloadVideo(job.VideoId.Value);
                        if (await queue.HasActiveJobAsync(dlDedupe, ct)) continue;
                        await queue.EnqueueAsync(job.Type, 10, dlDedupe, job.ChannelId, job.VideoId, job.PayloadJson, job.MaxAttempts, ct);
                    }
                    else
                    {
                        job.Status = JobStatus.Queued;
                        job.NextAttemptAtUtc = DateTimeOffset.UtcNow;
                        job.WorkerInstance = null;
                        await db.SaveChangesAsync(ct);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Recovery failed for job {Job}", job.Id);
                }
            }
            db.SystemEvents.Add(new SystemEvent { Type = "WorkerRecovered", Level = SystemEventLevel.Info, Message = $"Recovered {running.Count} interrupted jobs", CreatedAtUtc = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(ct);
            _logger.LogInformation("Startup recovery completed ({Count} jobs)", running.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Startup recovery failed");
        }
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}

public sealed class ScanSchedulerService : BackgroundService
{
    private readonly IServiceProvider _sp;
    private readonly ILogger<ScanSchedulerService> _logger;
    public DateTimeOffset? LastTickAtUtc { get; private set; }
    public DateTimeOffset? NextTickAtUtc { get; private set; }

    public ScanSchedulerService(IServiceProvider sp, ILogger<ScanSchedulerService> logger)
    {
        _sp = sp; _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Initial catch-up delay.
        await Task.Delay(TimeSpan.FromSeconds(10), ct).ContinueWith(_ => { });
        if (ct.IsCancellationRequested) return;
        bool firstRun = true;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = _sp.CreateScope();
                var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
                var opts = await settings.GetAsync(ct);
                var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
                var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
                LastTickAtUtc = DateTimeOffset.UtcNow;
                NextTickAtUtc = LastTickAtUtc + opts.ScanInterval;

                if (firstRun)
                {
                    firstRun = false;
                    var lasts = await db.Channels.AsNoTracking().Select(c => c.LastScanAtUtc).ToListAsync(ct);
                    if (lasts.Count == 0 || ScanSchedule.NeedsCatchUpScan(lasts.Cast<DateTimeOffset?>(), opts.ScanInterval, DateTimeOffset.UtcNow))
                    {
                        _logger.LogInformation("Scheduler catch-up: enqueueing ScanAllChannels");
                        await queue.EnqueueAsync(JobType.ScanAllChannels, 10, JobDedupeKeys.ScanAll(), null, null, null, 3, ct);
                        db.SystemEvents.Add(new SystemEvent { Type = "SchedulerStarted", Level = SystemEventLevel.Info, Message = "Catch-up scan enqueued", CreatedAtUtc = DateTimeOffset.UtcNow });
                        await db.SaveChangesAsync(ct);
                    }
                }
                else
                {
                    // Portable due-date check (Sqlite cannot compare DateTimeOffset server-side).
                    var allChannels = await db.Channels.AsNoTracking().Where(c => c.IsEnabled && c.MonitorUploads).ToListAsync(ct);
                    var cutoff = DateTimeOffset.UtcNow - opts.ScanInterval;
                    var due = allChannels.Where(c => c.LastScanAtUtc == null || c.LastScanAtUtc <= cutoff).Select(c => c.Id).ToList();
                    foreach (var id in due)
                        await queue.EnqueueAsync(JobType.ScanChannel, 0, JobDedupeKeys.ScanChannel(id), id, null, null, 3, ct);
                    if (due.Count > 0)
                        _logger.LogInformation("Scheduler enqueued {Count} channel scans", due.Count);
                }
                // Re-read interval each loop so UI changes take effect without reinstall.
                using var scope2 = _sp.CreateScope();
                var opts2 = await scope2.ServiceProvider.GetRequiredService<ISettingsService>().GetAsync(ct);
                await Task.Delay(TimeSpan.FromMinutes(1), ct);
                NextTickAtUtc = DateTimeOffset.UtcNow + opts2.ScanInterval;
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Scheduler tick failed");
                await Task.Delay(TimeSpan.FromMinutes(1), ct).ContinueWith(_ => { });
            }
        }
    }
}

public sealed class LiveMonitorSchedulerService : BackgroundService
{
    private readonly IServiceProvider _sp;
    private readonly ILogger<LiveMonitorSchedulerService> _logger;

    public LiveMonitorSchedulerService(IServiceProvider sp, ILogger<LiveMonitorSchedulerService> logger)
    {
        _sp = sp; _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(20), ct).ContinueWith(_ => { });
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = _sp.CreateScope();
                var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
                var opts = await settings.GetAsync(ct);
                var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
                var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
                var channels = await db.Channels.AsNoTracking().Where(c => c.IsEnabled && c.MonitorLive).Select(c => c.Id).ToListAsync(ct);
                foreach (var id in channels)
                    await queue.EnqueueAsync(JobType.MonitorLiveChannel, 90, JobDedupeKeys.MonitorLive(id) + ":" + DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60, id, null, null, 2, ct);
                await Task.Delay(opts.LiveMonitorInterval, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Live monitor tick failed");
                await Task.Delay(TimeSpan.FromMinutes(1), ct).ContinueWith(_ => { });
            }
        }
    }
}

public sealed class JobWorkerService : BackgroundService
{
    private readonly IServiceProvider _sp;
    private readonly ILogger<JobWorkerService> _logger;
    private readonly string _instance = $"{Environment.MachineName}:{Guid.NewGuid():N}";

    public JobWorkerService(IServiceProvider sp, ILogger<JobWorkerService> logger)
    {
        _sp = sp; _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Capacity model: normal downloads and live recordings have separate
        // pools so a livestream never waits behind ordinary downloads.
        // DownloadConcurrency caps DownloadVideo jobs, LiveRecordingConcurrency
        // caps RecordLiveStream jobs, JobWorkerConcurrency drives all other jobs.
        int downloads = 2, live = 3, general = 4;
        try
        {
            using var scope = _sp.CreateScope();
            var opts = await scope.ServiceProvider.GetRequiredService<ISettingsService>().GetAsync(ct);
            downloads = opts.DownloadConcurrency;
            live = opts.LiveRecordingConcurrency;
            general = opts.JobWorkerConcurrency;
        }
        catch { }
        downloads = Math.Clamp(downloads, 1, 16);
        live = Math.Clamp(live, 1, 16);
        general = Math.Clamp(general, 1, 16);
        var tasks = new List<Task>();
        for (int i = 0; i < downloads; i++)
            tasks.Add(LoopAsync($"dl:{i}", new[] { JobType.DownloadVideo }, null, ct));
        for (int i = 0; i < live; i++)
            tasks.Add(LoopAsync($"live:{i}", new[] { JobType.RecordLiveStream }, null, ct));
        for (int i = 0; i < general; i++)
            tasks.Add(LoopAsync($"gen:{i}", null, new[] { JobType.DownloadVideo, JobType.RecordLiveStream }, ct));
        _logger.LogInformation("Worker pools started: {Downloads} download, {Live} live, {General} general", downloads, live, general);
        await Task.WhenAll(tasks);
    }

    private async Task LoopAsync(string name, IReadOnlyCollection<JobType>? onlyTypes, IReadOnlyCollection<JobType>? excludeTypes, CancellationToken ct)
    {
        var worker = $"{_instance}:{name}";
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = _sp.CreateScope();
                var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
                var dispatcher = scope.ServiceProvider.GetRequiredService<JobDispatcher>();
                var claimed = await queue.ClaimNextAsync(worker, onlyTypes, excludeTypes, ct);
                if (claimed is null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                    continue;
                }
                // Check cancellation before execute.
                if (await queue.IsCancellationRequestedAsync(claimed.JobId, ct))
                {
                    await queue.CompleteAsync(claimed.JobId, false, "Canceled", false, null, ct);
                    continue;
                }
                await dispatcher.ExecuteAsync(claimed, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Worker loop {Worker} error", worker);
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ContinueWith(_ => { });
            }
        }
    }
}

public sealed class CleanupSchedulerService : BackgroundService
{
    private readonly IServiceProvider _sp;
    private readonly ILogger<CleanupSchedulerService> _logger;
    public CleanupSchedulerService(IServiceProvider sp, ILogger<CleanupSchedulerService> logger) { _sp = sp; _logger = logger; }
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        string? retentionDay = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = _sp.CreateScope();
                var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
                var now = DateTimeOffset.UtcNow;
                await queue.EnqueueAsync(JobType.Cleanup, -10, "cleanup:" + now.ToString("yyyyMMddHH"), null, null, null, 2, ct);
                var today = now.ToString("yyyyMMdd");
                if (retentionDay != today)
                {
                    await queue.EnqueueAsync(JobType.CleanupMedia, -20, JobDedupeKeys.MediaRetention(now), null, null, null, 2, ct);
                    retentionDay = today;
                }
            }
            catch (Exception ex) { _logger.LogError(ex, "Cleanup enqueue failed"); }
            try { await Task.Delay(TimeSpan.FromHours(6), ct); }
            catch (OperationCanceledException) { break; }
        }
    }
}

/// <summary>
/// Time-driven lifecycle reconciliation. Upload scans only see the most recent
/// playlist window; this pass revisits videos whose metadata is due for a
/// refresh (scheduled broadcasts, processing replays, unresolved durations) so
/// they stay recoverable even after they fall out of that window.
/// </summary>
public sealed class LifecycleReconcilerService : BackgroundService
{
    private readonly IServiceProvider _sp;
    private readonly ILogger<LifecycleReconcilerService> _logger;

    public LifecycleReconcilerService(IServiceProvider sp, ILogger<LifecycleReconcilerService> logger)
    {
        _sp = sp;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Let startup recovery and the first scan settle before reconciling.
        try { await Task.Delay(TimeSpan.FromMinutes(2), ct); }
        catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = _sp.CreateScope();
                var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
                var opts = await settings.GetAsync(ct);
                var reconciler = scope.ServiceProvider.GetRequiredService<VideoLifecycleReconciler>();
                var report = await reconciler.ReconcileDueAsync(40, opts.MinimumVideoDurationSeconds, ct);
                if (report.Examined > 0)
                {
                    _logger.LogInformation(
                        "LIFECYCLE_RECONCILE_COMPLETED examined={Examined} metadata_refreshed={Refreshed} lifecycle_transitions={Transitions} downloads_queued={Queued} duplicate_jobs_suppressed={Suppressed} confirmed_short={Short} deferred_upcoming={Upcoming} deferred_replay={Replay} deferred_unavailable={Unavailable} refresh_failures={Failures}",
                        report.Examined, report.MetadataRefreshed, report.LifecycleTransitions, report.DownloadsQueued,
                        report.DuplicatesSuppressed, report.ConfirmedShort, report.DeferredUpcoming, report.DeferredReplay,
                        report.DeferredUnavailable, report.RefreshFailures);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lifecycle reconciliation tick failed");
            }

            try { await Task.Delay(TimeSpan.FromMinutes(5), ct); }
            catch (OperationCanceledException) { break; }
        }
    }
}
