using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using UWatchTube.Api.Dtos;
using UWatchTube.Application;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.Api.Controllers;

[ApiController]
[Route("api/v1/channels")]
public sealed class ChannelsController : ControllerBase
{
    private readonly UWatchTubeDbContext _db;
    private readonly IYouTubeApiClient _yt;
    private readonly IJobQueue _jobs;
    private readonly IStorageService _storage;
    private readonly ISettingsService _settings;
    private readonly LiveCaptureProjector _live;
    private readonly ILogger<ChannelsController> _logger;

    public ChannelsController(UWatchTubeDbContext db, IYouTubeApiClient yt, IJobQueue jobs, IStorageService storage, ISettingsService settings, LiveCaptureProjector live, ILogger<ChannelsController> logger)
    {
        _db = db; _yt = yt; _jobs = jobs; _storage = storage; _settings = settings; _live = live; _logger = logger;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ChannelDto>>> List([FromQuery] bool includeUnsubscribed = false, CancellationToken ct = default)
    {
        try
        {
            var query = _db.Channels.AsNoTracking().OrderBy(c => c.Name);
            var channels = includeUnsubscribed ? await query.ToListAsync(ct) : await query.Where(c => c.IsSubscribed).ToListAsync(ct);
            var liveRows = await _live.ForChannelsAsync(channels, ct);
            var result = new List<ChannelDto>(channels.Count);
            foreach (var c in channels)
                result.Add(await ToDtoAsync(c, liveRows.GetValueOrDefault(c.Id), ct));
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "List channels failed");
            throw;
        }
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<ChannelDto>> Get(Guid id, CancellationToken ct)
    {
        var c = await _db.Channels.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (c is null) throw new KeyNotFoundException($"Channel {id} not found.");
        var liveRow = (await _live.ForChannelsAsync(new[] { c }, ct)).GetValueOrDefault(c.Id);
        return Ok(await ToDtoAsync(c, liveRow, ct));
    }

    [HttpPost]
    public async Task<ActionResult<ChannelDto>> Create([FromBody] CreateChannelRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        if (string.IsNullOrWhiteSpace(req.Input))
            throw new ArgumentException("Input (channel ID, handle, or URL) is required.");
        try
        {
            var info = await _yt.GetChannelAsync(req.Input.Trim(), ct);
            var existing = await _db.Channels.FirstOrDefaultAsync(c => c.YouTubeChannelId == info.YouTubeChannelId, ct);
            if (existing is not null)
                throw new InvalidOperationException($"Channel already subscribed: {existing.Name}");
            var channel = new Channel
            {
                YouTubeChannelId = info.YouTubeChannelId,
                Handle = info.Handle,
                Name = info.Name,
                Description = info.Description,
                ThumbnailUrl = info.ThumbnailUrl,
                UploadsPlaylistId = info.UploadsPlaylistId,
                StorageKey = YouTubeChannelResolver.StorageKeyFor(info.YouTubeChannelId),
                MonitorUploads = req.MonitorUploads ?? true,
                MonitorLive = req.MonitorLive ?? true,
                IsSubscribed = true,
            };
            _db.Channels.Add(channel);
            await _db.SaveChangesAsync(ct);
            await _storage.EnsureChannelDirectoryAsync(channel.StorageKey, ct);
            _logger.LogInformation("Added channel {Id} {Name}", channel.YouTubeChannelId, channel.Name);
            // Establish baseline scan.
            await _jobs.EnqueueAsync(JobType.ScanChannel, 10, JobDedupeKeys.ScanChannel(channel.Id), channel.Id, null, null, 3, ct);
            if (req.DownloadLatestNow == true)
            {
                // Best effort: persist the newest upload now and queue its
                // download. Idempotent via the video-exists check plus the
                // active-job dedupe key. Failures never fail channel creation;
                // the baseline scan will pick the video up instead.
                try
                {
                    await DownloadLatestNowAsync(channel, ct);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "DownloadLatestNow failed for channel {Id}; baseline scan will cover it", channel.Id);
                }
            }
            var dto = await ToDtoAsync(channel, null, ct);
            return CreatedAtAction(nameof(Get), new { id = channel.Id }, dto);
        }
        catch (Exception ex) when (ex is not KeyNotFoundException && ex is not ArgumentException && ex is not InvalidOperationException)
        {
            _logger.LogError(ex, "Create channel failed for {Input}", req.Input);
            throw;
        }
    }

    [HttpPut("{id:guid}")]
    public async Task<ActionResult<ChannelDto>> Update(Guid id, [FromBody] UpdateChannelRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var c = await _db.Channels.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (c is null) throw new KeyNotFoundException($"Channel {id} not found.");
        if (req.Name is not null) c.Name = req.Name;
        if (req.Handle is not null) c.Handle = req.Handle;
        if (req.Description is not null) c.Description = req.Description;
        if (req.IsEnabled.HasValue) c.IsEnabled = req.IsEnabled.Value;
        if (req.MonitorUploads.HasValue) c.MonitorUploads = req.MonitorUploads.Value;
        if (req.MonitorLive.HasValue) c.MonitorLive = req.MonitorLive.Value;
        if (req.IsSubscribed.HasValue) c.IsSubscribed = req.IsSubscribed.Value;
        c.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Updated channel {Id}", id);
        var liveRow = (await _live.ForChannelsAsync(new[] { c }, ct)).GetValueOrDefault(c.Id);
        return Ok(await ToDtoAsync(c, liveRow, ct));
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromQuery] bool deleteMedia = false, CancellationToken ct = default)
    {
        var c = await _db.Channels.Include(x => x.Videos).FirstOrDefaultAsync(x => x.Id == id, ct);
        if (c is null) throw new KeyNotFoundException($"Channel {id} not found.");
        if (c.Videos.Count > 0 && !deleteMedia)
        {
            // Unsubscribe: stop monitoring and drop from active subscriptions,
            // but preserve downloaded videos and all channel metadata they need.
            c.IsSubscribed = false;
            c.IsEnabled = false;
            c.MonitorUploads = false;
            c.MonitorLive = false;
            c.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Channel {Id} unsubscribed; {Count} videos preserved", id, c.Videos.Count);
            return Ok(new { message = "Unsubscribed. Downloaded videos and channel metadata are preserved. Pass deleteMedia=true to fully remove.", disabled = true });
        }
        if (deleteMedia)
        {
            try
            {
                var dir = Path.Combine(_storage.MediaRoot, c.StorageKey);
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete media for channel {Id}", id);
            }
            // Remove videos + captions + progress first.
            var vids = await _db.Videos.Where(v => v.ChannelId == id).ToListAsync(ct);
            _db.Videos.RemoveRange(vids);
            await _db.SaveChangesAsync(ct);
        }
        _db.Channels.Remove(c);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Deleted channel {Id}", id);
        return NoContent();
    }

    [HttpPost("{id:guid}/scan")]
    public async Task<ActionResult<object>> ScanNow(Guid id, CancellationToken ct)
    {
        var exists = await _db.Channels.AnyAsync(c => c.Id == id, ct);
        if (!exists) throw new KeyNotFoundException($"Channel {id} not found.");
        var jobId = await _jobs.EnqueueAsync(JobType.ScanChannel, 50, null, id, null, null, 3, ct);
        return Accepted(new { jobId });
    }

    [HttpPost("scan-all")]
    public async Task<ActionResult<object>> ScanAll(CancellationToken ct)
    {
        var jobId = await _jobs.EnqueueAsync(JobType.ScanAllChannels, 50, null, null, null, null, 3, ct);
        return Accepted(new { jobId });
    }

    [HttpPost("{id:guid}/backfill")]
    public async Task<ActionResult<object>> Backfill(Guid id, [FromBody] BackfillRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        if (req.Count < 1 || req.Count > 100) throw new ArgumentException("Count must be 1-100.");
        var channel = await _db.Channels.FirstOrDefaultAsync(c => c.Id == id, ct) ?? throw new KeyNotFoundException("Channel not found.");
        var minDuration = (await _settings.GetAsync(ct)).MinimumVideoDurationSeconds;
        var candidates = await _db.Videos.Where(v => v.ChannelId == id && !v.IsDownloaded).OrderByDescending(v => v.PublishedAtUtc).Take(req.Count).ToListAsync(ct);
        int queued = 0;
        foreach (var v in candidates)
        {
            // Minimum-duration policy: skip known-short videos (unknown
            // duration is resolved by the worker; live videos are exempt).
            if (v.DurationSeconds.HasValue
                && !DurationPolicy.IsDownloadEligible(v.DurationSeconds, minDuration, LiveCaptureProjector.IsLive(v)))
            {
                _logger.LogInformation("Backfill skipping short video {Video}", v.Id);
                continue;
            }
            await _jobs.EnqueueAsync(JobType.DownloadVideo, 10, JobDedupeKeys.DownloadVideo(v.Id), id, v.Id, null, 5, ct);
            queued++;
        }
        _logger.LogInformation("Backfill {Count} requested for channel {Id} ({Found} queued)", req.Count, id, queued);
        return Accepted(new { queued });
    }

    private async Task DownloadLatestNowAsync(Channel channel, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(channel.UploadsPlaylistId))
        {
            _logger.LogInformation("DownloadLatestNow skipped for channel {Id}: no uploads playlist", channel.Id);
            return;
        }
        var recent = await _yt.GetRecentUploadsAsync(channel.UploadsPlaylistId, 5, ct);
        var newest = recent.OrderByDescending(v => v.PublishedAtUtc ?? DateTimeOffset.MinValue).FirstOrDefault();
        if (newest is null)
        {
            _logger.LogInformation("DownloadLatestNow found no uploads for channel {Id}", channel.Id);
            return;
        }
        var video = await _db.Videos.FirstOrDefaultAsync(v => v.YouTubeVideoId == newest.YouTubeVideoId, ct);
        if (video is null)
        {
            string title = newest.Title ?? newest.YouTubeVideoId;
            DateTimeOffset? published = newest.PublishedAtUtc;
            long? durationSeconds = null;
            string? liveStatus = null;
            try
            {
                var details = await _yt.GetVideoDetailsAsync(new[] { newest.YouTubeVideoId }, ct);
                var det = details.FirstOrDefault();
                if (det is not null)
                {
                    title = det.Title;
                    published = det.PublishedAtUtc ?? published;
                    durationSeconds = det.DurationSeconds;
                    liveStatus = det.LiveStatus;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "DownloadLatestNow details lookup failed for {Video}; using playlist metadata", newest.YouTubeVideoId);
            }
            video = new Video
            {
                YouTubeVideoId = newest.YouTubeVideoId,
                ChannelId = channel.Id,
                Title = title,
                PublishedAtUtc = published,
                DurationSeconds = durationSeconds,
                LiveStatus = liveStatus,
                ProcessingState = "QueuedForDownload",
            };
            _db.Videos.Add(video);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("DownloadLatestNow persisted video {Video} for channel {Channel}", video.YouTubeVideoId, channel.Name);
        }
        // Minimum-duration policy: a known-short video is discovered but not
        // downloaded (unknown duration is resolved by the worker; live exempt).
        var minDuration = (await _settings.GetAsync(ct)).MinimumVideoDurationSeconds;
        if (video.DurationSeconds.HasValue
            && !DurationPolicy.IsDownloadEligible(video.DurationSeconds, minDuration, LiveCaptureProjector.IsLive(video)))
        {
            var msg = DurationPolicy.SkipMessage(video.DurationSeconds.Value, minDuration);
            _logger.LogInformation("DownloadLatestNow skipping video {Video}: {Message}", video.Id, msg);
            if (video.ProcessingState == "QueuedForDownload")
            {
                video.ProcessingState = "Discovered";
                await _db.SaveChangesAsync(ct);
            }
            return;
        }
        var dedupe = JobDedupeKeys.DownloadVideo(video.Id);
        if (await _jobs.HasActiveJobAsync(dedupe, ct))
        {
            _logger.LogInformation("DownloadLatestNow already queued/running for video {Video}", video.Id);
            return;
        }
        await _jobs.EnqueueAsync(JobType.DownloadVideo, 10, dedupe, channel.Id, video.Id, null, 5, ct);
        _logger.LogInformation("DownloadLatestNow queued download for video {Video}", video.Id);
    }

    private async Task<ChannelDto> ToDtoAsync(Channel c, ChannelLiveRow? live, CancellationToken ct)
    {
        var downloaded = await _db.Videos.CountAsync(v => v.ChannelId == c.Id && v.IsDownloaded, ct);
        var dups = await _db.Videos.CountAsync(v => v.ChannelId == c.Id && v.IsDuplicate, ct);
        // Unwatched = downloaded, not completed, not duplicate by default,
        // passing the minimum-duration policy (matches Library semantics).
        var minDuration = (await _settings.GetAsync(ct)).MinimumVideoDurationSeconds;
        int unwatched;
        if (minDuration <= 0)
        {
            // Compute via two translatable queries to avoid GroupJoin translation issues on Sqlite/SqlServer.
            var candidateIds = await _db.Videos.Where(v => v.ChannelId == c.Id && v.IsDownloaded && !v.IsDuplicate).Select(v => v.Id).ToListAsync(ct);
            unwatched = candidateIds.Count == 0 ? 0
                : candidateIds.Count - await _db.PlaybackProgress.CountAsync(p => candidateIds.Contains(p.VideoId) && p.IsCompleted, ct);
        }
        else
        {
            var cands = await _db.Videos.AsNoTracking()
                .Where(v => v.ChannelId == c.Id && v.IsDownloaded && !v.IsDuplicate)
                .ToListAsync(ct);
            var completedSet = new HashSet<Guid>(await _db.PlaybackProgress.AsNoTracking()
                .Where(p => p.IsCompleted).Select(p => p.VideoId).ToListAsync(ct));
            unwatched = cands.Count(v => !completedSet.Contains(v.Id)
                && DurationPolicy.IsListEligible(v.DurationSeconds, minDuration, LiveCaptureProjector.IsLive(v), v.IsPartialCapture));
        }
        var liveVideo = live?.Video;
        var info = live?.Info;
        return new ChannelDto(c.Id, c.YouTubeChannelId, c.Handle, c.Name, c.Description, c.ThumbnailUrl,
            c.UploadsPlaylistId, c.StorageKey, c.IsEnabled, c.MonitorUploads, c.MonitorLive, c.IsSubscribed,
            c.AddedAtUtc, c.UpdatedAtUtc, c.LastScanAtUtc, c.LastSuccessfulScanAtUtc, c.LastLiveCheckAtUtc,
            c.LastKnownVideoPublishedAtUtc, c.LastError, downloaded, dups, unwatched,
            info?.IsCurrentlyLive ?? false, liveVideo?.Id, liveVideo?.YouTubeVideoId, liveVideo?.Title,
            liveVideo is null ? null : $"/api/v1/videos/{liveVideo.Id}/thumbnail",
            info?.CaptureState, info?.CaptureMode, info?.IsActuallyRecording ?? false,
            info?.RecordingBytes, info?.RecordingStartedAtUtc, info?.RecordingHeartbeatAtUtc,
            info?.CaptureError, info?.NextCaptureRetryAtUtc, info?.CaptureAttemptCount);
    }
}
