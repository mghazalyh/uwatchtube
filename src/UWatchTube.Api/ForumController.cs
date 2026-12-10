using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using UWatchTube.Api.Dtos;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.Api.Controllers;

/// <summary>
/// Reddit-style forum over every video's comments: cross-video threads with
/// top/new/active/most-replies sorting, read-state, and blocklist filtering.
/// </summary>
[ApiController]
[Route("api/v1/comments")]
public sealed class ForumController : ControllerBase
{
    private readonly UWatchTubeDbContext _db;
    private readonly ILogger<ForumController> _logger;

    public ForumController(UWatchTubeDbContext db, ILogger<ForumController> logger)
    {
        _db = db; _logger = logger;
    }

    [HttpGet]
    public async Task<ActionResult<ForumFeedDto>> Feed(
        [FromQuery] int page = 1, [FromQuery] int pageSize = 30,
        [FromQuery] string? search = null, [FromQuery] Guid? channelId = null,
        [FromQuery] Guid? videoId = null, [FromQuery] string sort = "top",
        [FromQuery] bool hideRead = true, [FromQuery] bool showHidden = false, CancellationToken ct = default)
    {
        try
        {
            page = Math.Clamp(page, 1, 1000);
            pageSize = Math.Clamp(pageSize, 1, 100);
            var threads = await _db.VideoComments
                .Include(c => c.Video).ThenInclude(v => v!.Channel).AsNoTracking()
                .Where(c => c.ParentYouTubeCommentId == null)
                .Take(5000).ToListAsync(ct);
            var children = await _db.VideoComments.AsNoTracking()
                .Where(c => c.ParentYouTubeCommentId != null)
                .Take(20000).ToListAsync(ct);
            var replyGroups = children.GroupBy(c => c.ParentYouTubeCommentId!)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var blocked = await CommentAuthorBlockMatcher.LoadAsync(_db, ct);
            var readIds = new HashSet<Guid>(await _db.CommentReadStates.AsNoTracking()
                .Select(r => r.VideoCommentId).ToListAsync(ct));
            var hiddenIds = new HashSet<Guid>(await _db.CommentHiddenStates.AsNoTracking()
                .Select(r => r.VideoCommentId).ToListAsync(ct));
            var s = (search ?? string.Empty).Trim().ToLowerInvariant();

            int blockedHidden = 0, readHidden = 0, hiddenHidden = 0;
            var rows = new List<ForumThreadDto>();
            foreach (var c in threads)
            {
                if (c.Video is null) continue;
                if (channelId.HasValue && c.Video.ChannelId != channelId.Value) continue;
                if (videoId.HasValue && c.VideoId != videoId.Value) continue;
                if (s.Length > 0 && !((c.Text ?? string.Empty).ToLowerInvariant().Contains(s)
                    || (c.Author ?? string.Empty).ToLowerInvariant().Contains(s)
                    || (c.Video.Title ?? string.Empty).ToLowerInvariant().Contains(s))) continue;
                bool isRead = readIds.Contains(c.Id);
                if (hideRead && isRead) { readHidden++; continue; }
                bool userHidden = hiddenIds.Contains(c.Id);
                if (userHidden && !showHidden) { hiddenHidden++; continue; }
                replyGroups.TryGetValue(c.YouTubeCommentId, out var reps);
                var threadRows = new List<VideoComment> { c };
                if (reps is not null) threadRows.AddRange(reps);
                var (roots, h) = CommentTreeBuilder.Build(new[] { c }, threadRows, r => blocked.IsHidden(r), nestReplies: true);
                blockedHidden += h;
                if (roots.Count == 0) { blockedHidden++; continue; }
                var root = roots[0];
                if (root.Stub) blockedHidden++;
                // Reply preview: top direct replies ride along so clients can
                // render the nested layout without a second round-trip.
                var preview = (reps ?? new List<VideoComment>())
                    .Where(r => !blocked.IsHidden(r))
                    .OrderByDescending(r => r.LikeCount)
                    .ThenByDescending(r => r.PublishedAtUtc)
                    .Take(3)
                    .Select(r => new ForumReplyDto(r.Id, r.Author, Decode(r.Text), r.LikeCount,
                        r.PublishedAtUtc, r.YouTubeCommentId, false, null, r.AuthorChannelId))
                    .ToList();
                rows.Add(new ForumThreadDto(c.Id, c.Author, root.Stub ? "" : Decode(c.Text), c.LikeCount, c.PublishedAtUtc,
                    c.YouTubeCommentId, c.VideoId, c.Video.Title ?? c.Video.YouTubeVideoId,
                    c.Video.Channel?.Name ?? string.Empty, c.Video.ChannelId,
                    CountDescendants(root), LastActivity(root), isRead, root.Stub || userHidden, c.AuthorChannelId, preview));
            }
            var key = (sort ?? "top").Trim().ToLowerInvariant();
            IEnumerable<ForumThreadDto> sorted = key switch
            {
                "new" => rows.OrderByDescending(t => t.PublishedAtUtc),
                "active" => rows.OrderByDescending(t => t.LastReplyAtUtc ?? t.PublishedAtUtc),
                "replies" => rows.OrderByDescending(t => t.ReplyCount).ThenByDescending(t => t.LikeCount),
                _ => rows.OrderByDescending(t => t.LikeCount).ThenByDescending(t => t.PublishedAtUtc),
            };
            var list = sorted.ToList();
            var items = list.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            // Exact all-rows comment count for a single video (threads + replies,
            // ignoring read/hidden filters) so the thread page can show a true total.
            long? videoTotal = videoId.HasValue
                ? await _db.VideoComments.AsNoTracking().LongCountAsync(c => c.VideoId == videoId.Value, ct)
                : null;
            return Ok(new ForumFeedDto(items, page, pageSize, list.Count, blockedHidden, readHidden, hiddenHidden, videoTotal));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Forum feed failed");
            throw;
        }
    }

    private static int CountDescendants(CommentNode n)
    {
        int count = 0;
        foreach (var ch in n.Children) count += 1 + CountDescendants(ch);
        return count;
    }

    private static DateTimeOffset? LastActivity(CommentNode n)
    {
        DateTimeOffset? best = n.Row.PublishedAtUtc ?? n.Row.FetchedAtUtc;
        foreach (var ch in n.Children)
        {
            var t = LastActivity(ch);
            if (t > best) best = t;
        }
        return best;
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<ForumThreadDetailDto>> Thread(Guid id, CancellationToken ct)
    {
        var c = await _db.VideoComments.Include(x => x.Video).ThenInclude(v => v!.Channel).AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (c is null || c.Video is null || c.ParentYouTubeCommentId != null) throw new KeyNotFoundException($"Thread {id} not found.");
        var reps = await _db.VideoComments.AsNoTracking()
            .Where(r => r.VideoId == c.VideoId && r.ParentYouTubeCommentId == c.YouTubeCommentId)
            .ToListAsync(ct);
        var blocked = await CommentAuthorBlockMatcher.LoadAsync(_db, ct);
        var (roots, _) = CommentTreeBuilder.Build(new[] { c }, new[] { c }.Concat(reps).ToList(), r => blocked.IsHidden(r), nestReplies: true);
        if (roots.Count == 0) throw new KeyNotFoundException($"Thread {id} not found.");
        var root = roots[0];
        bool isRead = await _db.CommentReadStates.AsNoTracking().AnyAsync(r => r.VideoCommentId == id, ct);
        bool userHidden = await _db.CommentHiddenStates.AsNoTracking().AnyAsync(r => r.VideoCommentId == id, ct);
        var thread = new ForumThreadDto(c.Id, c.Author, root.Stub ? "" : Decode(c.Text), c.LikeCount, c.PublishedAtUtc,
            c.YouTubeCommentId, c.VideoId, c.Video.Title ?? c.Video.YouTubeVideoId,
            c.Video.Channel?.Name ?? string.Empty, c.Video.ChannelId,
            CountDescendants(root), LastActivity(root), isRead, root.Stub || userHidden, c.AuthorChannelId);
        return Ok(new ForumThreadDetailDto(thread, root.Children.Select(MapReply).ToList()));
    }

    private static ForumReplyDto MapReply(CommentNode n)
        => new(n.Row.Id, n.Row.Author, n.Stub ? "" : Decode(n.Row.Text), n.Row.LikeCount,
            n.Row.PublishedAtUtc, n.Row.YouTubeCommentId, n.Stub, n.Children.Select(MapReply).ToList(), n.Row.AuthorChannelId);

    [HttpPost("{id:guid}/read")]
    public async Task<ActionResult<object>> MarkRead(Guid id, CancellationToken ct)
    {
        if (!await _db.VideoComments.AnyAsync(c => c.Id == id, ct)) throw new KeyNotFoundException($"Comment {id} not found.");
        if (!await _db.CommentReadStates.AnyAsync(r => r.VideoCommentId == id, ct))
        {
            _db.CommentReadStates.Add(new CommentReadState { VideoCommentId = id, ReadAtUtc = DateTimeOffset.UtcNow });
            await _db.SaveChangesAsync(ct);
        }
        return Ok(new { id, isRead = true });
    }

    [HttpPost("{id:guid}/unread")]
    public async Task<ActionResult<object>> MarkUnread(Guid id, CancellationToken ct)
    {
        var row = await _db.CommentReadStates.FirstOrDefaultAsync(r => r.VideoCommentId == id, ct);
        if (row is not null)
        {
            _db.CommentReadStates.Remove(row);
            await _db.SaveChangesAsync(ct);
        }
        return Ok(new { id, isRead = false });
    }

    [HttpPost("{id:guid}/hide")]
    public async Task<ActionResult<object>> Hide(Guid id, CancellationToken ct)
    {
        if (!await _db.VideoComments.AnyAsync(c => c.Id == id, ct)) throw new KeyNotFoundException($"Comment {id} not found.");
        if (!await _db.CommentHiddenStates.AnyAsync(r => r.VideoCommentId == id, ct))
        {
            _db.CommentHiddenStates.Add(new CommentHiddenState { VideoCommentId = id, HiddenAtUtc = DateTimeOffset.UtcNow });
            await _db.SaveChangesAsync(ct);
        }
        return Ok(new { id, isHidden = true });
    }

    [HttpPost("{id:guid}/unhide")]
    public async Task<ActionResult<object>> Unhide(Guid id, CancellationToken ct)
    {
        var row = await _db.CommentHiddenStates.FirstOrDefaultAsync(r => r.VideoCommentId == id, ct);
        if (row is not null)
        {
            _db.CommentHiddenStates.Remove(row);
            await _db.SaveChangesAsync(ct);
        }
        return Ok(new { id, isHidden = false });
    }

    /// <summary>Top commenters for one channel: every author ranked by comment
    /// volume with top-1%/5%/10% tiers (minimum 5 comments to qualify).</summary>
    [HttpGet("ranks")]
    public async Task<ActionResult<IReadOnlyList<CommenterRankDto>>> Ranks([FromQuery] Guid? channelId = null, CancellationToken ct = default)
    {
        if (!channelId.HasValue) throw new ArgumentException("channelId is required.");
        var rows = await _db.VideoComments.Include(c => c.Video).AsNoTracking()
            .Where(c => c.Video != null && c.Video.ChannelId == channelId.Value)
            .Select(c => new { c.Author, c.AuthorChannelId, IsThread = c.ParentYouTubeCommentId == null })
            .Take(20000).ToListAsync(ct);
        var groups = rows
            .GroupBy(r => CommentAuthorBlockMatcher.Normalize(r.Author))
            .Select(g => new
            {
                Key = g.Key,
                Author = g.OrderByDescending(r => r.Author.Length).First().Author,
                ChannelId = g.Select(r => r.AuthorChannelId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id)),
                Comments = g.Count(),
                Threads = g.Count(r => r.IsThread),
            })
            .OrderByDescending(g => g.Comments)
            .ToList();
        int total = groups.Count;
        var result = groups
            .Select((g, i) => new CommenterRankDto(g.Author, g.ChannelId, g.Comments, g.Threads,
                CommentRanker.TierFor(i + 1, total, g.Comments)))
            .ToList();
        return Ok(result);
    }

    /// <summary>Every comment by one author across all videos, newest first.</summary>
    [HttpGet("by-author")]
    public async Task<ActionResult<AuthorActivityDto>> ByAuthor(
        [FromQuery] string? author = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 30,
        CancellationToken ct = default)
    {
        var name = (author ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("author is required.");
        page = Math.Clamp(page, 1, 1000);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var norm = CommentAuthorBlockMatcher.Normalize(name);
        var atNorm = "@" + norm;
        var rows = await _db.VideoComments.Include(c => c.Video).ThenInclude(v => v!.Channel).AsNoTracking()
            .Where(c => c.AuthorChannelId == name || c.Author.ToLower() == norm || c.Author.ToLower() == atNorm)
            .Take(5000).ToListAsync(ct);
        bool isFriend = await _db.CommentFriends.AsNoTracking()
            .AnyAsync(f => f.AuthorName.ToLower() == norm || f.AuthorName.ToLower() == atNorm
                || (f.AuthorChannelId != null && f.AuthorChannelId == name), ct);
        var ordered = rows
            .OrderByDescending(c => c.PublishedAtUtc ?? c.FetchedAtUtc)
            .Select(c => new AuthorActivityItemDto(c.Id, c.Author, Decode(c.Text), c.LikeCount, c.PublishedAtUtc,
                c.YouTubeCommentId, c.VideoId, c.Video?.Title ?? string.Empty, c.Video?.Channel?.Name ?? string.Empty,
                c.ParentYouTubeCommentId == null))
            .ToList();
        var items = ordered.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        return Ok(new AuthorActivityDto(name, ordered.Count(i => i.IsThread), ordered.Count(i => !i.IsThread),
            ordered.Sum(i => i.LikeCount), items, page, pageSize, ordered.Count, isFriend));
    }

    private static string Decode(string? text) => System.Net.WebUtility.HtmlDecode(text ?? string.Empty);

    /// <summary>Videos with comment activity, for the forum index: one row per
    /// video, no comment bodies. Sorted by recent activity, newest, or volume.</summary>
    [HttpGet("videos")]
    public async Task<ActionResult<object>> Videos(
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null, [FromQuery] Guid? channelId = null,
        [FromQuery] string sort = "active", [FromQuery] bool hideRead = true, CancellationToken ct = default)
    {
        try
        {
            page = Math.Clamp(page, 1, 1000);
            pageSize = Math.Clamp(pageSize, 1, 100);
            var threads = await _db.VideoComments
                .Include(c => c.Video).ThenInclude(v => v!.Channel).AsNoTracking()
                .Where(c => c.ParentYouTubeCommentId == null)
                .Take(5000).ToListAsync(ct);
            var children = await _db.VideoComments.AsNoTracking()
                .Where(c => c.ParentYouTubeCommentId != null)
                .Take(20000).ToListAsync(ct);
            var replyGroups = children.GroupBy(c => c.ParentYouTubeCommentId!)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var blocked = await CommentAuthorBlockMatcher.LoadAsync(_db, ct);
            var readIds = new HashSet<Guid>(await _db.CommentReadStates.AsNoTracking()
                .Select(r => r.VideoCommentId).ToListAsync(ct));
            var hiddenIds = new HashSet<Guid>(await _db.CommentHiddenStates.AsNoTracking()
                .Select(r => r.VideoCommentId).ToListAsync(ct));
            var s = (search ?? string.Empty).Trim().ToLowerInvariant();

            var byVideo = new Dictionary<Guid, List<VideoComment>>();
            var meta = new Dictionary<Guid, (string Title, string Channel, Guid ChannelId, string YoutubeVideoId)>();
            foreach (var c in threads)
            {
                if (c.Video is null) continue;
                if (channelId.HasValue && c.Video.ChannelId != channelId.Value) continue;
                if (s.Length > 0 && !((c.Text ?? string.Empty).ToLowerInvariant().Contains(s)
                    || (c.Author ?? string.Empty).ToLowerInvariant().Contains(s)
                    || (c.Video.Title ?? string.Empty).ToLowerInvariant().Contains(s))) continue;
                if (blocked.IsHidden(c)) continue;
                if (hiddenIds.Contains(c.Id)) continue;
                if (!byVideo.TryGetValue(c.VideoId, out var list)) byVideo[c.VideoId] = list = new List<VideoComment>();
                list.Add(c);
                meta[c.VideoId] = (c.Video.Title ?? c.Video.YouTubeVideoId, c.Video.Channel?.Name ?? string.Empty, c.Video.ChannelId, c.Video.YouTubeVideoId);
            }
            var rows = new List<ForumVideoDto>();
            var watchedIds = new HashSet<Guid>(await _db.PlaybackProgress.AsNoTracking()
                .Where(p => p.IsCompleted && byVideo.Keys.Contains(p.VideoId))
                .Select(p => p.VideoId).ToListAsync(ct));
            foreach (var (videoId, items) in byVideo)
            {
                var m = meta[videoId];
                int replies = items.Sum(t => replyGroups.TryGetValue(t.YouTubeCommentId, out var n) ? n : 0);
                int unread = items.Count(t => !readIds.Contains(t.Id));
                if (hideRead && unread == 0) continue;
                DateTimeOffset? last = null;
                foreach (var t in items)
                {
                    var tt = t.PublishedAtUtc ?? t.FetchedAtUtc;
                    if (last is null || tt > last) last = tt;
                }
                rows.Add(new ForumVideoDto(videoId, m.Title, m.Channel, m.ChannelId, items.Count, replies, unread, last, watchedIds.Contains(videoId), m.YoutubeVideoId));
            }
            var key = (sort ?? "active").Trim().ToLowerInvariant();
            IEnumerable<ForumVideoDto> sorted = key switch
            {
                "new" => rows.OrderByDescending(v => v.LastActivityAtUtc),
                "threads" => rows.OrderByDescending(v => v.ThreadCount).ThenByDescending(v => v.LastActivityAtUtc),
                _ => rows.OrderByDescending(v => v.LastActivityAtUtc),
            };
            var list2 = sorted.ToList();
            var pageItems = list2.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            return Ok(new { items = pageItems, page, pageSize, total = list2.Count });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Forum videos failed");
            throw;
        }
    }

    /// <summary>Marks every thread of one video read.</summary>
    [HttpPost("videos/{videoId:guid}/read")]
    public async Task<ActionResult<object>> MarkVideoRead(Guid videoId, CancellationToken ct)
    {
        var ids = await _db.VideoComments.AsNoTracking()
            .Where(c => c.VideoId == videoId && c.ParentYouTubeCommentId == null)
            .Select(c => c.Id).ToListAsync(ct);
        if (ids.Count == 0) throw new KeyNotFoundException($"Video {videoId} has no threads.");
        // NOTE: CommentReadStates has no VideoId; match in memory instead.
        var have = new HashSet<Guid>(await _db.CommentReadStates.AsNoTracking()
            .Select(r => r.VideoCommentId).ToListAsync(ct));
        var now = DateTimeOffset.UtcNow;
        int added = 0;
        foreach (var id in ids)
        {
            if (have.Contains(id)) continue;
            _db.CommentReadStates.Add(new CommentReadState { VideoCommentId = id, ReadAtUtc = now });
            added++;
        }
        await _db.SaveChangesAsync(ct);
        return Ok(new { marked = added });
    }
}

/// <summary>Percentile tiers over per-channel comment volume.</summary>
public static class CommentRanker
{
    public static string? TierFor(int rankOneBased, int totalAuthors, int commentCount)
    {
        if (totalAuthors <= 0 || rankOneBased < 1 || commentCount < 5) return null;
        double p = (double)rankOneBased / totalAuthors;
        if (p <= 0.01) return "top1";
        if (p <= 0.05) return "top5";
        if (p <= 0.10) return "top10";
        return null;
    }
}
