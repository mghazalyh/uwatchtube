using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using UWatchTube.Api.Dtos;
using UWatchTube.Application;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.Api.Controllers;

[ApiController]
[Route("api/v1/videos")]
public sealed class VideosController : ControllerBase
{
    private readonly UWatchTubeDbContext _db;
    private readonly IStorageService _storage;
    private readonly ISettingsService _settings;
    private readonly IJobQueue _jobs;
    private readonly IYouTubeApiClient _yt;
    private readonly LiveCaptureProjector _live;
    private readonly IStorageHealth _storageHealth;
    private readonly ILogger<VideosController> _logger;

    public VideosController(UWatchTubeDbContext db, IStorageService storage, ISettingsService settings, IJobQueue jobs, IYouTubeApiClient yt, LiveCaptureProjector live, IStorageHealth storageHealth, ILogger<VideosController> logger)
    {
        _db = db; _storage = storage; _settings = settings; _jobs = jobs; _yt = yt; _live = live; _storageHealth = storageHealth; _logger = logger;
    }

    [HttpGet]
    public async Task<ActionResult<PagedResult<VideoListDto>>> List(
        [FromQuery] int page = 1, [FromQuery] int pageSize = 30,
        [FromQuery] Guid? channelId = null, [FromQuery] string? search = null,
        [FromQuery] DateTimeOffset? publishedFrom = null, [FromQuery] DateTimeOffset? publishedTo = null,
        [FromQuery] DateTimeOffset? downloadedFrom = null, [FromQuery] DateTimeOffset? downloadedTo = null,
        [FromQuery] string? watched = null, [FromQuery] string? duplicateState = null,
        [FromQuery] string? videoType = null, [FromQuery] bool? hasCaptions = null,
        [FromQuery] long? minimumViews = null, [FromQuery] long? minimumLikes = null,
        [FromQuery] long? maximumViews = null, [FromQuery] long? maximumLikes = null,
        [FromQuery] string sort = "publishedAt", [FromQuery] string direction = "desc",
        [FromQuery] bool includeDuplicates = false,
        CancellationToken ct = default)
    {
        try
        {
            page = Math.Clamp(page, 1, 1000);
            pageSize = Math.Clamp(pageSize, 1, 100);
            // Portable: fetch with includes then filter/sort in memory so behavior is identical
            // on SqlServer and Sqlite (Sqlite cannot translate DateTimeOffset aggregates/orderings).
            var all = await _db.Videos.Include(v => v.Channel).Include(v => v.DuplicateOfVideo).Include(v => v.PlaybackProgress).AsNoTracking().Take(5000).ToListAsync(ct);
            IEnumerable<Video> filtered = all;
            if (channelId.HasValue) filtered = filtered.Where(v => v.ChannelId == channelId.Value);
            if (!string.IsNullOrWhiteSpace(search))
            {
                var s = search.Trim().ToLowerInvariant();
                filtered = filtered.Where(v => (v.Title != null && v.Title.ToLowerInvariant().Contains(s)) || (v.Description != null && v.Description.ToLowerInvariant().Contains(s)));
            }
            if (publishedFrom.HasValue) filtered = filtered.Where(v => v.PublishedAtUtc >= publishedFrom.Value);
            if (publishedTo.HasValue) filtered = filtered.Where(v => v.PublishedAtUtc <= publishedTo.Value);
            if (downloadedFrom.HasValue) filtered = filtered.Where(v => v.DownloadedAtUtc >= downloadedFrom.Value);
            if (downloadedTo.HasValue) filtered = filtered.Where(v => v.DownloadedAtUtc <= downloadedTo.Value);
            // Watched states: Library is unwatched-only by default. Explicit
            // "watched"/"true" selects History (watched only), "all" disables.
            var watchedMode = (watched ?? "unwatched").Trim().ToLowerInvariant();
            bool watchedOnly = watchedMode is "watched" or "true" or "1";
            bool unwatchedOnly = !watchedOnly && watchedMode is not "all";
            if (watchedOnly)
                filtered = filtered.Where(v => v.PlaybackProgress != null && v.PlaybackProgress.IsCompleted);
            else if (unwatchedOnly)
                filtered = filtered.Where(v => v.PlaybackProgress == null || !v.PlaybackProgress.IsCompleted);
            // Minimum-duration policy (server-side): hide known-short videos.
            // Unknown duration is not short; currently-live videos are exempt.
            var minDuration = (await _settings.GetAsync(ct)).MinimumVideoDurationSeconds;
            if (minDuration > 0)
                filtered = filtered.Where(v => DurationPolicy.IsListEligible(v.DurationSeconds, minDuration, LiveCaptureProjector.IsLive(v), v.IsPartialCapture));
            if (!string.IsNullOrWhiteSpace(duplicateState) && Enum.TryParse<DuplicateState>(duplicateState, true, out var ds))
                filtered = filtered.Where(v => v.DuplicateState == ds);
            else if (!includeDuplicates)
            {
                if (unwatchedOnly)
                    filtered = filtered.Where(v => !v.IsDuplicate);
            }
            if (!string.IsNullOrWhiteSpace(videoType) && Enum.TryParse<VideoType>(videoType, true, out var vt))
                filtered = filtered.Where(v => v.VideoType == vt);
            if (hasCaptions.HasValue) filtered = filtered.Where(v => v.HasCaptions == hasCaptions.Value);
            if (minimumViews.HasValue) filtered = filtered.Where(v => (v.ViewCount ?? 0) >= minimumViews.Value);
            if (maximumViews.HasValue) filtered = filtered.Where(v => (v.ViewCount ?? 0) <= maximumViews.Value);
            if (minimumLikes.HasValue) filtered = filtered.Where(v => (v.LikeCount ?? 0) >= minimumLikes.Value);
            if (maximumLikes.HasValue) filtered = filtered.Where(v => (v.LikeCount ?? 0) <= maximumLikes.Value);

            bool asc = direction.Equals("asc", StringComparison.OrdinalIgnoreCase);
            static DateTimeOffset WatchedAt(Video v)
                => v.PlaybackProgress?.CompletedAtUtc ?? v.PlaybackProgress?.LastPlayedAtUtc ?? v.PlaybackProgress?.UpdatedAtUtc ?? DateTimeOffset.MinValue;
            filtered = (sort.ToLowerInvariant()) switch
            {
                "title" => asc ? filtered.OrderBy(v => v.Title) : filtered.OrderByDescending(v => v.Title),
                "duration" => asc ? filtered.OrderBy(v => v.DurationSeconds) : filtered.OrderByDescending(v => v.DurationSeconds),
                "views" => asc ? filtered.OrderBy(v => v.ViewCount) : filtered.OrderByDescending(v => v.ViewCount),
                "likes" => asc ? filtered.OrderBy(v => v.LikeCount) : filtered.OrderByDescending(v => v.LikeCount),
                "downloadedat" => asc ? filtered.OrderBy(v => v.DownloadedAtUtc) : filtered.OrderByDescending(v => v.DownloadedAtUtc),
                "watchprogress" => asc ? filtered.OrderBy(v => v.PlaybackProgress?.Percentage ?? 0) : filtered.OrderByDescending(v => v.PlaybackProgress?.Percentage ?? 0),
                "watched" => asc ? filtered.OrderBy(WatchedAt) : filtered.OrderByDescending(WatchedAt),
                _ => asc ? filtered.OrderBy(v => v.PublishedAtUtc) : filtered.OrderByDescending(v => v.PublishedAtUtc),
            };

            var list = filtered.ToList();
            var total = (long)list.Count;
            var items = list.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            var dtos = await ToListDtosAsync(items, ct);
            return Ok(new PagedResult<VideoListDto>(dtos, page, pageSize, total));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Video list failed");
            throw;
        }
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<VideoDetailDto>> Get(Guid id, CancellationToken ct)
    {
        var v = await _db.Videos.Include(x => x.Channel).Include(x => x.DuplicateOfVideo).Include(x => x.PlaybackProgress).AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (v is null) throw new KeyNotFoundException($"Video {id} not found.");
        var caps = await _db.Captions.AsNoTracking().Where(c => c.VideoId == id).ToListAsync(ct);
        var capDtos = caps.Select(c => new CaptionDto(c.Id, c.Language, c.Kind.ToString(), $"/api/v1/videos/{id}/captions/{c.Id}")).ToList();
        PlaybackDto? prog = v.PlaybackProgress is null ? null : new PlaybackDto(v.PlaybackProgress.PositionSeconds, v.PlaybackProgress.DurationSeconds, v.PlaybackProgress.Percentage, v.PlaybackProgress.IsCompleted, v.PlaybackProgress.UpdatedAtUtc);
        var segs = await _db.AdSegments.AsNoTracking().Where(s => s.VideoId == id)
            .OrderBy(s => s.StartSeconds)
            .Select(s => new AdSegmentDto(s.StartSeconds, s.EndSeconds, s.Kind, s.Confidence))
            .ToListAsync(ct);
        var row = await ToListDtosAsync(new[] { v }, ct);
        var detail = row[0];
        if (v.IsDownloaded && detail.MediaAvailable && !string.IsNullOrWhiteSpace(v.RelativeVideoPath))
        {
            try
            {
                if (!System.IO.File.Exists(_storage.ToAbsolute(v.RelativeVideoPath)))
                    detail = detail with { MediaAvailable = false, MediaAvailabilityReason = "file_missing" };
            }
            catch { }
        }
        return Ok(new VideoDetailDto(detail, v.RelativeVideoPath, capDtos, prog, segs));
    }

    [HttpGet("{id:guid}/stream")]
    [HttpHead("{id:guid}/stream")]
    public async Task<IActionResult> Stream(Guid id, CancellationToken ct)
    {
        var v = await _db.Videos.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (v is null) throw new KeyNotFoundException($"Video {id} not found.");
        if (string.IsNullOrWhiteSpace(v.RelativeVideoPath))
            return NotFound(new ApiError("video_not_downloaded", "Video has not been downloaded yet.", null, HttpContext.TraceIdentifier));
        string abs;
        try { abs = _storage.ToAbsolute(v.RelativeVideoPath); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Path traversal for video {Id}", id);
            return BadRequest(new ApiError("invalid_path", "Stored path is invalid.", null, HttpContext.TraceIdentifier));
        }

        var health = _storageHealth.Refresh();
        if (v.IsDownloaded && !health.CanRead)
        {
            // Temporary storage outage must not look like a deleted file.
            _storageHealth.RequestRecovery(health.Reason);
            Response.Headers.RetryAfter = "30";
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ApiError(
                "storage_unavailable",
                "Media storage is temporarily unavailable. The server is reconnecting automatically.",
                new { reason = health.Reason, retryAfterSeconds = 30 },
                HttpContext.TraceIdentifier));
        }

        FileStream stream;
        try
        {
            stream = new FileStream(abs, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            _logger.LogWarning("Media file missing for video {Id} path {Path}", id, v.RelativeVideoPath);
            return NotFound(new ApiError("video_file_missing", "The database record exists but the media file could not be found.",
                new { reason = "media_file_missing" }, HttpContext.TraceIdentifier));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Mount dropped between the health check and the open.
            _storageHealth.RequestRecovery("stream_open_failed");
            Response.Headers.RetryAfter = "30";
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ApiError(
                "storage_unavailable",
                "Media storage became unavailable while opening the file.",
                new { reason = "nas_unavailable", retryAfterSeconds = 30 },
                HttpContext.TraceIdentifier));
        }

        var contentType = v.MimeType ?? "video/mp4";
        Response.Headers.AcceptRanges = "bytes";
        var lastModified = DateTimeOffset.UtcNow;
        try { lastModified = System.IO.File.GetLastWriteTimeUtc(abs); } catch { }
        // Range processing streams without loading the file into RAM.
        return File(stream, contentType, fileDownloadName: null, enableRangeProcessing: true,
            lastModified: lastModified, entityTag: null);
    }

    [HttpGet("{id:guid}/thumbnail")]
    public async Task<IActionResult> Thumbnail(Guid id, CancellationToken ct)
    {
        var v = await _db.Videos.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (v is null) throw new KeyNotFoundException($"Video {id} not found.");
        if (!string.IsNullOrWhiteSpace(v.RelativeThumbnailPath))
        {
            var health = _storageHealth.Refresh();
            if (!health.CanRead)
            {
                _storageHealth.RequestRecovery(health.Reason);
                Response.Headers.RetryAfter = "30";
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new ApiError(
                    "storage_unavailable",
                    "Media storage is temporarily unavailable. The server is reconnecting automatically.",
                    new { reason = health.Reason, retryAfterSeconds = 30 },
                    HttpContext.TraceIdentifier));
            }
            string abs;
            try { abs = _storage.ToAbsolute(v.RelativeThumbnailPath); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Thumbnail path error for {Id}", id);
                return NotFound(new ApiError("thumbnail_invalid", "Stored thumbnail path is invalid.", null, HttpContext.TraceIdentifier));
            }
            if (System.IO.File.Exists(abs))
            {
                var info = new FileInfo(abs);
                if (info.Length == 0)
                    return NotFound(new ApiError("thumbnail_invalid", "Stored thumbnail file is empty.", null, HttpContext.TraceIdentifier));
                var sniffed = await SniffImageContentTypeAsync(abs, ct);
                if (sniffed is null)
                    return NotFound(new ApiError("thumbnail_invalid", "Stored thumbnail is not a recognized image.", null, HttpContext.TraceIdentifier));
                Response.Headers.CacheControl = "public,max-age=3600";
                return PhysicalFile(abs, sniffed, lastModified: info.LastWriteTimeUtc, entityTag: null);
            }
            return NotFound(new ApiError("thumbnail_missing", "Thumbnail file could not be found. Use POST /thumbnail/repair to regenerate it.", null, HttpContext.TraceIdentifier));
        }
        return NotFound(new ApiError("thumbnail_missing", "No thumbnail has been stored for this video yet. Use POST /thumbnail/repair to generate it.", null, HttpContext.TraceIdentifier));
    }

    private static async Task<string?> SniffImageContentTypeAsync(string abs, CancellationToken ct)
    {
        try
        {
            var buf = new byte[32];
            await using var fs = new FileStream(abs, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
            var read = await fs.ReadAsync(buf.AsMemory(0, buf.Length), ct);
            if (read == 0) return null;
            if (read < buf.Length) Array.Resize(ref buf, read);
            return ThumbnailImages.DetectImageInfo(buf)?.ContentType;
        }
        catch { return null; }
    }

    [HttpPost("{id:guid}/thumbnail/repair")]
    public async Task<ActionResult<object>> RepairThumbnail(Guid id, CancellationToken ct)
    {
        var video = await _db.Videos.FirstOrDefaultAsync(v => v.Id == id, ct);
        if (video is null) throw new KeyNotFoundException($"Video {id} not found.");
        var dedupe = JobDedupeKeys.Thumbnail(video.Id);
        if (await _jobs.HasActiveJobAsync(dedupe, ct))
        {
            _logger.LogInformation("Thumbnail repair already queued/running for video {Video}", id);
            return Ok(new { queued = false, message = "Thumbnail repair already queued or running." });
        }
        var jobId = await _jobs.EnqueueAsync(JobType.GenerateThumbnail, 20, dedupe, video.ChannelId, video.Id, null, 3, ct);
        _logger.LogInformation("Thumbnail repair queued for video {Video} job {Job}", id, jobId);
        return Accepted(new { jobId, queued = true });
    }

    [HttpGet("{id:guid}/captions")]
    public async Task<ActionResult<IReadOnlyList<CaptionDto>>> Captions(Guid id, CancellationToken ct)
    {
        var exists = await _db.Videos.AnyAsync(v => v.Id == id, ct);
        if (!exists) throw new KeyNotFoundException($"Video {id} not found.");
        var caps = await _db.Captions.AsNoTracking().Where(c => c.VideoId == id).ToListAsync(ct);
        return Ok(caps.Select(c => new CaptionDto(c.Id, c.Language, c.Kind.ToString(), $"/api/v1/videos/{id}/captions/{c.Id}")).ToList());
    }

    [HttpGet("{id:guid}/captions/{captionId:guid}")]
    public async Task<IActionResult> CaptionFile(Guid id, Guid captionId, CancellationToken ct)
    {
        var cap = await _db.Captions.AsNoTracking().FirstOrDefaultAsync(c => c.Id == captionId && c.VideoId == id, ct);
        if (cap is null) throw new KeyNotFoundException("Caption not found.");
        if (!string.IsNullOrWhiteSpace(cap.RelativePath))
        {
            try
            {
                var abs = _storage.ToAbsolute(cap.RelativePath);
                if (System.IO.File.Exists(abs))
                    return PhysicalFile(abs, "text/vtt");
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Caption path error"); }
        }
        // Fallback: reconstruct minimal VTT from raw text.
        var raw = cap.RawText ?? string.Empty;
        var vtt = "WEBVTT\n\n" + string.Join("\n", raw.Split('\n').Select((l, i) => $"{i + 1}\n00:00:{i:00}.000 --> 00:00:{i + 1:00}.000\n{l}\n"));
        return Content(vtt, "text/vtt");
    }

    [HttpGet("{id:guid}/comments")]
    public async Task<ActionResult<IReadOnlyList<VideoCommentDto>>> Comments(Guid id, CancellationToken ct)
    {
        try
        {
            var exists = await _db.Videos.AnyAsync(v => v.Id == id, ct);
            if (!exists) throw new KeyNotFoundException($"Video {id} not found.");
            var comments = await _db.VideoComments.AsNoTracking().Where(c => c.VideoId == id).OrderByDescending(c => c.LikeCount).Take(5000).ToListAsync(ct);
            var blocked = await CommentAuthorBlockMatcher.LoadAsync(_db, ct);
            return Ok(BuildCommentTree(comments, r => blocked.IsHidden(r)));
        }
        catch (Exception ex) when (ex is not KeyNotFoundException)
        {
            _logger.LogError(ex, "List comments failed for video {Id}", id);
            throw;
        }
    }

    private static IReadOnlyList<VideoCommentDto> BuildCommentTree(
        IReadOnlyList<VideoComment> rows, Func<VideoComment, bool> isHidden)
    {
        var tops = rows.Where(r => string.IsNullOrWhiteSpace(r.ParentYouTubeCommentId))
            .OrderByDescending(r => r.LikeCount).ToList();
        var (roots, _) = CommentTreeBuilder.Build(tops, rows, isHidden, nestReplies: false);
        return roots.Select(Map).ToList();
        static VideoCommentDto Map(CommentNode n) => new(n.Row.Id, n.Row.Author,
            n.Stub ? "" : CommentTreeBuilder.Decode(n.Row.Text), n.Row.LikeCount, n.Row.PublishedAtUtc,
            n.Children.Select(Map).ToList(), n.Row.YouTubeCommentId, n.Stub, n.Row.AuthorChannelId);
    }

    [HttpPost("{id:guid}/comments/refresh")]
    public async Task<ActionResult<IReadOnlyList<VideoCommentDto>>> RefreshComments(Guid id, CancellationToken ct)
    {
        try
        {
            var video = await _db.Videos.FirstOrDefaultAsync(v => v.Id == id, ct);
            if (video is null) throw new KeyNotFoundException($"Video {id} not found.");
            IReadOnlyList<YouTubeComment> fetched;
            try
            {
                // Full refresh: paginate all top-level threads (+ bounded reply
                // completion) so the stored set matches YouTube, not just 50.
                fetched = await _yt.GetTopCommentsAsync(video.YouTubeVideoId, 500, ct);
            }
            catch (InvalidOperationException ex)
            {
                // No API key configured.
                _logger.LogWarning(ex, "Comments refresh unavailable (no API key) for video {Id}", id);
                throw;
            }
            var now = DateTimeOffset.UtcNow;
            foreach (var c in fetched)
            {
                if (string.IsNullOrWhiteSpace(c.YouTubeCommentId)) continue;
                await UpsertRefreshedCommentAsync(id, c.YouTubeCommentId, null, c, now, ct);
                foreach (var r in c.Replies ?? Array.Empty<YouTubeComment>())
                {
                    if (string.IsNullOrWhiteSpace(r.YouTubeCommentId)) continue;
                    await UpsertRefreshedCommentAsync(id, r.YouTubeCommentId, c.YouTubeCommentId, r, now, ct);
                }
            }
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Refreshed {Count} comments for video {Video}", fetched.Count, id);
            var comments = await _db.VideoComments.AsNoTracking().Where(c => c.VideoId == id).OrderByDescending(c => c.LikeCount).Take(5000).ToListAsync(ct);
            // Keep the video's total monotonic and truthful: our freshly loaded
            // set is newer than YouTube's cached statistics.commentCount.
            var storedTotal = await _db.VideoComments.CountAsync(c => c.VideoId == id, ct);
            if (storedTotal > (video.CommentCount ?? 0))
            {
                video.CommentCount = storedTotal;
                await _db.SaveChangesAsync(ct);
            }
            var blocked = await CommentAuthorBlockMatcher.LoadAsync(_db, ct);
            return Ok(BuildCommentTree(comments, r => blocked.IsHidden(r)));
        }
        catch (Exception ex) when (ex is not KeyNotFoundException && ex is not InvalidOperationException)
        {
            _logger.LogError(ex, "Refresh comments failed for video {Id}", id);
            throw;
        }
    }

    private async Task UpsertRefreshedCommentAsync(Guid videoId, string youtubeCommentId, string? parentId, YouTubeComment c, DateTimeOffset now, CancellationToken ct)
    {
        // Check the local tracker first: the same comment can appear twice in
        // one payload (inline + follow-up fetch), and FirstOrDefaultAsync only
        // sees committed rows, so without this we double-Add and blow up on
        // the unique index at SaveChanges.
        var existing = _db.VideoComments.Local.FirstOrDefault(x => x.VideoId == videoId && x.YouTubeCommentId == youtubeCommentId)
            ?? await _db.VideoComments.FirstOrDefaultAsync(x => x.VideoId == videoId && x.YouTubeCommentId == youtubeCommentId, ct);
        var text = c.Text ?? string.Empty;
        if (existing is not null)
        {
            // Refresh mutable fields so edits/likes converge instead of going stale.
            ApplyRefreshedFields(existing, parentId, c, text, now);
            await _db.SaveChangesAsync(ct);
            return;
        }
        _db.VideoComments.Add(new VideoComment
        {
            VideoId = videoId,
            YouTubeCommentId = youtubeCommentId,
            ParentYouTubeCommentId = parentId,
            Author = string.IsNullOrWhiteSpace(c.Author) ? "Unknown" : (c.Author.Length > 256 ? c.Author[..256] : c.Author),
            Text = text,
            LikeCount = Math.Max(0, c.LikeCount),
            PublishedAtUtc = c.PublishedAtUtc,
            AuthorChannelId = c.AuthorChannelId,
            FetchedAtUtc = now,
        });
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsDuplicateKeyViolation(ex))
        {
            // Lost a race with a concurrent refresh writing the same comment:
            // adopt the winner's row instead of failing the whole refresh.
            foreach (var e in _db.ChangeTracker.Entries<VideoComment>().Where(x => x.State == EntityState.Added).ToList())
                e.State = EntityState.Detached;
            var winner = await _db.VideoComments.FirstOrDefaultAsync(x => x.VideoId == videoId && x.YouTubeCommentId == youtubeCommentId, ct);
            if (winner is null) throw;
            ApplyRefreshedFields(winner, parentId, c, text, now);
            await _db.SaveChangesAsync(ct);
        }
    }

    private static void ApplyRefreshedFields(VideoComment existing, string? parentId, YouTubeComment c, string text, DateTimeOffset now)
    {
        existing.ParentYouTubeCommentId = parentId;
        existing.Author = string.IsNullOrWhiteSpace(c.Author) ? existing.Author : (c.Author.Length > 256 ? c.Author[..256] : c.Author);
        existing.Text = text;
        existing.LikeCount = Math.Max(0, c.LikeCount);
        if (c.PublishedAtUtc.HasValue) existing.PublishedAtUtc = c.PublishedAtUtc;
        if (!string.IsNullOrWhiteSpace(c.AuthorChannelId)) existing.AuthorChannelId = c.AuthorChannelId;
        existing.FetchedAtUtc = now;
    }

    private static bool IsDuplicateKeyViolation(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            var msg = e.Message ?? string.Empty;
            if (msg.Contains("duplicate key", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("UNIQUE KEY constraint", StringComparison.OrdinalIgnoreCase)
                || msg.Contains(" 2627", StringComparison.Ordinal) || msg.Contains("(2627")
                || msg.Contains(" 2601", StringComparison.Ordinal) || msg.Contains("(2601"))
                return true;
        }
        return false;
    }

    [HttpGet("{id:guid}/progress")]
    public async Task<ActionResult<PlaybackDto>> GetProgress(Guid id, CancellationToken ct)
    {
        var p = await _db.PlaybackProgress.AsNoTracking().FirstOrDefaultAsync(x => x.VideoId == id, ct);
        if (p is null) return Ok(new PlaybackDto(0, 0, 0, false, null));
        return Ok(new PlaybackDto(p.PositionSeconds, p.DurationSeconds, p.Percentage, p.IsCompleted, p.UpdatedAtUtc));
    }

    [HttpPut("{id:guid}/progress")]
    public async Task<ActionResult<PlaybackDto>> PutProgress(Guid id, [FromBody] UpdateProgressRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var videoExists = await _db.Videos.AnyAsync(v => v.Id == id, ct);
        if (!videoExists) throw new KeyNotFoundException($"Video {id} not found.");
        try
        {
            var opts = await _settings.GetAsync(ct);
            var threshold = opts.MarkWatchedFraction;
            double duration = req.DurationSeconds;
            if (double.IsNaN(duration) || double.IsInfinity(duration) || duration < 0) duration = 0;
            double position = PlaybackProgressCalculator.ClampPosition(req.PositionSeconds, duration);
            double pct = PlaybackProgressCalculator.Percentage(position, duration);
            bool completed = duration > 0 && pct >= threshold;
            var row = await _db.PlaybackProgress.FirstOrDefaultAsync(x => x.VideoId == id, ct);
            var now = DateTimeOffset.UtcNow;
            if (row is null)
            {
                row = new PlaybackProgress
                {
                    VideoId = id, PositionSeconds = position, DurationSeconds = duration,
                    Percentage = pct, IsCompleted = completed,
                    FirstPlayedAtUtc = now, LastPlayedAtUtc = now,
                    CompletedAtUtc = completed ? now : null
                };
                _db.PlaybackProgress.Add(row);
            }
            else
            {
                // Last write wins.
                row.PositionSeconds = position;
                row.DurationSeconds = duration;
                row.Percentage = pct;
                if (completed && !row.IsCompleted) row.CompletedAtUtc = now;
                if (!completed && row.IsCompleted && pct < threshold) { row.IsCompleted = false; row.CompletedAtUtc = null; }
                else row.IsCompleted = completed;
                row.LastPlayedAtUtc = now;
                row.UpdatedAtUtc = now;
            }
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Progress video {Video} {Pos}/{Dur} ({Pct:P1}) completed={C}", id, position, duration, pct, completed);
            if (completed) await TryQueueYouTubeSyncAsync(id, ct);
            return Ok(new PlaybackDto(row.PositionSeconds, row.DurationSeconds, row.Percentage, row.IsCompleted, row.UpdatedAtUtc));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Put progress failed for {Id}", id);
            throw;
        }
    }

    /// <summary>Best-effort mirror of a watched video to YouTube. Only queues
    /// when sync is enabled, cookies exist, and this video was never synced.</summary>
    private async Task TryQueueYouTubeSyncAsync(Guid videoId, CancellationToken ct)
    {
        try
        {
            var opts = await _settings.GetAsync(ct);
            if (!opts.YouTubeSyncEnabled) return;
            var cookies = Path.IsPathRooted(opts.YouTubeCookiesFile)
                ? opts.YouTubeCookiesFile
                : Path.Combine(AppContext.BaseDirectory, opts.YouTubeCookiesFile);
            if (!System.IO.File.Exists(cookies)) return;
            var synced = await _db.PlaybackProgress.AsNoTracking()
                .Where(p => p.VideoId == videoId)
                .Select(p => p.YouTubeSyncedAtUtc)
                .FirstOrDefaultAsync(ct);
            if (synced is not null) return;
            var dedupe = JobDedupeKeys.YouTubeSync(videoId);
            if (await _jobs.HasActiveJobAsync(dedupe, ct)) return;
            await _jobs.EnqueueAsync(JobType.SyncWatchedToYouTube, -10, dedupe, null, videoId, null, 3, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "YouTube sync enqueue failed for {Video}", videoId);
        }
    }

    private async Task<IReadOnlyList<VideoListDto>> ToListDtosAsync(IReadOnlyList<Video> videos, CancellationToken ct)
    {
        if (videos.Count == 0) return Array.Empty<VideoListDto>();
        var rows = await _live.ForVideosAsync(videos, ct);
        // Availability is derived from the verified storage state, not just
        // from historical IsDownloaded. No per-row filesystem stat here: the
        // storage service already proved the mount is live and the paths are
        // immutable. Detail/stream endpoints verify the exact file.
        var health = _storageHealth.Refresh();
        return videos.Select(v =>
        {
            bool available;
            string? reason;
            if (!v.IsDownloaded)
            {
                available = false;
                reason = "not_downloaded";
            }
            else if (!health.IsWritable)
            {
                available = false;
                reason = health.Reason;
            }
            else if (string.IsNullOrWhiteSpace(v.RelativeVideoPath))
            {
                available = false;
                reason = "unknown";
            }
            else
            {
                available = true;
                reason = "available";
            }
            return DtoMapper.ToListDto(v, v.PlaybackProgress, rows.GetValueOrDefault(v.Id)?.Info, available, reason);
        }).ToList();
    }

    /// <summary>Deletes a video record. With deleteMedia=true the NAS media,
    /// thumbnail and caption files are removed too; otherwise files stay on
    /// disk and surface in the storage audit as orphans for manual cleanup.
    /// Job history is preserved in both cases.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromQuery] bool deleteMedia = false, CancellationToken ct = default)
    {
        try
        {
            var video = await _db.Videos.Include(v => v.Channel).FirstOrDefaultAsync(v => v.Id == id, ct);
            if (video is null) throw new KeyNotFoundException($"Video {id} not found.");
            int filesDeleted = 0;
            if (deleteMedia)
            {
                var captionRels = await _db.Captions.AsNoTracking().Where(c => c.VideoId == id && c.RelativePath != null).Select(c => c.RelativePath!).ToListAsync(ct);
                var rels = new[] { video.RelativeVideoPath, video.RelativeThumbnailPath }.Concat(captionRels)
                    .Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r!).Distinct().ToList();
                foreach (var rel in rels)
                {
                    string abs;
                    try { abs = _storage.ToAbsolute(rel); }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Delete skipping invalid path for video {Id}", id);
                        continue;
                    }
                    try
                    {
                        if (System.IO.File.Exists(abs)) { System.IO.File.Delete(abs); filesDeleted++; }
                    }
                    catch (Exception ex) { _logger.LogWarning(ex, "Delete failed for file {Path}", abs); }
                }
                PruneEmptyDirs(video);
            }
            _db.Videos.Remove(video);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Deleted video {Id} (media: {Media})", id, deleteMedia ? $"files removed ({filesDeleted})" : "files kept");
            return Ok(new { deleted = true, filesDeleted });
        }
        catch (Exception ex) when (ex is not KeyNotFoundException)
        {
            _logger.LogError(ex, "Delete video failed for {Id}", id);
            throw;
        }
    }

    private void PruneEmptyDirs(Video video)
    {
        // Best effort: remove the video dir (and channel dir) when left empty.
        try
        {
            if (video.Channel is null || string.IsNullOrWhiteSpace(video.YouTubeVideoId)) return;
            var dir = Path.GetDirectoryName(_storage.ToAbsolute(
                UWatchTube.Domain.StoragePaths.VideoRelativePath(video.Channel.StorageKey, video.YouTubeVideoId, "video.mp4")));
            for (int i = 0; i < 2 && !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir); i++)
            {
                if (Directory.EnumerateFileSystemEntries(dir).Any()) break;
                Directory.Delete(dir);
                dir = Path.GetDirectoryName(dir);
            }
        }
        catch { }
    }

    [HttpPost("{id:guid}/download")]
    public async Task<ActionResult<object>> Download(Guid id, CancellationToken ct)    {
        try
        {
            var video = await _db.Videos.FirstOrDefaultAsync(v => v.Id == id, ct);
            if (video is null) throw new KeyNotFoundException($"Video {id} not found.");
            var dedupe = JobDedupeKeys.DownloadVideo(video.Id);
            if (await _jobs.HasActiveJobAsync(dedupe, ct))
            {
                _logger.LogInformation("Download already queued/running for video {Video}", id);
                return Ok(new { queued = false, message = "Download already queued or running." });
            }
            // Lifecycle-aware manual download: refresh stale metadata first, then
            // apply the same policy the scanner/worker use. A scheduled broadcast
            // is refused with a clear reason; a finished replay is queued; only a
            // resolved duration below the minimum is a "too short" refusal.
            var minDuration = (await _settings.GetAsync(ct)).MinimumVideoDurationSeconds;
            await RefreshLifecycleMetadataAsync(video, ct);
            var lifecycle = VideoLifecyclePolicy.Classify(new VideoLifecycleInputs(
                video.LiveStatus, video.ScheduledStartAtUtc, video.ActualLiveStartAtUtc,
                video.ActualLiveEndAtUtc, video.DurationSeconds, video.Availability, video.IsDownloaded),
                DateTimeOffset.UtcNow);
            var eligibility = VideoLifecyclePolicy.Evaluate(lifecycle, video.DurationSeconds, minDuration, downloaded: false);
            var decision = VideoLifecyclePolicy.Describe(eligibility, lifecycle, video.DurationSeconds, minDuration);
            if (eligibility is DownloadEligibility.ConfirmedShort or DownloadEligibility.DeferredScheduled)
            {
                var message = eligibility == DownloadEligibility.ConfirmedShort
                    ? "Skipped: " + decision
                    : decision;
                _logger.LogInformation("Manual download refused for video {Video}: {Decision}", id, decision);
                return Ok(new { queued = false, message });
            }
            var jobId = await _jobs.EnqueueAsync(JobType.DownloadVideo, 10, dedupe, video.ChannelId, video.Id, null, 5, ct);
            _logger.LogInformation("Manual download queued for video {Video} job {Job}", id, jobId);
            return Accepted(new { jobId, queued = true });
        }
        catch (Exception ex) when (ex is not KeyNotFoundException)
        {
            _logger.LogError(ex, "Manual download failed for video {Id}", id);
            throw;
        }
    }

    /// <summary>Refresh provider metadata for a video whose duration/lifecycle is
    /// unresolved, so manual actions never act on stale "upcoming/0s" state.</summary>
    private async Task RefreshLifecycleMetadataAsync(Domain.Video video, CancellationToken ct)
    {
        if (video.DurationSeconds is not (null or <= 0)) return;
        try
        {
            var det = (await _yt.GetVideoDetailsAsync(new[] { video.YouTubeVideoId }, ct)).FirstOrDefault();
            if (det is null) return;
            if (det.DurationSeconds is > 0) video.DurationSeconds = det.DurationSeconds;
            if (!string.IsNullOrWhiteSpace(det.LiveStatus)) video.LiveStatus = det.LiveStatus;
            if (det.ScheduledStartAtUtc is not null) video.ScheduledStartAtUtc = det.ScheduledStartAtUtc;
            if (det.ActualStartAtUtc is not null) video.ActualLiveStartAtUtc = det.ActualStartAtUtc;
            if (det.ActualEndAtUtc is not null) video.ActualLiveEndAtUtc = det.ActualEndAtUtc;
            if (!string.IsNullOrWhiteSpace(det.Availability)) video.Availability = det.Availability;
            video.MetadataRefreshedAtUtc = DateTimeOffset.UtcNow;
            video.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Metadata refresh before manual download failed for {Video}", video.YouTubeVideoId);
        }
    }

    [HttpPost("{id:guid}/mark-watched")]
    public async Task<ActionResult<PlaybackDto>> MarkWatched(Guid id, CancellationToken ct)
    {
        try
        {
            var video = await _db.Videos.FirstOrDefaultAsync(v => v.Id == id, ct);
            if (video is null) throw new KeyNotFoundException($"Video {id} not found.");
            var now = DateTimeOffset.UtcNow;
            var row = await _db.PlaybackProgress.FirstOrDefaultAsync(x => x.VideoId == id, ct);
            // Duration source: existing progress wins, then video metadata. Never touches PublishedAtUtc.
            double duration = row?.DurationSeconds ?? 0;
            if (duration <= 0 && video.DurationSeconds.HasValue && video.DurationSeconds.Value > 0)
                duration = video.DurationSeconds.Value;
            double position = duration > 0 ? duration : (row?.PositionSeconds ?? 0);
            if (row is null)
            {
                row = new PlaybackProgress
                {
                    VideoId = id, PositionSeconds = position, DurationSeconds = duration,
                    Percentage = 1, IsCompleted = true,
                    FirstPlayedAtUtc = now, LastPlayedAtUtc = now, CompletedAtUtc = now
                };
                _db.PlaybackProgress.Add(row);
            }
            else
            {
                row.PositionSeconds = position;
                if (duration > 0) row.DurationSeconds = duration;
                row.Percentage = 1;
                row.IsCompleted = true;
                row.CompletedAtUtc = now;
                row.LastPlayedAtUtc = now;
                row.UpdatedAtUtc = now;
            }
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Marked watched video {Video}", id);
            await TryQueueYouTubeSyncAsync(id, ct);
            return Ok(new PlaybackDto(row.PositionSeconds, row.DurationSeconds, row.Percentage, row.IsCompleted, row.UpdatedAtUtc));
        }
        catch (Exception ex) when (ex is not KeyNotFoundException)
        {
            _logger.LogError(ex, "Mark watched failed for {Id}", id);
            throw;
        }
    }

    [HttpPost("{id:guid}/mark-unwatched")]
    public async Task<ActionResult<PlaybackDto>> MarkUnwatched(Guid id, CancellationToken ct)
    {
        try
        {
            var exists = await _db.Videos.AnyAsync(v => v.Id == id, ct);
            if (!exists) throw new KeyNotFoundException($"Video {id} not found.");
            var now = DateTimeOffset.UtcNow;
            var row = await _db.PlaybackProgress.FirstOrDefaultAsync(x => x.VideoId == id, ct);
            if (row is null)
            {
                row = new PlaybackProgress
                {
                    VideoId = id, PositionSeconds = 0, DurationSeconds = 0,
                    Percentage = 0, IsCompleted = false,
                    FirstPlayedAtUtc = now, LastPlayedAtUtc = now, CompletedAtUtc = null
                };
                _db.PlaybackProgress.Add(row);
            }
            else
            {
                row.PositionSeconds = 0;
                row.Percentage = 0;
                row.IsCompleted = false;
                row.CompletedAtUtc = null;
                row.LastPlayedAtUtc = now;
                row.UpdatedAtUtc = now;
            }
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Marked unwatched video {Video}", id);
            return Ok(new PlaybackDto(row.PositionSeconds, row.DurationSeconds, row.Percentage, row.IsCompleted, row.UpdatedAtUtc));
        }
        catch (Exception ex) when (ex is not KeyNotFoundException)
        {
            _logger.LogError(ex, "Mark unwatched failed for {Id}", id);
            throw;
        }
    }
}
