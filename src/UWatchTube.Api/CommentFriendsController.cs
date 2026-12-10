using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using UWatchTube.Api.Dtos;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.Api.Controllers;

/// <summary>
/// Marked friends: rendered in red everywhere, with a cross-video activity page.
/// </summary>
[ApiController]
[Route("api/v1/comments/friends")]
public sealed class CommentFriendsController : ControllerBase
{
    private readonly UWatchTubeDbContext _db;
    private readonly ILogger<CommentFriendsController> _logger;

    public CommentFriendsController(UWatchTubeDbContext db, ILogger<CommentFriendsController> logger)
    {
        _db = db; _logger = logger;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<CommentFriendDto>>> List(CancellationToken ct)
    {
        var rows = await _db.CommentFriends.AsNoTracking().OrderBy(f => f.AuthorName).Take(1000).ToListAsync(ct);
        return Ok(rows.Select(f => new CommentFriendDto(f.Id, f.AuthorChannelId, f.AuthorName, f.CreatedAtUtc)).ToList());
    }

    [HttpPost]
    public async Task<ActionResult<object>> Add([FromBody] AddFriendRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var name = (req.AuthorName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("AuthorName is required.");
        if (name.Length > 256) name = name[..256];
        var channelId = string.IsNullOrWhiteSpace(req.AuthorChannelId) ? null : req.AuthorChannelId.Trim();
        CommentFriend? row = null;
        if (channelId is not null)
            row = await _db.CommentFriends.FirstOrDefaultAsync(f => f.AuthorChannelId == channelId, ct);
        row ??= await _db.CommentFriends.FirstOrDefaultAsync(f => f.AuthorChannelId == null && f.AuthorName == name, ct);
        if (row is null)
        {
            row = new CommentFriend { AuthorChannelId = channelId, AuthorName = name, CreatedAtUtc = DateTimeOffset.UtcNow };
            _db.CommentFriends.Add(row);
            await _db.SaveChangesAsync(ct);
        }
        else if (channelId is not null && row.AuthorChannelId is null)
        {
            row.AuthorChannelId = channelId;
            await _db.SaveChangesAsync(ct);
        }
        _logger.LogInformation("Marked friend {Author}", name);
        return Ok(new { id = row.Id, authorName = row.AuthorName });
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Remove(Guid id, CancellationToken ct)
    {
        var row = await _db.CommentFriends.FirstOrDefaultAsync(f => f.Id == id, ct);
        if (row is null) throw new KeyNotFoundException($"Friend {id} not found.");
        _db.CommentFriends.Remove(row);
        await _db.SaveChangesAsync(ct);
        return NoContent();
    }
}
