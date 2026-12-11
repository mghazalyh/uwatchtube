using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure;

/// <summary>Counts for one scan/reconcile pass (used for structured logging).</summary>
public sealed record LifecycleReconcileReport(
    int Examined = 0,
    int MetadataRefreshed = 0,
    int LifecycleTransitions = 0,
    int DownloadsQueued = 0,
    int DuplicatesSuppressed = 0,
    int ConfirmedShort = 0,
    int DeferredUpcoming = 0,
    int DeferredReplay = 0,
    int DeferredUnavailable = 0,
    int RefreshFailures = 0)
{
    public LifecycleReconcileReport Add(LifecycleReconcileReport o) => new(
        Examined + o.Examined,
        MetadataRefreshed + o.MetadataRefreshed,
        LifecycleTransitions + o.LifecycleTransitions,
        DownloadsQueued + o.DownloadsQueued,
        DuplicatesSuppressed + o.DuplicatesSuppressed,
        ConfirmedShort + o.ConfirmedShort,
        DeferredUpcoming + o.DeferredUpcoming,
        DeferredReplay + o.DeferredReplay,
        DeferredUnavailable + o.DeferredUnavailable,
        RefreshFailures + o.RefreshFailures);
}

/// <summary>
/// Separates discovery from lifecycle reconciliation. Discovery decides which
/// YouTube IDs are new; this service decides, for videos we already know about,
/// whether their metadata has moved on (upcoming → ended → replay) and whether
/// they are now download-eligible.
///
/// Bounded by design: at most <see cref="MaxCandidatesPerPass"/> videos per DB
/// pass, provider metadata in batches of 50, and per-video backoff persisted in
/// <see cref="Video.NextMetadataRefreshAtUtc"/> so videos stay recoverable even
/// after they fall outside the most recent uploads.
/// </summary>
public sealed class VideoLifecycleReconciler
{
    public const int MaxCandidatesPerPass = 50;
    /// <summary>Videos discovered during a zero-backfill baseline scan.</summary>
    public const string BaselineProcessingState = "Baseline";
    private const int MaxYtDlpFallbacksPerPass = 4;

    private readonly UWatchTubeDbContext _db;
    private readonly IYouTubeApiClient _yt;
    private readonly IYtDlpService _ytdlp;
    private readonly IJobQueue _jobs;
    private readonly ILogger<VideoLifecycleReconciler> _logger;

    public VideoLifecycleReconciler(
        UWatchTubeDbContext db,
        IYouTubeApiClient yt,
        IYtDlpService ytdlp,
        IJobQueue jobs,
        ILogger<VideoLifecycleReconciler> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _yt = yt ?? throw new ArgumentNullException(nameof(yt));
        _ytdlp = ytdlp ?? throw new ArgumentNullException(nameof(ytdlp));
        _jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Reconcile unresolved videos for one channel. <paramref name="suppressEnqueue"/>
    /// holds videos discovered during a baseline (zero-backfill) scan: their
    /// metadata is refreshed but no automatic download is queued for them.
    /// </summary>
    public async Task<LifecycleReconcileReport> ReconcileChannelAsync(
        Channel channel,
        int minimumSeconds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var now = DateTimeOffset.UtcNow;

        var candidates = await _db.Videos
            .Where(v => v.ChannelId == channel.Id && v.ProcessingState != "Unavailable")
            .Where(v => !v.IsDownloaded && (v.RelativeVideoPath == null || v.RelativeVideoPath == ""))
            .Where(v => v.DurationSeconds == null || v.DurationSeconds <= 0
                        || v.LiveStatus == "upcoming" || v.LiveStatus == "live" || v.LiveStatus == "is_live"
                        || v.LiveStatus == "upcoming_live" || v.LiveStatus == "was_live" || v.LiveStatus == "post_live"
                        || v.NextMetadataRefreshAtUtc != null)
            .OrderBy(v => v.MetadataRefreshedAtUtc == null)
            .ThenBy(v => v.MetadataRefreshedAtUtc)
            .Take(MaxCandidatesPerPass)
            .ToListAsync(ct);

        return await ReconcileAsync(candidates, minimumSeconds, now, ct);
    }

    /// <summary>
    /// Time-driven reconciliation: videos whose next refresh is due, across all
    /// channels, regardless of playlist position. Run periodically by
    /// <see cref="LifecycleReconcilerService"/>.
    /// </summary>
    public async Task<LifecycleReconcileReport> ReconcileDueAsync(int limit, int minimumSeconds, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var due = await _db.Videos
            .Where(v => v.ProcessingState != "Unavailable")
            .Where(v => !v.IsDownloaded && (v.RelativeVideoPath == null || v.RelativeVideoPath == ""))
            .Where(v => v.NextMetadataRefreshAtUtc != null && v.NextMetadataRefreshAtUtc <= now)
            .OrderBy(v => v.NextMetadataRefreshAtUtc)
            .Take(Math.Clamp(limit, 1, MaxCandidatesPerPass))
            .ToListAsync(ct);

        return due.Count == 0
            ? new LifecycleReconcileReport()
            : await ReconcileAsync(due, minimumSeconds, now, ct);
    }

    private async Task<LifecycleReconcileReport> ReconcileAsync(
        List<Video> candidates,
        int minimumSeconds,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var report = new LifecycleReconcileReport(Examined: candidates.Count);
        if (candidates.Count == 0) return report;

        // One provider call per 50 videos: quota-safe and batched.
        var details = await FetchDetailsAsync(candidates.Select(v => v.YouTubeVideoId).ToList(), ct);
        var ytDlpFallbacks = 0;

        foreach (var video in candidates)
        {
            var beforeLifecycle = Classify(video, now);
            var beforeDuration = video.DurationSeconds;
            var beforeStatus = video.LiveStatus;

            if (details.TryGetValue(video.YouTubeVideoId, out var det))
            {
                Apply(video, det, now);
                report = report with { MetadataRefreshed = report.MetadataRefreshed + 1 };
            }
            else
            {
                // The provider did not return this id (deleted/private/region
                // blocked) or the call failed for it. Never wipe valid metadata.
                report = report with { RefreshFailures = report.RefreshFailures + 1 };
                video.MetadataRefreshAttempts++;
            }

            var lifecycle = Classify(video, now);

            // Replay can be finished with no duration yet. Ask yt-dlp (bounded)
            // before deciding this is anything other than "not ready".
            if (lifecycle == VideoLifecycle.ReplayPending
                && video.DurationSeconds is null or <= 0
                && ytDlpFallbacks < MaxYtDlpFallbacksPerPass)
            {
                ytDlpFallbacks++;
                if (await TryYtDlpDurationAsync(video, now, ct))
                {
                    lifecycle = Classify(video, now);
                    report = report with { MetadataRefreshed = report.MetadataRefreshed + 1 };
                }
            }

            var outcome = VideoLifecyclePolicy.Evaluate(lifecycle, video.DurationSeconds, minimumSeconds, video.IsDownloaded);
            video.UpdatedAtUtc = now;

            if (beforeLifecycle != lifecycle)
                LogTransition(video, beforeStatus, beforeDuration, lifecycle);

            switch (outcome)
            {
                case DownloadEligibility.Eligible:
                    if (video.ProcessingState == BaselineProcessingState)
                    {
                        // Historical baseline videos: refreshed metadata only,
                        // never auto-downloaded (manual download still works).
                        video.NextMetadataRefreshAtUtc = now.AddHours(12);
                        break;
                    }
                    var (queued, suppressed) = await QueueDownloadAsync(video, ct);
                    report = report with { DownloadsQueued = report.DownloadsQueued + queued, DuplicatesSuppressed = report.DuplicatesSuppressed + suppressed };
                    break;

                case DownloadEligibility.ConfirmedShort:
                    video.ProcessingState = "Discovered";
                    video.NextMetadataRefreshAtUtc = null;
                    report = report with { ConfirmedShort = report.ConfirmedShort + 1 };
                    _logger.LogInformation(
                        "Scan confirmed short video {Video} ({Duration}s < {Min}s)",
                        video.YouTubeVideoId, video.DurationSeconds, minimumSeconds);
                    break;

                case DownloadEligibility.DeferredScheduled:
                case DownloadEligibility.DeferredLive:
                    ScheduleRefresh(video, outcome, now, minimumSeconds);
                    report = report with { DeferredUpcoming = report.DeferredUpcoming + 1 };
                    break;

                case DownloadEligibility.DeferredReplayPending:
                    ScheduleRefresh(video, outcome, now, minimumSeconds);
                    report = report with { DeferredReplay = report.DeferredReplay + 1 };
                    break;

                case DownloadEligibility.DeferredUnavailable:
                    ScheduleRefresh(video, outcome, now, minimumSeconds);
                    report = report with { DeferredUnavailable = report.DeferredUnavailable + 1 };
                    break;
            }
        }

        await _db.SaveChangesAsync(ct);
        return report;
    }

    private async Task<Dictionary<string, YouTubeVideoDetails>> FetchDetailsAsync(
        List<string> ids, CancellationToken ct)
    {
        try
        {
            var list = await _yt.GetVideoDetailsAsync(ids, ct);
            return list.ToDictionary(d => d.YouTubeVideoId, StringComparer.Ordinal);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // One provider hiccup must not abort reconciliation of everything.
            _logger.LogWarning(ex, "Lifecycle metadata refresh failed for {Count} videos", ids.Count);
            return new Dictionary<string, YouTubeVideoDetails>(StringComparer.Ordinal);
        }
    }

    private async Task<bool> TryYtDlpDurationAsync(Video video, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            var probe = await _ytdlp.ProbeAsync($"https://www.youtube.com/watch?v={video.YouTubeVideoId}", ct);
            if (!probe.Found)
                return false;

            var changed = false;
            if (probe.DurationSeconds is > 0)
            {
                video.DurationSeconds = probe.DurationSeconds;
                changed = true;
            }
            if (!string.IsNullOrWhiteSpace(probe.LiveStatus))
            {
                video.LiveStatus = probe.LiveStatus;
                changed = true;
            }
            video.MetadataRefreshedAtUtc = now;
            return changed;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "yt-dlp metadata fallback failed for {Video}", video.YouTubeVideoId);
            return false;
        }
    }

    private void Apply(Video video, YouTubeVideoDetails det, DateTimeOffset now)
    {
        if (!string.IsNullOrWhiteSpace(det.Title)) video.Title = det.Title;
        if (!string.IsNullOrWhiteSpace(det.Description)) video.Description = det.Description;
        if (det.PublishedAtUtc is not null) video.PublishedAtUtc = det.PublishedAtUtc;
        // Only accept a real duration: a zero from an unstarted/unfinished
        // broadcast must never overwrite a previously resolved one.
        if (det.DurationSeconds is > 0) video.DurationSeconds = det.DurationSeconds;
        if (!string.IsNullOrWhiteSpace(det.LiveStatus)) video.LiveStatus = det.LiveStatus;
        if (det.ScheduledStartAtUtc is not null) video.ScheduledStartAtUtc = det.ScheduledStartAtUtc;
        if (det.ActualStartAtUtc is not null) video.ActualLiveStartAtUtc = det.ActualStartAtUtc;
        if (det.ActualEndAtUtc is not null) video.ActualLiveEndAtUtc = det.ActualEndAtUtc;
        if (!string.IsNullOrWhiteSpace(det.Availability)) video.Availability = det.Availability;
        video.VideoType = ClassifyType(det.LiveStatus ?? video.LiveStatus);
        video.MetadataRefreshedAtUtc = now;
    }

    private async Task<(int Queued, int Suppressed)> QueueDownloadAsync(Video video, CancellationToken ct)
    {
        var queued = 0;
        var suppressed = 0;
        var dedupe = JobDedupeKeys.DownloadVideo(video.Id);
        try
        {
            // Respect an explicit user cancellation: reconciliation must never
            // silently recreate a download the user stopped. Manual download
            // still works (it enqueues directly, outside this pass).
            var cancelled = await _db.Jobs.AsNoTracking().AnyAsync(j =>
                j.VideoId == video.Id && j.Type == JobType.DownloadVideo && j.Status == JobStatus.Canceled, ct);
            if (cancelled)
            {
                _logger.LogInformation("Lifecycle skipping auto-download for {Video}: previously cancelled by user", video.YouTubeVideoId);
                video.NextMetadataRefreshAtUtc = null;
                return (queued, suppressed);
            }
            if (await _jobs.HasActiveJobAsync(dedupe, ct))
            {
                suppressed = 1;
                video.ProcessingState = "QueuedForDownload";
                video.NextMetadataRefreshAtUtc = null;
                return (queued, suppressed);
            }
            video.ProcessingState = "QueuedForDownload";
            video.DownloadState = "Pending";
            video.NextMetadataRefreshAtUtc = null;
            await _db.SaveChangesAsync(ct);
            await _jobs.EnqueueAsync(JobType.DownloadVideo, 10, dedupe, video.ChannelId, video.Id, null, 5, ct);
            queued = 1;
            return (queued, suppressed);
            _logger.LogInformation("Lifecycle queued download for video {Video} ({Duration}s)", video.YouTubeVideoId, video.DurationSeconds);
        }
        catch (Exception ex)
        {
            // Leaving NextMetadataRefreshAtUtc in the past lets the next pass retry.
            _logger.LogWarning(ex, "Could not queue download for video {Video}; will retry on next reconciliation", video.YouTubeVideoId);
            video.NextMetadataRefreshAtUtc = DateTimeOffset.UtcNow.AddMinutes(10);
            return (queued, suppressed);
        }
    }

    private void ScheduleRefresh(Video video, DownloadEligibility outcome, DateTimeOffset now, int minimumSeconds)
    {
        video.MetadataRefreshAttempts++;
        if (video.MetadataRefreshAttempts > VideoLifecyclePolicy.MaxRefreshAttempts)
        {
            video.NextMetadataRefreshAtUtc = null;
            video.ProcessingState = "Unavailable";
            _logger.LogInformation(
                "Lifecycle giving up on {Video} after {Attempts} refreshes ({Outcome})",
                video.YouTubeVideoId, video.MetadataRefreshAttempts, outcome);
            return;
        }

        var delay = VideoLifecyclePolicy.RefreshBackoff(outcome, video.MetadataRefreshAttempts);
        video.NextMetadataRefreshAtUtc = now + delay;
        if (video.ProcessingState is "Downloading" or "Failed" or "QueuedForDownload")
            video.ProcessingState = "Discovered";
    }

    private static VideoLifecycle Classify(Video video, DateTimeOffset now) =>
        VideoLifecyclePolicy.Classify(new VideoLifecycleInputs(
            video.LiveStatus,
            video.ScheduledStartAtUtc,
            video.ActualLiveStartAtUtc,
            video.ActualLiveEndAtUtc,
            video.DurationSeconds,
            video.Availability,
            video.IsDownloaded), now);

    private void LogTransition(Video video, string? previousStatus, long? previousDuration, VideoLifecycle current)
    {
        _logger.LogInformation(
            "VIDEO_LIFECYCLE_TRANSITION youtube_id={YouTubeId} previous_status={PreviousStatus} current_status={CurrentStatus} previous_duration={PreviousDuration} current_duration={CurrentDuration} download_eligible={Eligible}",
            video.YouTubeVideoId,
            previousStatus ?? "unknown",
            video.LiveStatus ?? "unknown",
            previousDuration ?? 0,
            video.DurationSeconds ?? 0,
            current is VideoLifecycle.Published or VideoLifecycle.CompletedReplay);
    }

    internal static VideoType ClassifyType(string? liveStatus)
    {
        if (string.IsNullOrWhiteSpace(liveStatus)) return VideoType.Normal;
        var s = liveStatus.Trim().ToLowerInvariant();
        if (s is "live" or "is_live" or "was_live" or "post_live") return VideoType.Live;
        if (s is "upcoming" or "is_upcoming") return VideoType.Premiere;
        if (s is "none" or "not_live") return VideoType.Normal;
        return VideoType.Unknown;
    }
}
