using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure;

public sealed class ChannelScanner
{
    private readonly UWatchTubeDbContext _db;
    private readonly IYouTubeApiClient _yt;
    private readonly IJobQueue _jobs;
    private readonly ILogger<ChannelScanner> _logger;
    private readonly ISettingsService _settings;
    private readonly VideoLifecycleReconciler _lifecycle;

    public ChannelScanner(UWatchTubeDbContext db, IYouTubeApiClient yt, IJobQueue jobs, ISettingsService settings,
        VideoLifecycleReconciler lifecycle, ILogger<ChannelScanner> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _yt = yt ?? throw new ArgumentNullException(nameof(yt));
        _jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<int> ScanChannelAsync(Guid channelId, CancellationToken ct = default)
    {
        var channel = await _db.Channels.FirstOrDefaultAsync(c => c.Id == channelId, ct);
        if (channel is null)
        {
            _logger.LogWarning("Scan requested for missing channel {Channel}", channelId);
            return 0;
        }
        if (!channel.IsEnabled || !channel.MonitorUploads)
        {
            _logger.LogInformation("Skipping scan for disabled/unmonitored channel {Channel}", channelId);
            return 0;
        }
        if (string.IsNullOrWhiteSpace(channel.UploadsPlaylistId))
        {
            // Channels imported without channel metadata (e.g. recovered from a
            // client cache) have no playlist id. YouTube's uploads playlist is
            // deterministic (UC… -> UU…), so derive and persist it instead of
            // refusing to scan that channel forever.
            try
            {
                channel.UploadsPlaylistId = YouTubeChannelResolver.UploadsPlaylistIdFor(channel.YouTubeChannelId);
                _logger.LogInformation("Derived uploads playlist {Playlist} for channel {Channel}",
                    channel.UploadsPlaylistId, channelId);
                await _db.SaveChangesAsync(ct);
            }
            catch (ArgumentException)
            {
                _logger.LogWarning("Channel {Channel} has no uploads playlist", channelId);
                channel.LastError = "Missing uploads playlist";
                await _db.SaveChangesAsync(ct);
                return 0;
            }
        }
        try
        {
            channel.LastScanAtUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);

            var knownIds = await _db.Videos.Where(v => v.ChannelId == channelId).Select(v => v.YouTubeVideoId).ToListAsync(ct);
            var knownSet = new HashSet<string>(knownIds, StringComparer.Ordinal);

            var scanOpts = await _settings.GetAsync(ct);
            int backfill = scanOpts.InitialBackfillCount;
            int minDuration = scanOpts.MinimumVideoDurationSeconds;

            // Start with ~10 recent items; paginate backwards if all are new.
            var fetched = (await _yt.GetRecentUploadsAsync(channel.UploadsPlaylistId, 10, ct)).ToList();
            if (fetched.Count == 0)
            {
                // Even with nothing new in the playlist, previously discovered
                // videos may have changed lifecycle (scheduled -> replay).
                var emptyReport = await _lifecycle.ReconcileChannelAsync(channel, minDuration, ct);
                channel.LastSuccessfulScanAtUtc = DateTimeOffset.UtcNow;
                channel.LastError = null;
                await _db.SaveChangesAsync(ct);
                LogScanCompleted(channel, 0, 0, emptyReport);
                return 0;
            }
            var plan = ScanPlanner.Plan(fetched, knownSet);
            // Safety pagination: if all were new and we have known videos, fetch more up to 50.
            int safety = 0;
            while (plan.AllWereNew && knownSet.Count > 0 && safety < 4)
            {
                safety++;
                var more = await _yt.GetRecentUploadsAsync(channel.UploadsPlaylistId, 10 + safety * 10, ct);
                if (more.Count <= fetched.Count) break;
                fetched = more.ToList();
                plan = ScanPlanner.Plan(fetched, knownSet);
                if (!plan.AllWereNew) break;
            }

            int inserted = 0;
            if (plan.NewVideos.Count > 0)
            {
                var details = await _yt.GetVideoDetailsAsync(plan.NewVideos.Select(v => v.YouTubeVideoId).ToList(), ct);
                var detailMap = details.ToDictionary(d => d.YouTubeVideoId, StringComparer.Ordinal);
                bool isFirstScanEver = knownSet.Count == 0;
                // Order oldest first so baseline is stable.
                var ordered = plan.NewVideos.OrderBy(v => v.PublishedAtUtc ?? DateTimeOffset.MaxValue).ToList();
                for (int i = 0; i < ordered.Count; i++)
                {
                    var item = ordered[i];
                    if (knownSet.Contains(item.YouTubeVideoId)) continue;
                    detailMap.TryGetValue(item.YouTubeVideoId, out var det);
                    var video = new Video
                    {
                        YouTubeVideoId = item.YouTubeVideoId,
                        ChannelId = channelId,
                        Title = det?.Title ?? item.Title ?? item.YouTubeVideoId,
                        Description = det?.Description,
                        PublishedAtUtc = det?.PublishedAtUtc ?? item.PublishedAtUtc,
                        DurationSeconds = det?.DurationSeconds is > 0 ? det.DurationSeconds : null,
                        ViewCount = det?.ViewCount,
                        LikeCount = det?.LikeCount,
                        CommentCount = det?.CommentCount,
                        LiveStatus = det?.LiveStatus,
                        ScheduledStartAtUtc = det?.ScheduledStartAtUtc,
                        ActualLiveStartAtUtc = det?.ActualStartAtUtc,
                        ActualLiveEndAtUtc = det?.ActualEndAtUtc,
                        Availability = det?.Availability,
                        VideoType = VideoLifecycleReconciler.ClassifyType(det?.LiveStatus),
                        ProcessingState = "Discovered",
                        MetadataRefreshedAtUtc = det is null ? null : DateTimeOffset.UtcNow,
                        // Due immediately: the reconciliation pass below decides
                        // download eligibility (never the discovery loop).
                        NextMetadataRefreshAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1),
                    };
                    _db.Videos.Add(video);
                    await _db.SaveChangesAsync(ct);
                    inserted++;
                    knownSet.Add(item.YouTubeVideoId);
                    await StoreTopCommentsAsync(video, ct);
                    // Backfill rule: if zero, historical videos establish baseline but do not all download.
                    bool shouldDownload;
                    if (isFirstScanEver && backfill == 0)
                    {
                        shouldDownload = false;
                    }
                    else if (isFirstScanEver && backfill > 0)
                    {
                        var rankFromLatest = ordered.Count - 1 - i;
                        shouldDownload = rankFromLatest < backfill;
                    }
                    else
                    {
                        shouldDownload = true;
                    }
                    if (!shouldDownload)
                    {
                        video.ProcessingState = VideoLifecycleReconciler.BaselineProcessingState;
                        await _db.SaveChangesAsync(ct);
                    }
                }
            }

            // Lifecycle reconciliation: existing unresolved videos (scheduled
            // broadcasts, zero/unknown duration, processing replays) are
            // refreshed and re-evaluated on every scan — including manual ones —
            // so discovery dedupe never strands them.
            var reconcile = await _lifecycle.ReconcileChannelAsync(channel, minDuration, ct);
            channel.LastSuccessfulScanAtUtc = DateTimeOffset.UtcNow;
            channel.LastError = null;
            if (plan.LatestPublished is not null && (channel.LastKnownVideoPublishedAtUtc is null || plan.LatestPublished > channel.LastKnownVideoPublishedAtUtc))
                channel.LastKnownVideoPublishedAtUtc = plan.LatestPublished;
            await _db.SaveChangesAsync(ct);
            LogScanCompleted(channel, fetched.Count, inserted, reconcile);
            return inserted;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Scan failed for channel {Channel}", channelId);
            channel.LastError = ex.Message.Length > 1024 ? ex.Message[..1024] : ex.Message;
            await _db.SaveChangesAsync(ct);
            throw;
        }
    }

    private void LogScanCompleted(Channel channel, int fetched, int discovered, LifecycleReconcileReport r)
        => _logger.LogInformation(
            "CHANNEL_SCAN_COMPLETED channel={Channel} name={Name} fetched={Fetched} discovered={Discovered} reconciled={Reconciled} metadata_refreshed={Refreshed} lifecycle_transitions={Transitions} downloads_queued={Queued} duplicate_jobs_suppressed={Suppressed} confirmed_short={Short} deferred_upcoming={Upcoming} deferred_replay={Replay} deferred_unavailable={Unavailable} refresh_failures={Failures}",
            channel.Id, channel.Name, fetched, discovered, r.Examined, r.MetadataRefreshed,
            r.LifecycleTransitions, r.DownloadsQueued, r.DuplicatesSuppressed,
            r.ConfirmedShort, r.DeferredUpcoming, r.DeferredReplay,
            r.DeferredUnavailable, r.RefreshFailures);

    internal static VideoType ClassifyType(string? liveStatus)
    {
        if (string.IsNullOrWhiteSpace(liveStatus)) return VideoType.Normal;
        var s = liveStatus.ToLowerInvariant();
        if (s.Contains("live")) return VideoType.Live;
        if (s.Contains("upcoming") || s.Contains("premiere")) return VideoType.Premiere;
        if (s == "none") return VideoType.Normal;
        return VideoType.Unknown;
    }

    private async Task StoreTopCommentsAsync(Video video, CancellationToken ct)
    {
        try
        {
            var comments = await _yt.GetTopCommentsAsync(video.YouTubeVideoId, 20, ct);
            if (comments.Count == 0) return;
            var now = DateTimeOffset.UtcNow;
            foreach (var c in comments)
            {
                if (string.IsNullOrWhiteSpace(c.YouTubeCommentId)) continue;
                await UpsertCommentAsync(video.Id, c.YouTubeCommentId, null, c.Author, c.Text, c.LikeCount, c.PublishedAtUtc, now, ct);
                foreach (var r in c.Replies ?? Array.Empty<YouTubeComment>())
                {
                    if (string.IsNullOrWhiteSpace(r.YouTubeCommentId)) continue;
                    await UpsertCommentAsync(video.Id, r.YouTubeCommentId, c.YouTubeCommentId, r.Author, r.Text, r.LikeCount, r.PublishedAtUtc, now, ct);
                }
            }
            await _db.SaveChangesAsync(ct);
            var replyCount = comments.Sum(c => c.Replies?.Count ?? 0);
            _logger.LogInformation("Stored {Count} comments ({Replies} replies) for video {Video}", comments.Count, replyCount, video.YouTubeVideoId);
        }
        catch (Exception ex)
        {
            // Comments are best effort: never fail a scan because of them.
            _logger.LogWarning(ex, "Top comments fetch failed for video {Video}", video.YouTubeVideoId);
        }
    }

    private async Task UpsertCommentAsync(Guid videoId, string youtubeCommentId, string? parentId, string author, string text, long likeCount, DateTimeOffset? publishedAtUtc, DateTimeOffset now, CancellationToken ct)
    {
        var exists = await _db.VideoComments.AnyAsync(x => x.VideoId == videoId && x.YouTubeCommentId == youtubeCommentId, ct);
        if (exists) return;
        _db.VideoComments.Add(new VideoComment
        {
            VideoId = videoId,
            YouTubeCommentId = youtubeCommentId,
            ParentYouTubeCommentId = parentId,
            Author = string.IsNullOrWhiteSpace(author) ? "Unknown" : (author.Length > 256 ? author[..256] : author),
            Text = text ?? string.Empty,
            LikeCount = Math.Max(0, likeCount),
            PublishedAtUtc = publishedAtUtc,
            FetchedAtUtc = now,
        });
    }
}

public sealed class JobDispatcher
{
    private readonly IServiceProvider _sp;
    private readonly ILogger<JobDispatcher> _logger;

    public JobDispatcher(IServiceProvider sp, ILogger<JobDispatcher> logger)
    {
        _sp = sp ?? throw new ArgumentNullException(nameof(sp));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task ExecuteAsync(ClaimedJob job, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        using var scope = _sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
        try
        {
            await queue.AppendLogAsync(job.JobId, "Information", $"Starting {job.Type} attempt {job.AttemptCount}", null, ct);
            switch (job.Type)
            {
                case JobType.ScanAllChannels:
                    await HandleScanAllAsync(scope, ct);
                    break;
                case JobType.ScanChannel:
                    await HandleScanChannelAsync(scope, job, ct);
                    break;
                case JobType.DownloadVideo:
                    await HandleDownloadAsync(scope, job, ct);
                    break;
                case JobType.ProcessCaptions:
                    await HandleProcessCaptionsAsync(scope, job, ct);
                    break;
                case JobType.DetectDuplicate:
                    await HandleDetectDuplicateAsync(scope, job, ct);
                    break;
                case JobType.MonitorLiveChannel:
                    await HandleMonitorLiveAsync(scope, job, ct);
                    break;
                case JobType.RecordLiveStream:
                    await HandleRecordLiveAsync(scope, job, ct);
                    break;
                case JobType.RefreshMetadata:
                    await HandleRefreshMetadataAsync(scope, job, ct);
                    break;
                case JobType.GenerateThumbnail:
                    await HandleGenerateThumbnailAsync(scope, job, ct);
                    break;
                case JobType.Cleanup:
                    await HandleCleanupAsync(scope, ct);
                    break;
                case JobType.VerifyLibrary:
                    await HandleVerifyLibraryAsync(scope, ct);
                    break;
                case JobType.FetchLiveVod:
                    await HandleFetchLiveVodAsync(scope, job, ct);
                    break;
                case JobType.RepairFaststart:
                    await HandleRepairFaststartAsync(scope, job, ct);
                    break;
                case JobType.CleanupMedia:
                    await HandleCleanupMediaAsync(scope, job, ct);
                    break;
                case JobType.SyncWatchedToYouTube:
                    await HandleSyncWatchedAsync(scope, job, ct);
                    break;
                case JobType.StorageAudit:
                    await HandleStorageAuditAsync(scope, job, ct);
                    break;
                default:
                    throw new InvalidOperationException($"Unknown job type {job.Type}");
            }
            await queue.CompleteAsync(job.JobId, true, null, false, null, ct);
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogInformation(ex, "Job {Job} canceled", job.JobId);
            await queue.CompleteAsync(job.JobId, false, "Canceled", false, null, CancellationToken.None);
            throw;
        }
        catch (StorageUnavailableException ex)
        {
            _logger.LogWarning("Job {Job} paused for storage: {Reason}", job.JobId, ex.Message);
            await queue.DeferAsync(job.JobId, ex.Message, TimeSpan.FromSeconds(30), CancellationToken.None);
        }
        catch (DownloadDeferredException ex)
        {
            // Not a failure: retry later without consuming an attempt and without
            // marking the job Succeeded (the video must stay re-evaluable).
            _logger.LogInformation("Job {Job} deferred: {Reason} (retry in {Delay})", job.JobId, ex.Message, ex.RetryAfter);
            await queue.DeferAsync(job.JobId, ex.Message, ex.RetryAfter, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Job {Job} type {Type} failed", job.JobId, job.Type);
            // Transient vs permanent: retry transient up to MaxAttempts.
            bool transient = IsTransient(ex);
            await queue.CompleteAsync(job.JobId, false, ex.Message, transient, transient ? JobRetryPolicy.DelayForAttempt(job.AttemptCount) : null, CancellationToken.None);
        }
    }

    public static bool IsTransient(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        if (ex is OperationCanceledException) return false;
        var msg = ex.Message ?? string.Empty;
        // Duration-policy skips are deliberate, never retried.
        if (msg.StartsWith("Skipped:", StringComparison.OrdinalIgnoreCase)) return false;
        if (ex is HttpRequestException || ex is TimeoutException || ex is TaskCanceledException) return true;
        if (ex is Microsoft.EntityFrameworkCore.DbUpdateException) return true;
        // Permanent YouTube/content errors: do not retry forever.
        if (msg.Contains("private video", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("video unavailable", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("has been removed", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("members-only", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("join this channel", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("confirm your age", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("age-restricted", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("unsupported url", StringComparison.OrdinalIgnoreCase))
            return false;
        // Transient network/YouTube throttling/blocking: retry with backoff.
        // Includes HTTP 403 from googlevideo (often client/IP dependent; downloader tries other player clients).
        foreach (var token in new[] { "transient", "timeout", "timed out", "network", "connection", "429", "403", "500", "502", "503", "504", "unable to download", "http error" })
        {
            if (msg.Contains(token, StringComparison.OrdinalIgnoreCase)) return true;
        }
        // Unknown failures: retry (bounded by MaxAttempts) rather than dropping content.
        return true;
    }

    private async Task HandleScanAllAsync(IServiceScope scope, CancellationToken ct)
    {
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
        var channels = await db.Channels.AsNoTracking().Where(c => c.IsEnabled && c.MonitorUploads).Select(c => c.Id).ToListAsync(ct);
        foreach (var id in channels)
            await queue.EnqueueAsync(JobType.ScanChannel, 0, JobDedupeKeys.ScanChannel(id), id, null, null, 3, ct);
    }

    private async Task HandleScanChannelAsync(IServiceScope scope, ClaimedJob job, CancellationToken ct)
    {
        if (job.ChannelId is null) throw new InvalidOperationException("ScanChannel job missing channelId.");
        var scanner = scope.ServiceProvider.GetRequiredService<ChannelScanner>();
        await scanner.ScanChannelAsync(job.ChannelId.Value, ct);
    }

    private async Task HandleDownloadAsync(IServiceScope scope, ClaimedJob job, CancellationToken ct)
    {
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
        var yt = scope.ServiceProvider.GetRequiredService<IYtDlpService>();
        var ff = scope.ServiceProvider.GetRequiredService<IFfmpegService>();
        var storage = scope.ServiceProvider.GetRequiredService<IStorageService>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<JobDispatcher>>();

        if (job.VideoId is null) throw new InvalidOperationException("Download job missing videoId.");
        var video = await db.Videos.Include(v => v.Channel).FirstOrDefaultAsync(v => v.Id == job.VideoId, ct)
            ?? throw new KeyNotFoundException($"Video {job.VideoId} not found.");
        if (video.Channel is null) throw new InvalidOperationException("Video has no channel.");
        if (await queue.IsCancellationRequestedAsync(job.JobId, ct))
            throw new OperationCanceledException("Cancellation requested.");

        // Fail closed before touching state or spawning yt-dlp.
        scope.ServiceProvider.GetRequiredService<IStorageHealth>().EnsureWritable();

        video.DownloadState = "Downloading";
        video.ProcessingState = "Downloading";
        video.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        try
        {
            await DownloadCoreAsync(scope, db, queue, yt, ff, storage, logger, job, video, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (DownloadDeferredException ex)
        {
            // Not a failure: the media/replay is not available yet. Defer the
            // job without consuming an attempt and leave the video re-evaluable.
            try
            {
                video.ProcessingState = "Discovered";
                video.DownloadState = "Pending";
                video.NextMetadataRefreshAtUtc = DateTimeOffset.UtcNow + ex.RetryAfter;
                video.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(CancellationToken.None);
                await queue.DeferAsync(job.JobId, ex.Message, ex.RetryAfter, CancellationToken.None);
            }
            catch { }
            logger.LogInformation("Download deferred for video {Video}: {Reason}", video.YouTubeVideoId, ex.Message);
            throw;
        }
        catch (StorageUnavailableException)
        {
            try
            {
                video.ProcessingState = "QueuedForDownload";
                if (video.DownloadState is "Downloading" or "Failed") video.DownloadState = "Pending";
                video.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(CancellationToken.None);
            }
            catch { }
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Download failed for video {Video}", video.YouTubeVideoId);
            try
            {
                // Duration-policy skips already restored a re-evaluable state
                // (Discovered/Pending); do not poison it with Failed.
                if (!ex.Message.StartsWith("Skipped:", StringComparison.OrdinalIgnoreCase))
                {
                    video.ProcessingState = "Failed";
                    if (video.DownloadState == "Downloading") video.DownloadState = "Failed";
                    video.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    await db.SaveChangesAsync(CancellationToken.None);
                }
            }
            catch { }
            throw;
        }
    }

    private static async Task DownloadCoreAsync(IServiceScope scope, UWatchTubeDbContext db, IJobQueue queue, IYtDlpService yt, IFfmpegService ff, IStorageService storage, ILogger logger, ClaimedJob job, Video video, CancellationToken ct)
    {
        scope.ServiceProvider.GetRequiredService<IStorageHealth>().EnsureWritable();
        Directory.CreateDirectory(storage.TempRoot);
        // Minimum-duration policy (server-side): resolve unknown VOD duration
        // via cheap metadata first; never spend yt-dlp work on a known-short
        // video. Live videos are exempt.
        var durationGate = await DownloadDurationGate.CheckAsync(
            db,
            scope.ServiceProvider.GetRequiredService<ISettingsService>(),
            scope.ServiceProvider.GetRequiredService<IYouTubeApiClient>(),
            yt,
            video, logger, ct);
        if (durationGate.Outcome == DownloadGateOutcome.ConfirmedShort)
            throw new InvalidOperationException("Skipped: " + durationGate.Message);
        if (durationGate.Outcome == DownloadGateOutcome.Deferred)
            throw new DownloadDeferredException(durationGate.Message ?? "download deferred",
                durationGate.RetryAfter ?? TimeSpan.FromMinutes(10));

        // A finished broadcast may still be processing its replay. Do not spend
        // a download (or an attempt) on media that does not exist yet.
        var gateLifecycle = VideoLifecyclePolicy.Classify(new VideoLifecycleInputs(
            video.LiveStatus, video.ScheduledStartAtUtc, video.ActualLiveStartAtUtc,
            video.ActualLiveEndAtUtc, video.DurationSeconds, video.Availability, video.IsDownloaded),
            DateTimeOffset.UtcNow);
        if (gateLifecycle is VideoLifecycle.CompletedReplay or VideoLifecycle.ReplayPending)
        {
            var (available, availabilityError) = await yt.CheckVodAvailableAsync(video.YouTubeVideoId, ct);
            if (!available && !Helpers.LooksPermanentlyUnavailable(availabilityError))
                throw new DownloadDeferredException(
                    "replay not ready: " + (availabilityError ?? "no playable formats"),
                    TimeSpan.FromMinutes(10));
            if (!available)
                throw new InvalidOperationException("Skipped: unavailable (" + availabilityError + ")");
        }
        var videoUrl = $"https://www.youtube.com/watch?v={video.YouTubeVideoId}";
        var tempPath = Path.Combine(storage.TempRoot, $"{video.YouTubeVideoId}_{Guid.NewGuid():N}.mp4");
        var progress = new Progress<DownloadProgress>(p =>
        {
            // Fire-and-forget heartbeat (best effort).
            _ = queue.HeartbeatAsync(job.JobId, p.Percent, YtDlpService.FormatProgressText(p), CancellationToken.None);
        });
        var result = await yt.DownloadAsync(videoUrl, tempPath, null, progress, ct);
        if (!result.Success)
        {
            video.DownloadState = result.Canceled ? "Canceled" : "Failed";
            await db.SaveChangesAsync(ct);
            if (result.Canceled) throw new OperationCanceledException("Download canceled.");
            throw new InvalidOperationException(result.Error ?? "Download failed");
        }
        // Validate.
        var probe = await ff.ProbeAsync(tempPath, ct);
        if (!probe.Success || (probe.DurationSeconds is <= 0 && video.DurationSeconds is <= 0))
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            video.DownloadState = "Failed";
            await db.SaveChangesAsync(ct);
            throw new InvalidOperationException(probe.Error ?? "Downloaded file failed validation (ffprobe).");
        }
        // Transcode if needed to playback-compatible MP4 (transcode output
        // is faststart-normalized). Otherwise ensure moov-first so browsers
        // start playback without fetching the file tail.
        string finalTemp = tempPath;
        string? transcodeTmp = null;
        var mediaInfo = new MediaProbeInfo { VideoCodec = probe.VideoCodec, AudioCodec = probe.AudioCodec };
        if (MediaCompatibility.NeedsTranscode(mediaInfo))
        {
            transcodeTmp = Path.Combine(storage.TempRoot, $"{video.YouTubeVideoId}_{Guid.NewGuid():N}_compat.mp4");
            var tr = await ff.EnsurePlaybackCompatibleAsync(tempPath, transcodeTmp, ct);
            if (tr.Success && tr.OutputPath is not null && File.Exists(tr.OutputPath))
            {
                try { File.Delete(tempPath); } catch { }
                finalTemp = tr.OutputPath;
                probe = await ff.ProbeAsync(finalTemp, ct);
            }
            else
            {
                logger.LogWarning("Transcode failed, keeping original: {Err}", tr.Error);
            }
        }
        else if (!FfmpegService.IsFastStart(finalTemp))
        {
            var fsTmp = Path.Combine(storage.TempRoot, $"{video.YouTubeVideoId}_{Guid.NewGuid():N}_faststart.mp4");
            var fsr = await ff.RemuxFaststartAsync(finalTemp, fsTmp, ct);
            if (fsr.Success && fsr.OutputPath is not null && File.Exists(fsr.OutputPath))
            {
                try { File.Delete(tempPath); } catch { }
                finalTemp = fsr.OutputPath;
                probe = await ff.ProbeAsync(finalTemp, ct);
            }
            else
            {
                logger.LogWarning("Faststart remux failed, keeping original: {Err}", fsr.Error);
            }
        }
        var rel = StoragePaths.VideoRelativePath(video.Channel.StorageKey, video.YouTubeVideoId, "video.mp4");
        await storage.EnsureVideoDirectoryAsync(video.Channel.StorageKey, video.YouTubeVideoId, ct);
        await storage.MoveTempToFinalAsync(finalTemp, rel, ct);
        try { if (transcodeTmp is not null && File.Exists(transcodeTmp) && !string.Equals(transcodeTmp, finalTemp, StringComparison.OrdinalIgnoreCase)) File.Delete(transcodeTmp); } catch { }
        if (File.Exists(tempPath)) try { File.Delete(tempPath); } catch { }

        video.RelativeVideoPath = rel;
        video.IsDownloaded = true;
        video.DownloadedAtUtc = DateTimeOffset.UtcNow;
        video.DownloadState = "Downloaded";
        video.FileSizeBytes = probe.FileSizeBytes ?? (storage.FinalExists(rel) ? new FileInfo(storage.ToAbsolute(rel)).Length : null);
        video.Width = probe.Width ?? video.Width;
        video.Height = probe.Height ?? video.Height;
        video.MimeType = "video/mp4";
        if (probe.DurationSeconds is not null) video.DurationSeconds = (long)probe.DurationSeconds.Value;
        if (video.IsPartialCapture)
        {
            // A fresh full fetch supersedes the interrupted capture. History
            // stays in the note; the flag clears because the file is complete.
            var note = $"Completed via post-live VOD fetch ({video.DurationSeconds}s).";
            video.CaptureNote = string.IsNullOrWhiteSpace(video.CaptureNote)
                ? note
                : (video.CaptureNote + " | " + note).Length > 1024
                    ? (video.CaptureNote + " | " + note)[..1024]
                    : video.CaptureNote + " | " + note;
            video.IsPartialCapture = false;
        }
        video.ProcessingState = "ProcessingAssets";
        video.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        // Thumbnail via dedicated service: best effort, never fails the download.
        // Validates existing files, falls back across YouTube variants, validates
        // image bytes, stores with the correct extension, and records ThumbnailState.
        try
        {
            var thumbs = scope.ServiceProvider.GetRequiredService<IThumbnailService>();
            await thumbs.FetchAndStoreAsync(video.Id, job.JobId.ToString(), ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Thumbnail processing failed for {Video} (download still succeeded)", video.YouTubeVideoId);
        }
        // Caption processing runs first; it enqueues duplicate detection only
        // after reaching a terminal state (captions ready or truthfully absent).
        await queue.EnqueueAsync(JobType.ProcessCaptions, 0, JobDedupeKeys.Captions(video.Id), video.ChannelId, video.Id, null, 3, ct);
    }

    private async Task HandleProcessCaptionsAsync(IServiceScope scope, ClaimedJob job, CancellationToken ct)
    {
        scope.ServiceProvider.GetRequiredService<IStorageHealth>().EnsureWritable();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var yt = scope.ServiceProvider.GetRequiredService<IYtDlpService>();
        var storage = scope.ServiceProvider.GetRequiredService<IStorageService>();
        var processor = scope.ServiceProvider.GetRequiredService<CaptionProcessor>();
        var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
        var whisper = scope.ServiceProvider.GetRequiredService<IWhisperService>();
        var ads = scope.ServiceProvider.GetRequiredService<IAdSegmentDetector>();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<JobDispatcher>>();
        if (job.VideoId is null) throw new InvalidOperationException("ProcessCaptions missing videoId.");
        var video = await db.Videos.Include(v => v.Channel).FirstOrDefaultAsync(v => v.Id == job.VideoId, ct)
            ?? throw new KeyNotFoundException("Video not found.");
        try
        {
            await ProcessCaptionsCoreAsync(db, yt, storage, processor, whisper, ads, settings, logger, video, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Caption processing failed for video {Video}", video.YouTubeVideoId);
            try
            {
                video.ProcessingState = "Failed";
                video.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(CancellationToken.None);
            }
            catch { }
            throw;
        }
        // Terminal state reached (captions stored or truthfully absent):
        // only now is duplicate detection meaningful.
        await queue.EnqueueAsync(JobType.DetectDuplicate, 0, JobDedupeKeys.Duplicate(video.Id), video.ChannelId, video.Id, null, 3, ct);
    }

    private static async Task ProcessCaptionsCoreAsync(UWatchTubeDbContext db, IYtDlpService yt, IStorageService storage, CaptionProcessor processor, IWhisperService whisper, IAdSegmentDetector ads, ISettingsService settings, ILogger logger, Video video, CancellationToken ct)
    {
        video.LastCaptionAttemptAtUtc = DateTimeOffset.UtcNow;
        // Live leftovers are exempt: interrupted live captures rarely carry
        // usable captions, and the user accepts that. Everything else is strict.
        if (video.IsPartialCapture)
        {
            video.HasCaptions = false;
            await db.SaveChangesAsync(ct);
            return;
        }
        var videoUrl = $"https://www.youtube.com/watch?v={video.YouTubeVideoId}";
        var dir = Path.GetDirectoryName(storage.ToAbsolute(StoragePaths.VideoRelativePath(video.Channel!.StorageKey, video.YouTubeVideoId)))!;
        storage.EnsureWritable();
        Directory.CreateDirectory(dir);
        storage.EnsureWritable();
        var downloads = await yt.DownloadCaptionsAsync(videoUrl, dir, "en", ct);
        if (downloads.Count == 0)
        {
            // Local fallback: transcribe our own media file. Immune to PO/429
            // walls by construction (no YouTube calls at all).
            var transcribed = await TryLocalTranscriptionAsync(db, storage, processor, whisper, settings, logger, video, ct);
            if (!transcribed)
            {
                // Loud by design: silent zero-caption runs are how coverage rotted
                // to 33% unnoticed. Surfaces in logs + Diagnostics triage.
                logger.LogWarning("No captions stored for video {YtId} ({Title}): subtitle fetch returned nothing (PO token wall / 429 / genuinely no subs). Will retry on a future backfill.", video.YouTubeVideoId, video.Title);
                video.HasCaptions = false;
                await db.SaveChangesAsync(ct);
                return;
            }
        }
        else
        {
            // Manual over automatic, English first, then everything else.
            // Fingerprint every usable track (each language gets its own row).
            static int Rank(CaptionDownload d) =>
                (d.Kind.Equals("Manual", StringComparison.OrdinalIgnoreCase) ? 0 : 100) +
                (d.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? 0 : 10);
            var ordered = downloads.OrderBy(Rank).Take(6).ToList();
            int stored = 0;
            foreach (var d in ordered)
            {
                try
                {
                    storage.EnsureWritable();
                    var vtt = await File.ReadAllTextAsync(d.FilePath, ct);
                    var auto = d.Kind.Equals("Automatic", StringComparison.OrdinalIgnoreCase);
                    var safeLang = new string(d.Language.Where(ch => char.IsLetterOrDigit(ch) || ch == '-').ToArray());
                    if (string.IsNullOrWhiteSpace(safeLang)) safeLang = "en";
                    var fileName = $"captions.{safeLang}{(auto ? ".auto" : "")}.vtt";
                    var rel = StoragePaths.VideoRelativePath(video.Channel.StorageKey, video.YouTubeVideoId, fileName);
                    var abs = storage.ToAbsolute(rel);
                    if (!string.Equals(d.FilePath, abs, StringComparison.OrdinalIgnoreCase))
                    {
                        storage.EnsureWritable();
                        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
                        File.Copy(d.FilePath, abs, true);
                    }
                    await processor.ProcessVttAsync(video.Id, safeLang, d.Kind, vtt, rel, ct);
                    stored++;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Caption track failed {File}", d.FilePath);
                }
            }
            video.HasCaptions = stored > 0;
            await db.SaveChangesAsync(ct);
            if (!video.HasCaptions) return;
        }
        // Fresh captions just landed (either pipeline): index repeat-read ad
        // segments for the player to auto-skip. Best-effort, never fails the job.
        try
        {
            await ads.DetectAndStoreAsync(video.Id, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Ad detection failed for video {YtId}", video.YouTubeVideoId);
        }
    }

    /// <summary>Whisper fallback: transcribe the downloaded media file when
    /// yt-dlp brings nothing back. Returns true when captions were stored.</summary>
    private static async Task<bool> TryLocalTranscriptionAsync(UWatchTubeDbContext db, IStorageService storage, CaptionProcessor processor, IWhisperService whisper, ISettingsService settings, ILogger logger, Video video, CancellationToken ct)
    {
        UWatchTubeOptions opts;
        try { opts = await settings.GetAsync(ct); }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Whisper fallback skipped for {YtId}: settings unreadable", video.YouTubeVideoId);
            return false;
        }
        if (!opts.WhisperEnabled)
        {
            logger.LogInformation("Whisper fallback disabled; skipping local transcription for {YtId}", video.YouTubeVideoId);
            return false;
        }
        string mediaAbs;
        try
        {
            if (string.IsNullOrWhiteSpace(video.RelativeVideoPath)) return false;
            mediaAbs = storage.ToAbsolute(video.RelativeVideoPath);
            if (!File.Exists(mediaAbs)) return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Whisper fallback skipped for {YtId}: media path unresolvable", video.YouTubeVideoId);
            return false;
        }
        logger.LogInformation("No yt-dlp captions for {YtId}; transcribing locally ({Bytes} bytes media)",
            video.YouTubeVideoId, new FileInfo(mediaAbs).Length);
        string? vttAbs;
        try
        {
            storage.EnsureWritable();
            vttAbs = await whisper.TranscribeToVttAsync(mediaAbs, Path.GetDirectoryName(mediaAbs)!, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Local transcription failed for {YtId}", video.YouTubeVideoId);
            return false;
        }
        if (string.IsNullOrWhiteSpace(vttAbs) || !File.Exists(vttAbs)) return false;
        try
        {
            var vtt = await File.ReadAllTextAsync(vttAbs, ct);
            if (string.IsNullOrWhiteSpace(vtt) || vtt.Length < 100)
            {
                logger.LogWarning("Local transcription empty for {YtId}", video.YouTubeVideoId);
                return false;
            }
            var rel = StoragePaths.VideoRelativePath(video.Channel!.StorageKey, video.YouTubeVideoId, "captions.en.transcribed.vtt");
            var abs = storage.ToAbsolute(rel);
            if (!string.Equals(vttAbs, abs, StringComparison.OrdinalIgnoreCase))
            {
                storage.EnsureWritable();
                Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
                File.Copy(vttAbs, abs, true);
            }
            await processor.ProcessVttAsync(video.Id, "en", "Transcribed", vtt, rel, ct);
            video.HasCaptions = true;
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Local transcription stored for {YtId} ({Chars} chars)", video.YouTubeVideoId, vtt.Length);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Local transcription store failed for {YtId}", video.YouTubeVideoId);
            return false;
        }
    }

    private static readonly SemaphoreSlim YouTubeSyncGate = new(1, 1);
    private static DateTimeOffset _lastYouTubeSync = DateTimeOffset.MinValue;

    /// <summary>Mirror a watched video to the user's YouTube history.
    /// Unofficial: yt-dlp's mark-watched endpoint with a logged-in cookies
    /// file. Deliberately gentle: one call per YouTubeSyncIntervalSeconds,
    /// serialized, never parallel with another sync.</summary>
    private async Task HandleSyncWatchedAsync(IServiceScope scope, ClaimedJob job, CancellationToken ct)
    {
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<JobDispatcher>>();
        if (job.VideoId is null) throw new InvalidOperationException("SyncWatchedToYouTube missing videoId.");
        var video = await db.Videos.Include(v => v.Channel).FirstOrDefaultAsync(v => v.Id == job.VideoId, ct)
            ?? throw new KeyNotFoundException("Video not found.");
        var progress = await db.PlaybackProgress.FirstOrDefaultAsync(p => p.VideoId == video.Id, ct);
        if (progress is null || !progress.IsCompleted)
        {
            logger.LogInformation("YouTube sync skipped for {YtId}: not watched", video.YouTubeVideoId);
            return;
        }
        if (progress.YouTubeSyncedAtUtc is not null) return;

        var opts = await settings.GetAsync(ct);
        if (!opts.YouTubeSyncEnabled)
        {
            logger.LogInformation("YouTube sync disabled; skipping {YtId}", video.YouTubeVideoId);
            return;
        }
        var cookies = Path.IsPathRooted(opts.YouTubeCookiesFile)
            ? opts.YouTubeCookiesFile
            : Path.Combine(AppContext.BaseDirectory, opts.YouTubeCookiesFile);
        if (!File.Exists(cookies))
            throw new InvalidOperationException(
                $"YouTube cookies file not found at '{cookies}'. Export cookies.txt from a logged-in YouTube browser session and place it there.");

        var exe = string.IsNullOrWhiteSpace(opts.YtDlpPath) ? "yt-dlp" : opts.YtDlpPath;
        await YouTubeSyncGate.WaitAsync(ct);
        try
        {
            var wait = opts.YouTubeSyncIntervalSeconds - (DateTimeOffset.UtcNow - _lastYouTubeSync).TotalSeconds;
            if (wait > 0) await Task.Delay(TimeSpan.FromSeconds(wait), ct);
            var url = $"https://www.youtube.com/watch?v={video.YouTubeVideoId}";
            var (exit, _, stderr) = await ProcessRunner.RunCaptureAsync(exe,
                ["--mark-watched", "--simulate", "--no-warnings", "--cookies", cookies, url], ct);
            _lastYouTubeSync = DateTimeOffset.UtcNow;
            progress.YouTubeSyncAttempts++;
            if (exit != 0)
            {
                progress.YouTubeSyncError = Truncate(stderr, 500);
                await db.SaveChangesAsync(CancellationToken.None);
                throw new InvalidOperationException($"yt-dlp mark-watched exit {exit}: {TrimForLog(stderr)}");
            }
            progress.YouTubeSyncedAtUtc = DateTimeOffset.UtcNow;
            progress.YouTubeSyncError = null;
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Marked watched on YouTube: {YtId}", video.YouTubeVideoId);
        }
        finally
        {
            YouTubeSyncGate.Release();
        }
    }

    private static string Truncate(string? s, int max) =>
        string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[^max..]);
    private static string TrimForLog(string? s) =>
        string.IsNullOrWhiteSpace(s) ? "no output" : (s.Length <= 300 ? s.Trim() : s[^300..].Trim());

    private async Task HandleDetectDuplicateAsync(IServiceScope scope, ClaimedJob job, CancellationToken ct)
    {
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<JobDispatcher>>();
        if (job.VideoId is null) throw new InvalidOperationException("DetectDuplicate missing videoId.");
        var video = await db.Videos.FirstOrDefaultAsync(v => v.Id == job.VideoId, ct) ?? throw new KeyNotFoundException("Video not found.");
        try
        {
            var detector = scope.ServiceProvider.GetRequiredService<IDuplicateDetector>();
            var settingsSvc = scope.ServiceProvider.GetRequiredService<ISettingsService>();
            await DetectDuplicateCoreAsync(db, detector, settingsSvc, video, ct);
            video.ProcessingState = "Ready";
            video.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Duplicate detection failed for video {Video}", video.YouTubeVideoId);
            try
            {
                video.ProcessingState = "Failed";
                video.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(CancellationToken.None);
            }
            catch { }
            throw;
        }
    }

    private static async Task DetectDuplicateCoreAsync(UWatchTubeDbContext db, IDuplicateDetector detector, ISettingsService settingsSvc, Video video, CancellationToken ct)
    {
        var caption = await db.Captions.AsNoTracking().Where(c => c.VideoId == video.Id).OrderBy(c => c.Kind).FirstOrDefaultAsync(ct);
        if (caption?.NormalizedText is null || caption.MinHashSignature is null)
        {
            video.DuplicateState = DuplicateState.Unknown;
            video.IsDuplicate = false;
            await db.SaveChangesAsync(ct);
            return;
        }
        // Exact check.
        var siblings = await db.Captions.AsNoTracking()
            .Where(c => c.VideoId != video.Id && c.Video!.ChannelId == video.ChannelId && c.NormalizedHash != null)
            .Select(c => new { c.VideoId, c.NormalizedHash })
            .ToListAsync(ct);
        foreach (var s in siblings)
        {
            if (string.Equals(s.NormalizedHash, caption.NormalizedHash, StringComparison.OrdinalIgnoreCase))
            {
                video.DuplicateState = DuplicateState.Duplicate;
                video.IsDuplicate = true;
                video.DuplicateScore = 1.0;
                video.DuplicateOfVideoId = s.VideoId;
                video.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(ct);
                return;
            }
        }
        var opts = await settingsSvc.GetAsync(ct);
        var sig = MinHash.Decode(caption.MinHashSignature);
        var match = await detector.FindBestMatchAsync(video.ChannelId, video.Id, caption.NormalizedText, caption.WordCount, sig, opts.DuplicateThreshold, opts.PossibleDuplicateThreshold, ct);
        if (match is null || match.State == DuplicateState.Unique || match.VideoId == Guid.Empty)
        {
            video.DuplicateState = DuplicateState.Unique;
            video.IsDuplicate = false;
            video.DuplicateScore = match?.Score;
            video.DuplicateOfVideoId = null;
        }
        else
        {
            video.DuplicateState = match.State;
            video.IsDuplicate = match.State == DuplicateState.Duplicate;
            video.DuplicateScore = match.Score;
            video.DuplicateOfVideoId = match.VideoId;
        }
        video.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    private async Task HandleMonitorLiveAsync(IServiceScope scope, ClaimedJob job, CancellationToken ct)
    {
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var yt = scope.ServiceProvider.GetRequiredService<IYtDlpService>();
        var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<JobDispatcher>>();
        Guid? channelId = job.ChannelId;
        if (channelId is null && job.PayloadJson is not null)
        {
            try { channelId = Guid.Parse(job.PayloadJson.Trim('"')); } catch { }
        }
        List<Channel> targets;
        if (channelId is not null)
            targets = await db.Channels.Where(c => c.Id == channelId && c.IsEnabled && c.MonitorLive).ToListAsync(ct);
        else
            targets = await db.Channels.Where(c => c.IsEnabled && c.MonitorLive).ToListAsync(ct);
        foreach (var ch in targets)
        {
            try
            {
                var liveUrl = $"https://www.youtube.com/channel/{ch.YouTubeChannelId}/live";
                var probe = await yt.ProbeLiveAsync(liveUrl, ct);
                ch.LastLiveCheckAtUtc = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(ct);
                // Resolve the current live broadcast: channel probe first, then
                // any upcoming premiere for this channel probed directly.
                // Premieres are often invisible to the channel /live tab while
                // they are actually broadcasting.
                string? liveId = probe.Found && probe.IsLive && !string.IsNullOrWhiteSpace(probe.YouTubeVideoId)
                    ? probe.YouTubeVideoId : null;
                string? liveTitle = probe.Title;
                string? liveStatus = probe.LiveStatus;
                DateTimeOffset? liveStart = probe.ActualStartTime;
                if (liveId is null)
                {
                    var upcoming = await db.Videos
                        .Where(v => v.ChannelId == ch.Id && v.VideoType == VideoType.Premiere
                            && v.ActualLiveEndAtUtc == null && v.LiveStatus != "was_live")
                        .ToListAsync(ct);
                    foreach (var up in upcoming)
                    {
                        VideoProbeResult vprobe;
                        try { vprobe = await yt.ProbeLiveAsync($"https://www.youtube.com/watch?v={up.YouTubeVideoId}", ct); }
                        catch { continue; }
                        if (vprobe.Found && vprobe.IsLive && !string.IsNullOrWhiteSpace(vprobe.YouTubeVideoId))
                        {
                            liveId = vprobe.YouTubeVideoId;
                            liveTitle = vprobe.Title ?? up.Title;
                            liveStatus = vprobe.LiveStatus;
                            liveStart = vprobe.ActualStartTime;
                            break;
                        }
                    }
                }
                if (liveId is null)
                {
                    // A channel probe is authoritative for the active-live projection.
                    // In particular, yt-dlp returns no item when /live has no current
                    // broadcast; do not leave yesterday's DB row and recorder projected
                    // as live forever.
                    var activeJobs = await db.Jobs
                        .Where(j => j.ChannelId == ch.Id && j.Type == JobType.RecordLiveStream &&
                                    (j.Status == JobStatus.Running || j.Status == JobStatus.Queued || j.Status == JobStatus.RetryWaiting))
                        .ToListAsync(ct);
                    foreach (var active in activeJobs)
                    {
                        if (active.Status == JobStatus.Running)
                        {
                            // Mid-capture recorder: request cancellation so the
                            // worker finalizes it on its next observation; we do
                            // not kill an in-flight recording.
                            await queue.RequestCancelAsync(active.Id, ct);
                        }
                        else
                        {
                            // Queued / retry-waiting capture for a channel with no
                            // current live must NOT linger as "LIVE · RETRYING"
                            // (RequestCancelAsync alone leaves it stuck in
                            // RetryWaiting forever). Terminate it outright.
                            active.CancellationRequested = true;
                            active.Status = JobStatus.Canceled;
                            active.CompletedAtUtc = DateTimeOffset.UtcNow;
                            active.ProgressText = "Stream ended";
                            active.LastError = "No current live broadcast detected; capture canceled";
                        }
                    }

                    var endedRows = await db.Videos
                        .Where(v => v.ChannelId == ch.Id && v.ActualLiveEndAtUtc == null)
                        .ToListAsync(ct);
                    foreach (var ended in endedRows)
                    {
                        if (!Helpers.IsLikelyLive(ended)) continue;
                        ended.LiveStatus = probe.LiveStatus is "error" ? "live_check_failed" : "was_live";
                        ended.ActualLiveEndAtUtc = DateTimeOffset.UtcNow;
                        if (ended.ProcessingState == "RecordingLive" || ended.ProcessingState == "CaptureBlocked")
                            ended.ProcessingState = "Failed";
                        ended.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    }
                    await db.SaveChangesAsync(ct);
                    await EnqueueVodBackfillAsync(db, queue, ch.Id, endedRows, ct);
                    continue;
                }
                var dedupe = JobDedupeKeys.RecordLive(liveId);
                // The probe is authoritative for the CURRENT live: retire any
                // other previously-active live state for this channel, otherwise
                // a superseded broadcast keeps projecting as live forever.
                var superseded = await db.Videos
                    .Where(v => v.ChannelId == ch.Id && v.YouTubeVideoId != liveId && v.ActualLiveEndAtUtc == null)
                    .ToListAsync(ct);
                foreach (var old in superseded)
                {
                    if (!Helpers.IsLikelyLive(old)) continue;
                    old.LiveStatus = "was_live";
                    old.ActualLiveEndAtUtc = DateTimeOffset.UtcNow;
                    if (old.ProcessingState == "RecordingLive" || old.ProcessingState == "CaptureBlocked")
                        old.ProcessingState = "Failed";
                    old.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    var oldJobs = await db.Jobs
                        .Where(j => j.VideoId == old.Id && j.Type == JobType.RecordLiveStream &&
                                    (j.Status == JobStatus.Queued || j.Status == JobStatus.RetryWaiting))
                        .ToListAsync(ct);
                    foreach (var oj in oldJobs)
                    {
                        oj.CancellationRequested = true;
                        oj.Status = JobStatus.Canceled;
                        oj.CompletedAtUtc = DateTimeOffset.UtcNow;
                        oj.ProgressText = "Superseded by newer live";
                        oj.LastError = "Channel has a newer live broadcast; capture canceled";
                    }
                }
                await db.SaveChangesAsync(ct);
                await EnqueueVodBackfillAsync(db, queue, ch.Id, superseded, ct);
                var existingCapture = (await db.Jobs
                    .Where(j => j.Type == JobType.RecordLiveStream && j.DedupeKey == dedupe)
                    .ToListAsync(ct))
                    .OrderByDescending(j => j.CreatedAtUtc)
                    .FirstOrDefault();
                if (existingCapture is not null)
                {
                    if (existingCapture.Status == JobStatus.Failed || existingCapture.Status == JobStatus.Canceled)
                    {
                        // Keep one durable lifecycle for a continuing livestream.
                        // Re-arm it instead of inserting another failed/canceled
                        // row every tick.
                        existingCapture.Status = JobStatus.RetryWaiting;
                        existingCapture.MaxAttempts = Math.Max(existingCapture.MaxAttempts, 100);
                        existingCapture.NextAttemptAtUtc = DateTimeOffset.UtcNow;
                        existingCapture.CompletedAtUtc = null;
                        existingCapture.ProgressText = "Live detected · retrying capture";
                        await db.SaveChangesAsync(ct);
                    }
                    continue;
                }
                var existing = await db.Videos.FirstOrDefaultAsync(v => v.YouTubeVideoId == liveId, ct);
                Guid videoId;
                if (existing is null)
                {
                    var v = new Video
                    {
                        YouTubeVideoId = liveId,
                        ChannelId = ch.Id,
                        Title = liveTitle ?? $"Live {liveId}",
                        VideoType = VideoType.Live,
                        LiveStatus = liveStatus,
                        ActualLiveStartAtUtc = liveStart,
                        DownloadState = "Pending",
                        ProcessingState = "Discovered",
                    };
                    db.Videos.Add(v);
                    await db.SaveChangesAsync(ct);
                    videoId = v.Id;
                }
                else
                {
                    videoId = existing.Id;
                    // A premiere found via direct probe may still carry its
                    // pre-live flags; refresh them so capture + projection
                    // treat it as the live broadcast it is.
                    if (!Helpers.IsLikelyLive(existing))
                    {
                        existing.LiveStatus = "is_live";
                        existing.ActualLiveStartAtUtc ??= liveStart;
                        existing.UpdatedAtUtc = DateTimeOffset.UtcNow;
                        await db.SaveChangesAsync(ct);
                    }
                }
                await queue.EnqueueAsync(JobType.RecordLiveStream, 100, dedupe, ch.Id, videoId, null, 3, ct);
                logger.LogInformation("Discovered live {LiveId} on channel {Channel}", liveId, ch.Name);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Live check failed for channel {Channel}", ch.Id);
            }
        }
    }

    /// <summary>
    /// Post-live VOD backfill trigger: for videos whose live just ended with
    /// a partial capture (or a failed capture with no media), queue a VOD
    /// availability check. Runs once per video (rows are end-stamped first).
    /// </summary>
    private async Task EnqueueVodBackfillAsync(UWatchTubeDbContext db, IJobQueue queue, Guid channelId, List<Video> endedRows, CancellationToken ct)
    {
        foreach (var v in endedRows)
        {
            ct.ThrowIfCancellationRequested();
            if (!v.IsPartialCapture
                && (v.IsDownloaded || (v.ProcessingState != "Failed" && v.ProcessingState != "CaptureBlocked")))
                continue;
            var dedupe = JobDedupeKeys.FetchLiveVod(v.YouTubeVideoId);
            try
            {
                if (await queue.HasActiveJobAsync(dedupe, ct)) continue;
                await queue.EnqueueAsync(JobType.FetchLiveVod, 20, dedupe, channelId, v.Id, null, 8, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "VOD backfill enqueue failed for video {Video}", v.YouTubeVideoId);
            }
        }
    }

    private async Task HandleRecordLiveAsync(IServiceScope scope, ClaimedJob job, CancellationToken ct)
    {
        scope.ServiceProvider.GetRequiredService<IStorageHealth>().EnsureWritable();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var yt = scope.ServiceProvider.GetRequiredService<IYtDlpService>();
        var ff = scope.ServiceProvider.GetRequiredService<IFfmpegService>();
        var storage = scope.ServiceProvider.GetRequiredService<IStorageService>();
        var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
        if (job.VideoId is null) throw new InvalidOperationException("RecordLive missing videoId.");
        var video = await db.Videos.Include(v => v.Channel).FirstOrDefaultAsync(v => v.Id == job.VideoId, ct) ?? throw new KeyNotFoundException("Video not found.");
        video.DownloadState = "Downloading";
        video.ProcessingState = "RecordingLive";
        video.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        var videoUrl = $"https://www.youtube.com/watch?v={video.YouTubeVideoId}";
        Directory.CreateDirectory(storage.TempRoot);
        var tempPath = Path.Combine(storage.TempRoot, $"{video.YouTubeVideoId}_live_{Guid.NewGuid():N}.mp4");
        string liveModeText = "";
        var progress = new Progress<DownloadProgress>(p =>
        {
            var verb = liveModeText switch
            {
                "FromStart" => "Recording live (from start)",
                "CurrentPoint" => "Recording live (current point)",
                _ => "Recording live",
            };
            _ = queue.HeartbeatAsync(job.JobId, p.Percent, YtDlpService.FormatProgressText(p, verb), CancellationToken.None);
        });
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<JobDispatcher>>();
        try
        {
            var result = await yt.RecordLiveAsync(videoUrl, tempPath, progress, m => { liveModeText = m; }, ct);
            if (!result.Success && !result.PartialCapture)
            {
                if (result.Canceled) throw new OperationCanceledException("Live recording canceled.");
                throw new InvalidOperationException(result.Error ?? "Live recording failed");
            }
            // A recorder that dies early exits 0 with a truncated file and
            // looks like success. Verify against YouTube before closing the
            // lifecycle: if the stream is still live, keep the partial and
            // retry (bounded by MaxAttempts) instead of declaring victory.
            bool streamStillLive = false;
            if (result.Success && !result.Canceled)
            {
                try
                {
                    var verify = await yt.ProbeLiveAsync(videoUrl, ct);
                    streamStillLive = verify.Found && verify.IsLive;
                }
                catch (Exception vex)
                {
                    logger.LogWarning(vex, "Post-record live verify failed for {Video}; accepting capture as final", video.YouTubeVideoId);
                }
            }
            // A partial capture (stream died mid-recording) finalizes exactly
            // like a complete one; the interruption reason is preserved on the
            // video row so the UI shows WHY it is partial. Never throw away
            // recorded media here.
            string? interruptionReason = result.PartialCapture
                ? (result.Error ?? "Live recording interrupted")
                : streamStillLive ? "Recorder exited while the stream was still live; retrying capture" : null;
            var capturePath = result.FilePath ?? tempPath;
            var probe = await ff.ProbeAsync(capturePath, ct);
            if (!probe.Success || probe.DurationSeconds is <= 0)
            {
                try { if (File.Exists(capturePath)) File.Delete(capturePath); } catch { }
                video.DownloadState = "Failed";
                video.ProcessingState = "Failed";
                await db.SaveChangesAsync(ct);
                throw new InvalidOperationException(interruptionReason ?? probe.Error ?? "Recorded file failed validation (ffprobe).");
            }
            // Same iPhone-compatible finalization as normal downloads.
            // Transcode output is faststart-normalized; otherwise remux
            // moov-first so browsers start playback without the file tail.
            string finalTemp = capturePath;
            var mediaInfo = new MediaProbeInfo { VideoCodec = probe.VideoCodec, AudioCodec = probe.AudioCodec };
            if (MediaCompatibility.NeedsTranscode(mediaInfo))
            {
                var transcodeTmp = Path.Combine(storage.TempRoot, $"{video.YouTubeVideoId}_live_{Guid.NewGuid():N}_compat.mp4");
                var tr = await ff.EnsurePlaybackCompatibleAsync(capturePath, transcodeTmp, ct);
                if (tr.Success && tr.OutputPath is not null && File.Exists(tr.OutputPath))
                {
                    try { File.Delete(capturePath); } catch { }
                    finalTemp = tr.OutputPath;
                    probe = await ff.ProbeAsync(finalTemp, ct);
                }
                else
                {
                    logger.LogWarning("Live transcode failed, keeping original: {Err}", tr.Error);
                }
            }
            else if (!FfmpegService.IsFastStart(finalTemp))
            {
                var fsTmp = Path.Combine(storage.TempRoot, $"{video.YouTubeVideoId}_live_{Guid.NewGuid():N}_faststart.mp4");
                var fsr = await ff.RemuxFaststartAsync(finalTemp, fsTmp, ct);
                if (fsr.Success && fsr.OutputPath is not null && File.Exists(fsr.OutputPath))
                {
                    try { File.Delete(capturePath); } catch { }
                    finalTemp = fsr.OutputPath;
                    probe = await ff.ProbeAsync(finalTemp, ct);
                }
                else
                {
                    logger.LogWarning("Live faststart remux failed, keeping original: {Err}", fsr.Error);
                }
            }
            var rel = StoragePaths.VideoRelativePath(video.Channel!.StorageKey, video.YouTubeVideoId, "video.mp4");
            await storage.EnsureVideoDirectoryAsync(video.Channel.StorageKey, video.YouTubeVideoId, ct);
            await storage.MoveTempToFinalAsync(finalTemp, rel, ct);
            if (File.Exists(capturePath)) try { File.Delete(capturePath); } catch { }
            video.RelativeVideoPath = rel;
            video.IsDownloaded = true;
            video.DownloadedAtUtc = DateTimeOffset.UtcNow;
            video.ActualLiveEndAtUtc = DateTimeOffset.UtcNow;
            video.LiveStatus = "was_live";
            video.DownloadState = "Downloaded";
            video.ProcessingState = "ProcessingAssets";
            if (interruptionReason is not null)
            {
                video.IsPartialCapture = true;
                video.CaptureNote = interruptionReason.Length > 1024 ? interruptionReason[..1024] : interruptionReason;
            }
            video.FileSizeBytes = probe.FileSizeBytes ?? (storage.FinalExists(rel) ? new FileInfo(storage.ToAbsolute(rel)).Length : null);
            video.Width = probe.Width; video.Height = probe.Height;
            video.MimeType = "video/mp4";
            if (probe.DurationSeconds is not null) video.DurationSeconds = (long)probe.DurationSeconds.Value;
            video.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            if (streamStillLive)
            {
                // The recorder died while YouTube still has the stream live:
                // keep the finalized partial, leave the lifecycle open, and
                // retry (bounded by MaxAttempts) so capture resumes instead of
                // closing on a truncated file.
                video.LiveStatus = "is_live";
                video.ActualLiveEndAtUtc = null;
                video.ProcessingState = "RecordingLive";
                video.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(ct);
                throw new InvalidOperationException("Recorder exited while the stream was still live; retrying capture.");
            }
            try
            {
                var thumbs = scope.ServiceProvider.GetRequiredService<IThumbnailService>();
                await thumbs.FetchAndStoreAsync(video.Id, job.JobId.ToString(), ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Thumbnail processing failed for live {Video} (recording still succeeded)", video.YouTubeVideoId);
            }
            // Captions run first; duplicate detection is chained after captions
            // reach a terminal state (see HandleProcessCaptionsAsync).
            await queue.EnqueueAsync(JobType.ProcessCaptions, 0, JobDedupeKeys.Captions(video.Id), video.ChannelId, video.Id, null, 3, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            try
            {
                // Truthful terminal state: while the stream is still live this is a
                // capture block (the monitor re-arms the same lifecycle), otherwise a failure.
                // Never mark Failed what we just finalized as downloaded (still-live resume).
                if (video.DownloadState != "Downloaded")
                {
                    video.ProcessingState = Helpers.IsLikelyLive(video) ? "CaptureBlocked" : "Failed";
                    if (video.DownloadState == "Downloading") video.DownloadState = "Failed";
                    video.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    await db.SaveChangesAsync(CancellationToken.None);
                }
            }
            catch { }
            logger.LogWarning(ex, "Live recording failed for video {Video}", video.YouTubeVideoId);
            throw;
        }
        finally
        {
        }
    }

    private async Task HandleRefreshMetadataAsync(IServiceScope scope, ClaimedJob job, CancellationToken ct)
    {
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var yt = scope.ServiceProvider.GetRequiredService<IYouTubeApiClient>();
        if (job.VideoId is null) throw new InvalidOperationException("RefreshMetadata missing videoId.");
        var video = await db.Videos.FirstOrDefaultAsync(v => v.Id == job.VideoId, ct) ?? throw new KeyNotFoundException("Video not found.");
        var details = await yt.GetVideoDetailsAsync(new[] { video.YouTubeVideoId }, ct);
        var d = details.FirstOrDefault();
        if (d is null) return;
        video.Title = d.Title;
        video.Description = d.Description;
        video.ViewCount = d.ViewCount; video.LikeCount = d.LikeCount; video.CommentCount = d.CommentCount;
        video.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    private async Task HandleGenerateThumbnailAsync(IServiceScope scope, ClaimedJob job, CancellationToken ct)
    {
        scope.ServiceProvider.GetRequiredService<IStorageHealth>().EnsureWritable();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<JobDispatcher>>();
        if (job.VideoId is null) throw new InvalidOperationException("GenerateThumbnail missing videoId.");
        // Idempotent repair: FetchAndStore reconciles existing valid files without
        // downloading, fetches when missing/invalid, records Missing permanently
        // (job succeeds) and throws on transient failure (job retries).
        var thumbs = scope.ServiceProvider.GetRequiredService<IThumbnailService>();
        var result = await thumbs.FetchAndStoreAsync(job.VideoId.Value, job.JobId.ToString(), ct);
        if (!result.Success)
        {
            logger.LogWarning("Thumbnail repair for video {Video} recorded {Error}; job succeeds with truthful state",
                job.VideoId, result.Error);
        }
    }

    private async Task HandleCleanupAsync(IServiceScope scope, CancellationToken ct)
    {
        var storage = scope.ServiceProvider.GetRequiredService<IStorageService>();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
        var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<JobDispatcher>>();
        var opts = await settings.GetAsync(ct);
        await storage.CleanupOldTempFilesAsync(TimeSpan.FromHours(24), ct);
        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromDays(opts.JobLogRetentionDays);
        var allLogs = await db.JobLogs.Take(1000).ToListAsync(ct);
        var oldLogs = allLogs.Where(l => l.TimestampUtc < cutoff).Take(1000).ToList();
        if (oldLogs.Count > 0) { db.JobLogs.RemoveRange(oldLogs); await db.SaveChangesAsync(ct); }
        await RequeueStaleDuplicateChecksAsync(db, queue, logger, ct);
        await BackfillMissingCaptionsAsync(db, queue, logger, 20, ct);
        await RequeueOrphanedDownloadsAsync(db, queue, logger, 50, ct);
    }

    /// <summary>
    /// Channel-scoped media retention: delete rows + media older than
    /// MediaRetentionDays from the configured YouTube channel allowlist.
    /// Partial live captures are eligible; currently-live videos and videos
    /// with an active download/live job are skipped. Dry-run only reports.
    /// </summary>
    private async Task HandleCleanupMediaAsync(IServiceScope scope, ClaimedJob job, CancellationToken ct)
    {
        scope.ServiceProvider.GetRequiredService<IStorageHealth>().EnsureWritable();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IStorageService>();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
        var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<JobDispatcher>>();

        var opts = await settings.GetAsync(ct);
        if (opts.MediaRetentionDays <= 0)
        {
            await queue.AppendLogAsync(job.JobId, "Information", "Media retention disabled (MediaRetentionDays=0).", null, ct);
            return;
        }

        var channelIds = new HashSet<string>(
            (opts.MediaRetentionChannelIds ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);
        if (channelIds.Count == 0)
        {
            await queue.AppendLogAsync(job.JobId, "Information", "Media retention has no channel allowlist.", null, ct);
            return;
        }

        var cutoff = DateTimeOffset.UtcNow.AddDays(-opts.MediaRetentionDays);
        var all = await db.Videos.Include(v => v.Channel)
            .Where(v => v.IsDownloaded)
            .ToListAsync(ct);
        var candidates = all
            .Where(v => MediaRetentionPolicy.IsEligible(v, cutoff, channelIds))
            .OrderBy(v => v.DownloadedAtUtc)
            .ToList();

        if (candidates.Count == 0)
        {
            await queue.AppendLogAsync(job.JobId, "Information",
                $"Media retention: no candidates older than {opts.MediaRetentionDays} days.", null, ct);
            return;
        }

        var ids = candidates.Select(v => v.Id).ToList();
        var activeIds = new HashSet<Guid>();
        if (ids.Count > 0)
        {
            var active = await db.Jobs.AsNoTracking()
                .Where(j => j.VideoId != null && ids.Contains(j.VideoId.Value)
                            && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running || j.Status == JobStatus.RetryWaiting))
                .Select(j => j.VideoId!.Value)
                .ToListAsync(ct);
            activeIds = active.ToHashSet();
        }

        long bytes = 0;
        int deleted = 0, skipped = 0, failed = 0;
        foreach (var v in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (activeIds.Contains(v.Id) || MediaRetentionPolicy.IsCurrentlyLive(v))
            {
                skipped++;
                continue;
            }

            var captions = await db.Captions.AsNoTracking()
                .Where(c => c.VideoId == v.Id && c.RelativePath != null)
                .Select(c => c.RelativePath!)
                .ToListAsync(ct);
            var rels = new[] { v.RelativeVideoPath, v.RelativeThumbnailPath }
                .Concat(captions)
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Select(r => r!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            long fileBytes = 0;
            foreach (var rel in rels)
            {
                try
                {
                    var abs = storage.ToAbsolute(rel);
                    if (File.Exists(abs)) fileBytes += new FileInfo(abs).Length;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Media retention could not inspect {Path}", rel);
                }
            }

            if (opts.MediaRetentionDryRun)
            {
                bytes += fileBytes;
                deleted++;
                continue;
            }

            bool videoGone = v.RelativeVideoPath is null;
            bool hadError = false;
            foreach (var rel in rels)
            {
                try
                {
                    var abs = storage.ToAbsolute(rel);
                    if (File.Exists(abs))
                    {
                        File.Delete(abs);
                        if (string.Equals(rel, v.RelativeVideoPath, StringComparison.OrdinalIgnoreCase))
                            videoGone = true;
                    }
                    else if (string.Equals(rel, v.RelativeVideoPath, StringComparison.OrdinalIgnoreCase))
                    {
                        videoGone = true;
                    }
                }
                catch (Exception ex)
                {
                    hadError = true;
                    logger.LogWarning(ex, "Media retention failed to delete {Path}", rel);
                    await queue.AppendLogAsync(job.JobId, "Warning", $"Could not delete {rel}: {ex.Message}", null, ct);
                }
            }

            if (!videoGone || hadError)
            {
                failed++;
                continue;
            }

            try
            {
                var dependents = await db.Videos.Where(x => x.DuplicateOfVideoId == v.Id).ToListAsync(ct);
                foreach (var d in dependents) d.DuplicateOfVideoId = null;
                db.Videos.Remove(v);
                await db.SaveChangesAsync(ct);
                bytes += fileBytes;
                deleted++;
            }
            catch (Exception ex)
            {
                failed++;
                logger.LogError(ex, "Media retention row delete failed for {Video}", v.YouTubeVideoId);
                await queue.AppendLogAsync(job.JobId, "Error", $"Row delete failed for {v.YouTubeVideoId}: {ex.Message}", null, ct);
            }

            if ((deleted + skipped + failed) % 10 == 0)
                await queue.HeartbeatAsync(job.JobId, 0,
                    $"{(opts.MediaRetentionDryRun ? "would delete" : "deleted")} {deleted}, skipped {skipped}, failed {failed}", ct);
        }

        var verb = opts.MediaRetentionDryRun ? "Would delete" : "Deleted";
        var summary = $"Media retention ({opts.MediaRetentionDays}d, {channelIds.Count} channels): {verb} {deleted}, skipped {skipped}, failed {failed}, {bytes / 1024.0 / 1024.0 / 1024.0:F2} GiB.";
        await queue.AppendLogAsync(job.JobId, "Information", summary, null, ct);
        db.SystemEvents.Add(new SystemEvent
        {
            Type = "MediaRetention",
            Level = failed > 0 ? SystemEventLevel.Warning : SystemEventLevel.Info,
            Message = summary,
            CreatedAtUtc = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(ct);
        logger.LogInformation(summary);
    }

    /// <summary>
    /// Periodic duplicate backfill (runs with the 6-hour cleanup): videos that
    /// are downloaded and have usable captions but were never conclusively
    /// checked (stale Unknown from before the pipeline existed, or captions
    /// that arrived after their check) get a DetectDuplicate job. Bounded per
    /// run, stalest first, never duplicates an active job.
    /// </summary>
    private async Task RequeueStaleDuplicateChecksAsync(UWatchTubeDbContext db, IJobQueue queue, ILogger logger, CancellationToken ct)
    {
        // Portable: Sqlite cannot order DateTimeOffset server-side.
        var staleIds = (await db.Videos.AsNoTracking()
            .Where(v => v.IsDownloaded && v.DuplicateState == DuplicateState.Unknown)
            .ToListAsync(ct))
            .OrderBy(v => v.UpdatedAtUtc)
            .Take(50)
            .Select(v => v.Id)
            .ToList();
        int queued = 0;
        foreach (var id in staleIds)
        {
            ct.ThrowIfCancellationRequested();
            if (queued >= 20) break;
            bool usable = await db.Captions.AsNoTracking()
                .AnyAsync(c => c.VideoId == id && c.NormalizedText != null && c.MinHashSignature != null, ct);
            if (!usable) continue;
            var dedupe = JobDedupeKeys.Duplicate(id);
            if (await queue.HasActiveJobAsync(dedupe, ct)) continue;
            var video = await db.Videos.FirstOrDefaultAsync(v => v.Id == id, ct);
            if (video is null) continue;
            await queue.EnqueueAsync(JobType.DetectDuplicate, 0, dedupe, video.ChannelId, video.Id, null, 3, ct);
            queued++;
        }
        if (queued > 0)
            logger.LogInformation("Duplicate backfill queued {Count} stale checks", queued);
    }

    /// <summary>
    /// Orphaned-download safety net: videos stuck in QueuedForDownload or
    /// Downloading with no active download job (lost enqueue, cleared jobs,
    /// crashed worker) get re-enqueued. Only states older than an hour, so
    /// fresh enqueues that simply haven't been claimed yet are untouched.
    /// </summary>
    public static async Task<int> RequeueOrphanedDownloadsAsync(UWatchTubeDbContext db, IJobQueue queue, ILogger logger, int max, CancellationToken ct)
    {
        var floor = DateTimeOffset.UtcNow - TimeSpan.FromHours(1);
        var orphans = (await db.Videos.AsNoTracking()
            .Where(v => !v.IsDownloaded
                && (v.ProcessingState == "QueuedForDownload" || v.ProcessingState == "Downloading"))
            .ToListAsync(ct))
            .Where(v => v.UpdatedAtUtc < floor)
            .OrderBy(v => v.UpdatedAtUtc)
            .Take(max)
            .ToList();
        int queued = 0;
        foreach (var v in orphans)
        {
            ct.ThrowIfCancellationRequested();
            var dedupe = JobDedupeKeys.DownloadVideo(v.Id);
            if (await queue.HasActiveJobAsync(dedupe, ct)) continue;
            await queue.EnqueueAsync(JobType.DownloadVideo, 10, dedupe, v.ChannelId, v.Id, null, 5, ct);
            queued++;
        }
        if (queued > 0)
            logger.LogInformation("Orphaned-download requeue: {Count} videos", queued);
        return queued;
    }
    /// <summary>
    /// Caption backfill: downloaded, non-partial videos with no caption rows
    /// get ProcessCaptions (which now tries every language). Spaced ≥7 days
    /// per video so truly-captionless uploads aren't hammered. Bounded per run.
    /// </summary>
    public static async Task<int> BackfillMissingCaptionsAsync(UWatchTubeDbContext db, IJobQueue queue, ILogger logger, int max, CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromDays(7);
        var captionedIds = new HashSet<Guid>(await db.Captions.AsNoTracking()
            .Select(c => c.VideoId).Distinct().Take(5000).ToListAsync(ct));
        // Portable: Sqlite cannot order/filter DateTimeOffset server-side.
        var candidates = (await db.Videos.AsNoTracking()
            .Where(v => v.IsDownloaded && !v.IsPartialCapture)
            .ToListAsync(ct))
            .Where(v => !captionedIds.Contains(v.Id)
                && (v.LastCaptionAttemptAtUtc == null || v.LastCaptionAttemptAtUtc < cutoff))
            .OrderBy(v => v.LastCaptionAttemptAtUtc ?? DateTimeOffset.MinValue)
            .Take(max)
            .ToList();
        int queued = 0;
        foreach (var v in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var dedupe = JobDedupeKeys.Captions(v.Id);
            if (await queue.HasActiveJobAsync(dedupe, ct)) continue;
            await queue.EnqueueAsync(JobType.ProcessCaptions, 0, dedupe, v.ChannelId, v.Id, null, 3, ct);
            queued++;
        }
        if (queued > 0)
            logger.LogInformation("Caption backfill queued {Count}", queued);
        return queued;
    }

    private async Task HandleStorageAuditAsync(IServiceScope scope, ClaimedJob job, CancellationToken ct)
    {
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
        var storage = scope.ServiceProvider.GetRequiredService<IStorageService>();
        var health = scope.ServiceProvider.GetRequiredService<IStorageHealth>().Refresh(force: true);
        if (!health.IsWritable)
            throw new StorageUnavailableException(health.State, health.Reason, "storage audit requires verified NAS storage");
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<JobDispatcher>>();
        var started = DateTimeOffset.UtcNow;
        var root = storage.MediaRoot;
        var downloaded = await db.Videos.AsNoTracking().CountAsync(v => v.IsDownloaded, ct);
        var refs = await db.Videos.AsNoTracking()
            .Where(v => v.IsDownloaded && v.RelativeVideoPath != null)
            .Select(v => v.RelativeVideoPath!)
            .ToListAsync(ct);
        var refSet = new HashSet<string>(refs, StringComparer.OrdinalIgnoreCase);

        int files = 0, dirs = 0, orphans = 0, invalid = 0, missing = 0, seen = 0;
        const int cap = 50000;
        bool truncated = false;
        if (Directory.Exists(root))
        {
            foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
            {
                _ = dir; dirs++;
                if (dirs >= 5000) break;
            }
            foreach (var abs in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                if (++seen > cap) { truncated = true; break; }
                var rel = Path.GetRelativePath(root, abs).Replace('\\', '/');
                if (rel.Contains("/.temp/") || rel.StartsWith(".temp/", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (rel.Split('/').Any(s => s.StartsWith('.'))) continue;
                files++;
                try
                {
                    var info = new FileInfo(abs);
                    if (!info.Exists || info.Length == 0) invalid++;
                }
                catch { invalid++; }
                if (rel.EndsWith("/video.mp4", StringComparison.OrdinalIgnoreCase) && !refSet.Contains(rel))
                    orphans++;
                if (files % 200 == 0)
                {
                    await queue.HeartbeatAsync(job.JobId, double.NaN,
                        $"Scanned {files} files / {dirs} dirs", ct);
                }
            }
        }
        foreach (var rel in refs)
        {
            ct.ThrowIfCancellationRequested();
            try { if (!File.Exists(storage.ToAbsolute(rel))) missing++; }
            catch { missing++; }
        }

        var summary = new
        {
            jobId = job.JobId,
            startedAtUtc = started,
            completedAtUtc = DateTimeOffset.UtcNow,
            durationMs = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds,
            videosMarkedDownloaded = downloaded,
            filesScanned = files,
            directoriesScanned = dirs,
            orphanedMediaFiles = orphans,
            invalidOrIncompleteFiles = invalid,
            missingReferencedMedia = missing,
            truncated,
            storageState = health.State.ToString(),
        };
        var stateDir = Path.Combine(AppContext.BaseDirectory, "data", "state");
        Directory.CreateDirectory(stateDir);
        var json = System.Text.Json.JsonSerializer.Serialize(summary);
        await File.WriteAllTextAsync(Path.Combine(stateDir, $"storage-audit-{job.JobId}.json"), json, ct);
        db.SystemEvents.Add(new SystemEvent
        {
            Type = "StorageAudit",
            Level = invalid > 0 ? SystemEventLevel.Warning : SystemEventLevel.Info,
            Message = $"Storage audit: {files} files, {orphans} orphans, {missing} missing, {invalid} invalid, {dirs} dirs",
            CreatedAtUtc = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync(ct);
        await queue.HeartbeatAsync(job.JobId, 100, $"Done: {files} files, {missing} missing, {orphans} orphans", ct);
        logger.LogInformation("Storage audit {Job} completed: {Summary}", job.JobId, json);
    }

    private async Task HandleVerifyLibraryAsync(IServiceScope scope, CancellationToken ct)
    {
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IStorageService>();
        var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<JobDispatcher>>();
        var health = scope.ServiceProvider.GetRequiredService<IStorageHealth>().Refresh(force: true);
        if (!health.IsWritable)
        {
            // A disconnected mount is not evidence that media was deleted.
            logger.LogWarning("VerifyLibrary skipped: storage {State} ({Reason})", health.State, health.Reason);
            db.SystemEvents.Add(new SystemEvent
            {
                Type = "VerifyLibrary",
                Level = SystemEventLevel.Warning,
                Message = $"VerifyLibrary skipped: storage {health.State} ({health.Reason}); database flags preserved",
                CreatedAtUtc = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync(ct);
            return;
        }
        var videos = await db.Videos.Take(2000).ToListAsync(ct);
        int mediaMissing = 0, thumbMissing = 0, thumbInvalid = 0, thumbRequeued = 0, captionMismatch = 0;
        foreach (var v in videos)
        {
            ct.ThrowIfCancellationRequested();
            if (v.IsDownloaded && v.RelativeVideoPath != null && !storage.FinalExists(v.RelativeVideoPath))
            {
                mediaMissing++;
                logger.LogWarning("Media missing for video {Video} path {Path}", v.Id, v.RelativeVideoPath);
            }
            bool thumbOk = false;
            if (!string.IsNullOrWhiteSpace(v.RelativeThumbnailPath) && storage.FinalExists(v.RelativeThumbnailPath))
            {
                try
                {
                    var abs = storage.ToAbsolute(v.RelativeThumbnailPath);
                    var info = new FileInfo(abs);
                    thumbOk = info.Exists && info.Length > 0;
                    if (!thumbOk) thumbInvalid++;
                }
                catch { thumbInvalid++; }
            }
            else
            {
                thumbMissing++;
            }
            if (!thumbOk)
            {
                var dedupe = JobDedupeKeys.Thumbnail(v.Id);
                if (!await queue.HasActiveJobAsync(dedupe, ct))
                {
                    await queue.EnqueueAsync(JobType.GenerateThumbnail, 0, dedupe, v.ChannelId, v.Id, null, 3, ct);
                    thumbRequeued++;
                }
            }
        }
        var captions = await db.Captions.AsNoTracking().Take(2000).ToListAsync(ct);
        foreach (var c in captions)
        {
            if (c.RelativePath is null) continue;
            try
            {
                if (!storage.FinalExists(c.RelativePath)) captionMismatch++;
            }
            catch { captionMismatch++; }
        }
        logger.LogInformation(
            "VerifyLibrary: {Videos} videos, media missing {MediaMissing}, thumbnail missing {ThumbMissing}, thumbnail invalid {ThumbInvalid}, thumbnail repairs queued {Requeued}, caption mismatches {CaptionMismatch}",
            videos.Count, mediaMissing, thumbMissing, thumbInvalid, thumbRequeued, captionMismatch);
        db.SystemEvents.Add(new SystemEvent
        {
            Type = "VerifyLibrary",
            Level = SystemEventLevel.Info,
            Message = $"VerifyLibrary: {videos.Count} videos, media missing {mediaMissing}, thumbnail missing {thumbMissing}, invalid {thumbInvalid}, repairs queued {thumbRequeued}, caption mismatches {captionMismatch}",
            CreatedAtUtc = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Decides whether a post-live VOD backfill should stand down: a download
    /// that succeeded within the last 6h without completing the video means
    /// re-enqueueing now would just add to an infinite loop.
    /// </summary>
    public static bool ShouldSkipVodBackfill(bool isDownloaded, bool isPartialCapture,
        DateTimeOffset? lastSucceededDownloadUtc, DateTimeOffset now) =>
        !(isDownloaded && !isPartialCapture)
        && lastSucceededDownloadUtc.HasValue
        && (now - lastSucceededDownloadUtc.Value) < TimeSpan.FromHours(6);

    /// <summary>
    /// Post-live VOD backfill: after a stream ends, if our capture is partial
    /// or missing, check whether YouTube now serves the full VOD (public) and
    /// fetch it. Members-only/private/removed videos complete quietly — the
    /// realtime capture remains the primary strategy for exactly that reason.
    /// </summary>
    private async Task HandleFetchLiveVodAsync(IServiceScope scope, ClaimedJob job, CancellationToken ct)
    {
        scope.ServiceProvider.GetRequiredService<IStorageHealth>().EnsureWritable();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var yt = scope.ServiceProvider.GetRequiredService<IYtDlpService>();
        var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<JobDispatcher>>();
        if (job.VideoId is null) throw new InvalidOperationException("FetchLiveVod missing videoId.");
        var video = await db.Videos.FirstOrDefaultAsync(v => v.Id == job.VideoId, ct)
            ?? throw new KeyNotFoundException("Video not found.");
        if (video.IsDownloaded && !video.IsPartialCapture)
        {
            logger.LogInformation("FetchLiveVod: video {Video} already complete; nothing to do", video.YouTubeVideoId);
            return;
        }
        // Flood guard: a download that succeeded recently but left the video
        // incomplete would otherwise re-enqueue on every monitor tick forever
        // (priority inversion starves real downloads behind the dupes).
        var lastSuccessUtc = (await db.Jobs.AsNoTracking()
            .Where(j => j.VideoId == video.Id && j.Type == JobType.DownloadVideo && j.Status == JobStatus.Succeeded)
            .ToListAsync(ct))
            .Select(j => j.CompletedAtUtc)
            .Where(t => t.HasValue)
            .OrderByDescending(t => t)
            .FirstOrDefault();
        if (JobDispatcher.ShouldSkipVodBackfill(video.IsDownloaded, video.IsPartialCapture, lastSuccessUtc, DateTimeOffset.UtcNow))
        {
            logger.LogInformation("FetchLiveVod: recent successful download for video {Video} did not complete it; backing off",
                video.YouTubeVideoId);
            return;
        }
        var dlDedupe = JobDedupeKeys.DownloadVideo(video.Id);
        if (await queue.HasActiveJobAsync(dlDedupe, ct))
        {
            logger.LogInformation("FetchLiveVod: download already active for video {Video}", video.YouTubeVideoId);
            return;
        }
        var (available, error) = await yt.CheckVodAvailableAsync(video.YouTubeVideoId, ct);
        if (!available)
        {
            if (error is not null && YtDlpService.IsPermanent(error))
            {
                // Members-only, private, or removed: never coming back via VOD.
                // Quiet success — the live capture (if any) stands as final.
                logger.LogInformation("FetchLiveVod: VOD unavailable for video {Video} ({Error}); keeping live capture",
                    video.YouTubeVideoId, error.Length > 200 ? error[..200] : error);
                return;
            }
            throw new InvalidOperationException("VOD not yet available: " + (error ?? "no playable formats"));
        }
        await queue.EnqueueAsync(JobType.DownloadVideo, 10, dlDedupe, video.ChannelId, video.Id, null, 5, ct);
        logger.LogInformation("FetchLiveVod: queued full VOD download for video {Video}", video.YouTubeVideoId);
    }

    /// <summary>
    /// Lossless faststart repair: remuxes one file with moov-first so browsers
    /// start playback without fetching the tail. No re-encode, no quality loss.
    /// </summary>
    private async Task HandleRepairFaststartAsync(IServiceScope scope, ClaimedJob job, CancellationToken ct)
    {
        scope.ServiceProvider.GetRequiredService<IStorageHealth>().EnsureWritable();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var ff = scope.ServiceProvider.GetRequiredService<IFfmpegService>();
        var storage = scope.ServiceProvider.GetRequiredService<IStorageService>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<JobDispatcher>>();
        if (job.VideoId is null) throw new InvalidOperationException("RepairFaststart missing videoId.");
        var video = await db.Videos.Include(v => v.Channel).FirstOrDefaultAsync(v => v.Id == job.VideoId, ct)
            ?? throw new KeyNotFoundException("Video not found.");
        if (string.IsNullOrWhiteSpace(video.RelativeVideoPath) || video.Channel is null)
            throw new InvalidOperationException("Video has no stored media.");
        var abs = storage.ToAbsolute(video.RelativeVideoPath);
        if (!File.Exists(abs)) throw new KeyNotFoundException("Media file not found.");
        if (FfmpegService.IsFastStart(abs))
        {
            logger.LogInformation("RepairFaststart: {Video} already faststart; nothing to do", video.YouTubeVideoId);
            return;
        }
        var tmp = Path.Combine(storage.TempRoot, $"{video.YouTubeVideoId}_faststart_{Guid.NewGuid():N}.mp4");
        storage.EnsureWritable();
        Directory.CreateDirectory(storage.TempRoot);
        var remux = await ff.RemuxFaststartAsync(abs, tmp, ct);
        if (!remux.Success || remux.OutputPath is null || !File.Exists(remux.OutputPath))
            throw new InvalidOperationException(remux.Error ?? "Faststart remux failed.");
        var probe = await ff.ProbeAsync(remux.OutputPath, ct);
        var before = await ff.ProbeAsync(abs, ct);
        if (!probe.Success || probe.DurationSeconds is null || before.DurationSeconds is null
            || Math.Abs(probe.DurationSeconds.Value - before.DurationSeconds.Value) > 5)
        {
            try { File.Delete(remux.OutputPath); } catch { }
            throw new InvalidOperationException("Faststart remux validation failed (duration mismatch).");
        }
        await storage.MoveTempToFinalAsync(remux.OutputPath, video.RelativeVideoPath, ct);
        video.FileSizeBytes = new FileInfo(storage.ToAbsolute(video.RelativeVideoPath)).Length;
        video.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        logger.LogInformation("RepairFaststart: {Video} normalized to faststart", video.YouTubeVideoId);
    }
}

internal static class Helpers
{
    public static bool IsLikelyLive(Domain.Video v)
        => (v.LiveStatus is not null &&
            (v.LiveStatus.Equals("live", StringComparison.OrdinalIgnoreCase) ||
             v.LiveStatus.Equals("is_live", StringComparison.OrdinalIgnoreCase)))
           || (v.ActualLiveStartAtUtc is not null && v.ActualLiveEndAtUtc is null);

    /// <summary>yt-dlp error text that means "this will never download", as
    /// opposed to "not ready yet". Used to stop retry loops on dead videos.</summary>
    public static bool LooksPermanentlyUnavailable(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return false;
        var e = error.ToLowerInvariant();
        return e.Contains("private video") || e.Contains("members-only") || e.Contains("members only")
            || e.Contains("has been removed") || e.Contains("no longer available")
            || e.Contains("does not exist") || e.Contains("not available in your country")
            || e.Contains("copyright") || e.Contains("blocked it");
    }
}

public enum DownloadGateOutcome
{
    Allowed,
    /// <summary>Duration is known and below the minimum: never download.</summary>
    ConfirmedShort,
    /// <summary>Cannot download yet (not aired, replay processing, unavailable).</summary>
    Deferred,
}

/// <summary>Thrown when a download must wait (broadcast not finished, replay
/// not published yet). The job is deferred without consuming an attempt.</summary>
public sealed class DownloadDeferredException : Exception
{
    public TimeSpan RetryAfter { get; }
    public DownloadDeferredException(string message, TimeSpan retryAfter) : base(message) => RetryAfter = retryAfter;
}

/// <summary>
/// Server-side minimum-duration gate for downloads. Zero or unknown duration is
/// resolved through the provider (and yt-dlp for finished broadcasts) before any
/// decision: it is never proof of a short video. Currently scheduled/live
/// broadcasts are deferred, not skipped; only a resolved duration below the
/// minimum is a confirmed skip.
/// </summary>
public static class DownloadDurationGate
{
    public static async Task<(DownloadGateOutcome Outcome, string? Message, TimeSpan? RetryAfter)> CheckAsync(
        UWatchTubeDbContext db, ISettingsService settings, IYouTubeApiClient api, IYtDlpService ytdlp,
        Domain.Video video, ILogger logger, CancellationToken ct)
    {
        var min = (await settings.GetAsync(ct)).MinimumVideoDurationSeconds;
        var now = DateTimeOffset.UtcNow;

        var lifecycle = VideoLifecyclePolicy.Classify(new VideoLifecycleInputs(
            video.LiveStatus, video.ScheduledStartAtUtc, video.ActualLiveStartAtUtc,
            video.ActualLiveEndAtUtc, video.DurationSeconds, video.Availability, video.IsDownloaded), now);

        // Preserve the active-live exemption: the minimum duration never blocks
        // a currently-airing stream (recording/manual download decide separately).
        if (lifecycle == VideoLifecycle.Live)
            return (DownloadGateOutcome.Allowed, null, null);
        // An announced-but-unstarted broadcast has no media to fetch yet.
        if (lifecycle == VideoLifecycle.Scheduled)
        {
            var pendingDelay = VideoLifecyclePolicy.RefreshBackoff(DownloadEligibility.DeferredScheduled, 1);
            return (DownloadGateOutcome.Deferred,
                VideoLifecyclePolicy.Describe(DownloadEligibility.DeferredScheduled, lifecycle, video.DurationSeconds, min),
                pendingDelay);
        }

        // Unresolved duration: ask the provider first.
        if (video.DurationSeconds is null or <= 0)
        {
            try
            {
                var det = (await api.GetVideoDetailsAsync(new[] { video.YouTubeVideoId }, ct)).FirstOrDefault();
                if (det is not null)
                {
                    if (det.DurationSeconds is > 0) video.DurationSeconds = det.DurationSeconds;
                    if (!string.IsNullOrWhiteSpace(det.LiveStatus)) video.LiveStatus = det.LiveStatus;
                    if (det.ScheduledStartAtUtc is not null) video.ScheduledStartAtUtc = det.ScheduledStartAtUtc;
                    if (det.ActualStartAtUtc is not null) video.ActualLiveStartAtUtc = det.ActualStartAtUtc;
                    if (det.ActualEndAtUtc is not null) video.ActualLiveEndAtUtc = det.ActualEndAtUtc;
                    if (!string.IsNullOrWhiteSpace(det.Availability)) video.Availability = det.Availability;
                    video.MetadataRefreshedAtUtc = now;
                    video.UpdatedAtUtc = now;
                    await db.SaveChangesAsync(ct);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Duration lookup failed for video {Video}", video.YouTubeVideoId);
            }

            lifecycle = VideoLifecyclePolicy.Classify(new VideoLifecycleInputs(
                video.LiveStatus, video.ScheduledStartAtUtc, video.ActualLiveStartAtUtc,
                video.ActualLiveEndAtUtc, video.DurationSeconds, video.Availability, video.IsDownloaded), now);
        }

        // Finished broadcast with no duration: yt-dlp knows the replay length.
        if (lifecycle == VideoLifecycle.ReplayPending && video.DurationSeconds is null or <= 0)
        {
            try
            {
                var probe = await ytdlp.ProbeAsync($"https://www.youtube.com/watch?v={video.YouTubeVideoId}", ct);
                if (probe.DurationSeconds is > 0)
                {
                    video.DurationSeconds = probe.DurationSeconds;
                    if (!string.IsNullOrWhiteSpace(probe.LiveStatus)) video.LiveStatus = probe.LiveStatus;
                    if (!string.IsNullOrWhiteSpace(probe.Availability)) video.Availability = probe.Availability;
                    video.MetadataRefreshedAtUtc = now;
                    video.UpdatedAtUtc = now;
                    await db.SaveChangesAsync(ct);
                    lifecycle = VideoLifecyclePolicy.Classify(new VideoLifecycleInputs(
                        video.LiveStatus, video.ScheduledStartAtUtc, video.ActualLiveStartAtUtc,
                        video.ActualLiveEndAtUtc, video.DurationSeconds, video.Availability, video.IsDownloaded), now);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "yt-dlp duration fallback failed for {Video}", video.YouTubeVideoId);
            }
        }

        var outcome = VideoLifecyclePolicy.Evaluate(lifecycle, video.DurationSeconds, min, video.IsDownloaded);
        var description = VideoLifecyclePolicy.Describe(outcome, lifecycle, video.DurationSeconds, min);

        switch (outcome)
        {
            case DownloadEligibility.Eligible:
            case DownloadEligibility.AlreadyDownloaded:
                return (DownloadGateOutcome.Allowed, null, null);

            case DownloadEligibility.ConfirmedShort:
                logger.LogInformation("Download skipped for video {Video}: {Message}", video.YouTubeVideoId, description);
                video.ProcessingState = "Discovered";
                video.DownloadState = "Pending";
                video.NextMetadataRefreshAtUtc = null;
                video.UpdatedAtUtc = now;
                await db.SaveChangesAsync(ct);
                return (DownloadGateOutcome.ConfirmedShort, description, null);

            default:
            {
                video.MetadataRefreshAttempts++;
                var delay = VideoLifecyclePolicy.RefreshBackoff(outcome, video.MetadataRefreshAttempts);
                if (delay <= TimeSpan.Zero) delay = TimeSpan.FromMinutes(10);
                if (video.MetadataRefreshAttempts > VideoLifecyclePolicy.MaxRefreshAttempts)
                {
                    video.NextMetadataRefreshAtUtc = null;
                    logger.LogInformation("Download giving up on {Video} after {Attempts} attempts: {Message}",
                        video.YouTubeVideoId, video.MetadataRefreshAttempts, description);
                    return (DownloadGateOutcome.ConfirmedShort, description, null);
                }
                video.ProcessingState = "Discovered";
                video.DownloadState = "Pending";
                video.NextMetadataRefreshAtUtc = now + delay;
                video.UpdatedAtUtc = now;
                await db.SaveChangesAsync(ct);
                logger.LogInformation("Download deferred for video {Video}: {Message} (retry in {Delay})",
                    video.YouTubeVideoId, description, delay);
                return (DownloadGateOutcome.Deferred, description, delay);
            }
        }
    }
}
