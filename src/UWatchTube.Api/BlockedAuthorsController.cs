using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using UWatchTube.Api.Dtos;
using UWatchTube.Application;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.Api.Controllers;

/// <summary>
/// Local comment-author blocklist (SQL Server). Blocking hides every stored
/// comment by that author app-wide; a best-effort spam report goes to YouTube
/// when OAuth is configured (API keys cannot write).
/// </summary>
[ApiController]
[Route("api/v1/comments/blocked-authors")]
public sealed class BlockedAuthorsController : ControllerBase
{
    private readonly UWatchTubeDbContext _db;
    private readonly IYouTubeApiClient _yt;
    private readonly ILogger<BlockedAuthorsController> _logger;

    public BlockedAuthorsController(UWatchTubeDbContext db, IYouTubeApiClient yt, ILogger<BlockedAuthorsController> logger)
    {
        _db = db; _yt = yt; _logger = logger;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<BlockedAuthorDto>>> List(CancellationToken ct)
    {
        // Portable: Sqlite cannot order DateTimeOffset server-side.
        var rows = (await _db.BlockedCommentAuthors.AsNoTracking().Take(1000).ToListAsync(ct))
            .OrderByDescending(b => b.BlockedAtUtc)
            .ToList();
        return Ok(rows.Select(ToDto).ToList());
    }

    [HttpPost]
    public async Task<ActionResult<object>> Block([FromBody] BlockAuthorRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var name = (req.AuthorName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("AuthorName is required.");
        if (name.Length > 256) name = name[..256];
        var channelId = string.IsNullOrWhiteSpace(req.AuthorChannelId) ? null : req.AuthorChannelId.Trim();
        string? youtubeId = string.IsNullOrWhiteSpace(req.YoutubeCommentId) ? null : req.YoutubeCommentId.Trim();
        // Resolve the robust author identity from our stored comment when the
        // client only knows the YouTube comment id.
        if (channelId is null && youtubeId is not null)
        {
            channelId = await _db.VideoComments.AsNoTracking()
                .Where(c => c.YouTubeCommentId == youtubeId)
                .Select(c => c.AuthorChannelId)
                .FirstOrDefaultAsync(ct);
        }

        BlockedCommentAuthor? row = null;
        if (channelId is not null)
            row = await _db.BlockedCommentAuthors.FirstOrDefaultAsync(b => b.AuthorChannelId == channelId, ct);
        row ??= await _db.BlockedCommentAuthors.FirstOrDefaultAsync(b => b.AuthorChannelId == null && b.AuthorName == name, ct);

        string youtubeReport = row?.YouTubeReportStatus ?? "SkippedNoOAuth";
        if (youtubeId is not null)
        {
            var rep = await _yt.TryReportSpamAsync(youtubeId, ct);
            youtubeReport = rep.Status;
        }

        var now = DateTimeOffset.UtcNow;
        if (row is null)
        {
            row = new BlockedCommentAuthor
            {
                AuthorChannelId = channelId,
                AuthorName = name,
                Reason = req.Reason?.Length > 512 ? req.Reason[..512] : req.Reason,
                YouTubeReportStatus = youtubeReport,
                BlockedAtUtc = now,
                FirstSeenVideoId = req.VideoId,
            };
            _db.BlockedCommentAuthors.Add(row);
        }
        else
        {
            row.AuthorName = name;
            if (channelId is not null) row.AuthorChannelId = channelId;
            if (!string.IsNullOrWhiteSpace(req.Reason)) row.Reason = req.Reason.Length > 512 ? req.Reason[..512] : req.Reason;
            row.YouTubeReportStatus = youtubeReport;
            if (req.VideoId.HasValue && !row.FirstSeenVideoId.HasValue) row.FirstSeenVideoId = req.VideoId;
        }
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Blocked comment author {Author} (youtube: {Report})", name, youtubeReport);
        return Ok(new { id = row.Id, authorName = row.AuthorName, youtubeReport });
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Unblock(Guid id, CancellationToken ct)
    {
        var row = await _db.BlockedCommentAuthors.FirstOrDefaultAsync(b => b.Id == id, ct);
        if (row is null) throw new KeyNotFoundException($"Blocked author {id} not found.");
        _db.BlockedCommentAuthors.Remove(row);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Unblocked comment author {Author}", row.AuthorName);
        return NoContent();
    }

    /// <summary>Unblocks by display name (or channel id), for inline Unblock
    /// buttons on stub placeholders that don't carry the block row id.</summary>
    [HttpDelete("by-author")]
    public async Task<ActionResult<object>> UnblockByAuthor([FromQuery] string? authorName, CancellationToken ct)
    {
        var name = (authorName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("authorName is required.");
        var norm = CommentAuthorBlockMatcher.Normalize(name);
        var rows = await _db.BlockedCommentAuthors.ToListAsync(ct);
        var matches = rows.Where(b => CommentAuthorBlockMatcher.Normalize(b.AuthorName) == norm
            || (b.AuthorChannelId != null && b.AuthorChannelId == name)).ToList();
        if (matches.Count == 0) throw new KeyNotFoundException($"No block found for {name}.");
        _db.BlockedCommentAuthors.RemoveRange(matches);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Unblocked comment author {Author} ({Count} rows)", name, matches.Count);
        return Ok(new { removed = matches.Count });
    }

    private static BlockedAuthorDto ToDto(BlockedCommentAuthor b)
        => new(b.Id, b.AuthorChannelId, b.AuthorName, b.Reason, b.YouTubeReportStatus, b.BlockedAtUtc);
}

/// <summary>Server-side matcher: channel-id match wins; display-name match
/// applies only to rows that predate author channel ids (null channel id).</summary>
public sealed class CommentAuthorBlockMatcher
{
    private readonly HashSet<string> _channelIds;
    private readonly HashSet<string> _names;

    private CommentAuthorBlockMatcher(HashSet<string> channelIds, HashSet<string> names)
    {
        _channelIds = channelIds; _names = names;
    }

    public static string Normalize(string? name)
        => (name ?? string.Empty).Trim().TrimStart('@').ToLowerInvariant();

    public static async Task<CommentAuthorBlockMatcher> LoadAsync(UWatchTubeDbContext db, CancellationToken ct)
    {
        var rows = await db.BlockedCommentAuthors.AsNoTracking().ToListAsync(ct);
        return new CommentAuthorBlockMatcher(
            rows.Where(b => b.AuthorChannelId != null).Select(b => b.AuthorChannelId!).ToHashSet(StringComparer.Ordinal),
            rows.Select(b => Normalize(b.AuthorName)).Where(n => n.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    public bool IsHidden(VideoComment c)
        => (c.AuthorChannelId != null && _channelIds.Contains(c.AuthorChannelId))
        || (c.AuthorChannelId == null && _names.Contains(Normalize(c.Author)));
}
