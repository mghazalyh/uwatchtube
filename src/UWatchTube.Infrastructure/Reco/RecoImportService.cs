using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure.Reco;

public sealed record RecoImportOutcome(
    string YouTubeVideoId,
    Guid? LocalVideoId,
    Guid? JobId,
    string State,
    bool AlreadyImported,
    bool AlreadyDownloaded,
    bool ExistingVideo);

public sealed record RecoImportStatus(
    string YouTubeVideoId,
    Guid? LocalVideoId,
    Guid? JobId,
    string State,
    string? Phase,
    double? ProgressPercent,
    string? ErrorCode,
    string? ErrorMessage,
    bool Retryable,
    DateTimeOffset UpdatedAtUtc);

/// <summary>Admits Reco videos into the normal library pipeline: resolve
/// metadata, create a non-scanning placeholder channel if needed, upsert the
/// video, count the daily admission, and enqueue the existing DownloadVideo
/// job. No Reco-specific downloader/processor.</summary>
public sealed class RecoImportService
{
    private static readonly Regex VideoIdRegex = new("^[A-Za-z0-9_-]{11}$", RegexOptions.Compiled);

    private readonly UWatchTubeDbContext _db;
    private readonly IYouTubeApiClient _yt;
    private readonly IYtDlpService _ytdlp;
    private readonly IStorageService _storage;
    private readonly IJobQueue _jobs;
    private readonly ISettingsService _settings;
    private readonly ILogger<RecoImportService> _logger;

    public RecoImportService(UWatchTubeDbContext db, IYouTubeApiClient yt, IYtDlpService ytdlp,
        IStorageService storage, IJobQueue jobs, ISettingsService settings,
        ILogger<RecoImportService> logger)
    {
        _db = db; _yt = yt; _ytdlp = ytdlp; _storage = storage; _jobs = jobs;
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _logger = logger;
    }

    public static bool ValidVideoId(string? id) => id is not null && VideoIdRegex.IsMatch(id);

    public static (DateTimeOffset DayStartUtc, DateTimeOffset NextResetUtc) ImportDayWindow(
        DateTimeOffset nowUtc, string tzId)
    {
        TimeZoneInfo tz;
        try { tz = TimeZoneInfo.FindSystemTimeZoneById(tzId); }
        catch { tz = TimeZoneInfo.Utc; }
        var local = TimeZoneInfo.ConvertTime(nowUtc, tz);
        var dayStartLocal = new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, local.Offset);
        var nextLocal = dayStartLocal.AddDays(1);
        return (dayStartLocal.ToUniversalTime(), nextLocal.ToUniversalTime());
    }

    public async Task<(DateTimeOffset DayStartUtc, DateTimeOffset NextResetUtc)> WindowAsync(
        DateTimeOffset nowUtc, CancellationToken ct)
    {
        var o = await _settings.GetAsync(ct);
        return ImportDayWindow(nowUtc, o.RecoImportDayTimeZone);
    }

    public async Task<int> AdmittedTodayAsync(DateTimeOffset nowUtc, CancellationToken ct)
    {
        var o = await _settings.GetAsync(ct);
        var (dayStart, _) = ImportDayWindow(nowUtc, o.RecoImportDayTimeZone);
        return await _db.RecoAdmissions.AsNoTracking()
            .CountAsync(a => a.State == "admitted" && a.AcceptedAtUtc >= dayStart, ct);
    }

    public async Task<RecoImportOutcome> ImportAsync(string youtubeVideoId, CancellationToken ct = default)
    {
        var _opts = await _settings.GetAsync(ct);
        if (!_opts.RecoFeedEnabled)
            throw new RecoException("feature_disabled", "The Reco feed is disabled.", 403);
        if (!ValidVideoId(youtubeVideoId))
            throw new RecoException("invalid_video_id", "That is not a valid YouTube video id.", 400);

        var existing = await _db.Videos.Include(v => v.Channel)
            .FirstOrDefaultAsync(v => v.YouTubeVideoId == youtubeVideoId, ct);
        if (existing is not null)
        {
            var existingJob = await ActiveDownloadJobAsync(existing.Id, ct);
            if (IsReady(existing))
                return new RecoImportOutcome(youtubeVideoId, existing.Id, null, "ready", true, true, true);
            if (existingJob is not null)
                return new RecoImportOutcome(youtubeVideoId, existing.Id, existingJob, StateOf(existing),
                    false, false, true);
            // Terminal failure falls through to a fresh admission/retry.
        }

        // Authoritative metadata (publication time) from Data API.
        var detailsList = await _yt.GetVideoDetailsAsync(new[] { youtubeVideoId }, ct);
        var details = detailsList.FirstOrDefault();
        if (details is null)
            throw new RecoException("video_not_found", "YouTube did not return that video.", 404);
        if (details.PublishedAtUtc is null)
            throw new RecoException("video_not_found", "YouTube did not expose a publication date for that video.", 404);
        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromDays(Math.Max(1, _opts.RecoMaxAgeDays));
        if (details.PublishedAtUtc.Value < cutoff)
            throw new RecoException("video_too_old", "That recommendation is older than the feed window.", 400);
        if (!string.IsNullOrEmpty(details.LiveStatus)
            && !string.Equals(details.LiveStatus, "none", StringComparison.OrdinalIgnoreCase))
            throw new RecoException("live_not_supported", "Live or upcoming streams cannot be imported from Reco.", 400);

        // Channel identity + availability from the extractor.
        var probe = await _ytdlp.ProbeAsync($"https://www.youtube.com/watch?v={youtubeVideoId}", ct);
        if (!probe.Found || string.IsNullOrWhiteSpace(probe.ChannelId))
            throw new RecoException("video_not_downloadable", "The video is not available for download.", 400);
        if (probe.IsLive)
            throw new RecoException("live_not_supported", "Live streams cannot be imported from Reco.", 400);

        // Disk guard (reuses the shared disk helper; downloader untouched).
        var free = DiskSpaceHelper.GetAvailableBytes(_storage.MediaRoot);
        if (free is not null && free < (long)_opts.RecoMinimumFreeDiskGb * 1024L * 1024L * 1024L)
            throw new RecoException("insufficient_disk_space",
                $"Not enough free disk space (minimum {_opts.RecoMinimumFreeDiskGb} GB).", 409);

        var now = DateTimeOffset.UtcNow;
        var (dayStart, nextReset) = ImportDayWindow(now, _opts.RecoImportDayTimeZone);

        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
                await using var tx = await _db.Database.BeginTransactionAsync(
                    System.Data.IsolationLevel.Serializable, ct);
                try
                {
                    // Re-check inside the transaction (double-tap / concurrent imports).
                    var current = await _db.Videos.FirstOrDefaultAsync(v => v.YouTubeVideoId == youtubeVideoId, ct);
                    if (current is not null && IsReady(current))
                    {
                        await tx.CommitAsync(ct);
                        return new RecoImportOutcome(youtubeVideoId, current.Id, null, "ready", true, true, true);
                    }
                    var currentJob = current is null ? null : await ActiveDownloadJobAsync(current.Id, ct);
                    if (current is not null && currentJob is not null)
                    {
                        await tx.CommitAsync(ct);
                        return new RecoImportOutcome(youtubeVideoId, current.Id, currentJob, StateOf(current),
                            false, false, true);
                    }

                    int admitted = await _db.RecoAdmissions.CountAsync(
                        a => a.State == "admitted" && a.AcceptedAtUtc >= dayStart, ct);
                    if (_opts.RecoImportCapPerDay > 0 && admitted >= _opts.RecoImportCapPerDay)
                        throw new RecoException("import_cap_reached",
                            $"Daily Reco import limit reached ({_opts.RecoImportCapPerDay}). Resets {nextReset:u}.",
                            429, new { resetsAtUtc = nextReset });

                    var channel = await _db.Channels.FirstOrDefaultAsync(c => c.YouTubeChannelId == probe.ChannelId, ct);
                    if (channel is null)
                    {
                        channel = new Channel
                        {
                            YouTubeChannelId = probe.ChannelId,
                            Name = probe.ChannelName ?? details.Title,
                            StorageKey = YouTubeChannelResolver.StorageKeyFor(probe.ChannelId),
                            IsEnabled = false,
                            IsSubscribed = false,
                            MonitorUploads = false,
                            MonitorLive = false,
                            IsRecoPlaceholder = true,
                        };
                        _db.Channels.Add(channel);
                        await _db.SaveChangesAsync(ct);
                    }

                    var video = current;
                    if (video is null)
                    {
                        video = new Video
                        {
                            YouTubeVideoId = youtubeVideoId,
                            ChannelId = channel.Id,
                            Title = details.Title,
                            Description = details.Description,
                            PublishedAtUtc = details.PublishedAtUtc,
                            DurationSeconds = details.DurationSeconds,
                            ViewCount = details.ViewCount,
                            LikeCount = details.LikeCount,
                            CommentCount = details.CommentCount,
                            VideoType = VideoType.Normal,
                            DownloadState = "Discovered",
                            ProcessingState = "Pending",
                            ImportedFrom = "reco",
                        };
                        _db.Videos.Add(video);
                        await _db.SaveChangesAsync(ct);
                    }
                    else
                    {
                        // Retrying a failed import: refresh facts, keep provenance/state.
                        video.DownloadState = "Discovered";
                        video.ProcessingState = "Pending";
                        video.UpdatedAtUtc = now;
                        await _db.SaveChangesAsync(ct);
                    }

                    var dedupe = JobDedupeKeys.DownloadVideo(video.Id);
                    var jobId = await _jobs.EnqueueAsync(JobType.DownloadVideo, 10, dedupe,
                        channel.Id, video.Id, null, 5, ct);

                    _db.RecoAdmissions.Add(new RecoImportAdmission
                    {
                        YouTubeVideoId = youtubeVideoId,
                        LocalVideoId = video.Id,
                        JobId = jobId,
                        AcceptedAtUtc = now,
                        State = "admitted",
                    });
                    await _db.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);

                    _logger.LogInformation("Reco import admitted {YtId} video {Video} job {Job}", youtubeVideoId, video.Id, jobId);
                    return new RecoImportOutcome(youtubeVideoId, video.Id, jobId, "queued", false, false, false);
                }
                catch
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    throw;
                }
        });
    }

    public async Task<RecoImportStatus> StatusAsync(string youtubeVideoId, CancellationToken ct = default)
    {
        if (!ValidVideoId(youtubeVideoId))
            throw new RecoException("invalid_video_id", "That is not a valid YouTube video id.", 400);
        var video = await _db.Videos.AsNoTracking()
            .FirstOrDefaultAsync(v => v.YouTubeVideoId == youtubeVideoId, ct);
        if (video is null)
            return new RecoImportStatus(youtubeVideoId, null, null, "absent", null, null, null, null, false, DateTimeOffset.UtcNow);
        var job = await ActiveDownloadJobAsync(video.Id, ct);
        var jobRow = job is null ? null : await _db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == job, ct);
        var state = StateOf(video);
        string? errorCode = null, errorMessage = null;
        if (state == "failed")
        {
            errorCode = "import_failed";
            errorMessage = jobRow?.LastError ?? "The download failed.";
        }
        return new RecoImportStatus(youtubeVideoId, video.Id, job, state,
            string.IsNullOrWhiteSpace(video.ProcessingState) ? null : video.ProcessingState,
            jobRow?.ProgressPercent, errorCode, errorMessage,
            state == "failed", DateTimeOffset.UtcNow);
    }

    private async Task<Guid?> ActiveDownloadJobAsync(Guid videoId, CancellationToken ct)
    {
        var row = await _db.Jobs.AsNoTracking()
            .Where(j => j.Type == JobType.DownloadVideo && j.VideoId == videoId
                && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running || j.Status == JobStatus.RetryWaiting))
            .OrderByDescending(j => j.CreatedAtUtc)
            .Select(j => new { j.Id })
            .FirstOrDefaultAsync(ct);
        return row?.Id;
    }

    private static bool IsReady(Video v) =>
        v.IsDownloaded && string.Equals(v.DownloadState, "Downloaded", StringComparison.OrdinalIgnoreCase);

    private static string StateOf(Video v)
    {
        if (IsReady(v)) return "ready";
        if (string.Equals(v.DownloadState, "Failed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(v.ProcessingState, "Failed", StringComparison.OrdinalIgnoreCase)) return "failed";
        if (string.Equals(v.DownloadState, "Downloading", StringComparison.OrdinalIgnoreCase)
            || string.Equals(v.DownloadState, "QueuedForDownload", StringComparison.OrdinalIgnoreCase)) return "downloading";
        if (string.Equals(v.ProcessingState, "ProcessingAssets", StringComparison.OrdinalIgnoreCase)) return "processing";
        return "queued";
    }
}
