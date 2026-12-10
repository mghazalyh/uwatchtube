using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using UWatchTube.Api.Dtos;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.Api.Controllers;

[ApiController]
[Route("api/v1/playlists")]
public sealed class PlaylistsController : ControllerBase
{
    private readonly UWatchTubeDbContext _db;
    private readonly ILogger<PlaylistsController> _logger;

    public PlaylistsController(UWatchTubeDbContext db, ILogger<PlaylistsController> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<PlaylistDto>>> List(CancellationToken ct)
    {
        try
        {
            var playlists = await _db.Playlists.AsNoTracking().OrderBy(p => p.Name).ToListAsync(ct);
            var result = new List<PlaylistDto>();
            foreach (var p in playlists)
                result.Add(await ToDtoAsync(p, ct));
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "List playlists failed");
            throw;
        }
    }

    [HttpPost]
    public async Task<ActionResult<PlaylistDto>> Create([FromBody] CreatePlaylistRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        if (string.IsNullOrWhiteSpace(req.Name))
            throw new ArgumentException("Playlist name is required.");
        var name = req.Name.Trim();
        if (name.Length > 256) throw new ArgumentException("Playlist name must be 256 characters or fewer.");
        try
        {
            var playlist = new Playlist { Name = name, Description = req.Description?.Trim() };
            _db.Playlists.Add(playlist);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Created playlist {Playlist} {Name}", playlist.Id, name);
            return CreatedAtAction(nameof(Get), new { id = playlist.Id }, await ToDtoAsync(playlist, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Create playlist failed");
            throw;
        }
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<PlaylistDetailDto>> Get(
        Guid id, [FromQuery] string sort = "uploadDate", [FromQuery] string direction = "desc",
        CancellationToken ct = default)
    {
        var playlist = await _db.Playlists.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null) throw new KeyNotFoundException($"Playlist {id} not found.");
        var meta = await ToDtoAsync(playlist, ct);
        var items = await GetSortedItemsAsync(id, sort, direction, ct);
        return Ok(new PlaylistDetailDto(meta, items));
    }

    [HttpPut("{id:guid}")]
    public async Task<ActionResult<PlaylistDto>> Update(Guid id, [FromBody] UpdatePlaylistRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        try
        {
            var playlist = await _db.Playlists.FirstOrDefaultAsync(p => p.Id == id, ct);
            if (playlist is null) throw new KeyNotFoundException($"Playlist {id} not found.");
            if (req.Name is not null)
            {
                if (string.IsNullOrWhiteSpace(req.Name)) throw new ArgumentException("Playlist name must not be empty.");
                if (req.Name.Trim().Length > 256) throw new ArgumentException("Playlist name must be 256 characters or fewer.");
                playlist.Name = req.Name.Trim();
            }
            if (req.Description is not null)
                playlist.Description = string.IsNullOrWhiteSpace(req.Description) ? null : req.Description.Trim();
            playlist.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Updated playlist {Playlist}", id);
            return Ok(await ToDtoAsync(playlist, ct));
        }
        catch (Exception ex) when (ex is not KeyNotFoundException && ex is not ArgumentException)
        {
            _logger.LogError(ex, "Update playlist failed for {Id}", id);
            throw;
        }
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var playlist = await _db.Playlists.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null) throw new KeyNotFoundException($"Playlist {id} not found.");
        _db.Playlists.Remove(playlist);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Deleted playlist {Playlist}", id);
        return NoContent();
    }

    [HttpPost("{id:guid}/videos")]
    public async Task<ActionResult<object>> AddVideo(Guid id, [FromBody] AddPlaylistVideoRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        try
        {
            var playlist = await _db.Playlists.FirstOrDefaultAsync(p => p.Id == id, ct);
            if (playlist is null) throw new KeyNotFoundException($"Playlist {id} not found.");
            var videoExists = await _db.Videos.AnyAsync(v => v.Id == req.VideoId, ct);
            if (!videoExists) throw new KeyNotFoundException($"Video {req.VideoId} not found.");
            var existing = await _db.PlaylistItems.FirstOrDefaultAsync(i => i.PlaylistId == id && i.VideoId == req.VideoId, ct);
            if (existing is not null)
                return Ok(new { added = false, message = "Video is already in the playlist." });
            _db.PlaylistItems.Add(new PlaylistItem { PlaylistId = id, VideoId = req.VideoId });
            playlist.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Added video {Video} to playlist {Playlist}", req.VideoId, id);
            return CreatedAtAction(nameof(Get), new { id }, new { added = true });
        }
        catch (Exception ex) when (ex is not KeyNotFoundException)
        {
            _logger.LogError(ex, "Add video to playlist failed {Playlist} {Video}", id, req?.VideoId);
            throw;
        }
    }

    [HttpDelete("{id:guid}/videos/{videoId:guid}")]
    public async Task<IActionResult> RemoveVideo(Guid id, Guid videoId, CancellationToken ct)
    {
        var item = await _db.PlaylistItems.FirstOrDefaultAsync(i => i.PlaylistId == id && i.VideoId == videoId, ct);
        if (item is null) throw new KeyNotFoundException("Video is not in the playlist.");
        _db.PlaylistItems.Remove(item);
        var playlist = await _db.Playlists.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is not null)
        {
            playlist.UpdatedAtUtc = DateTimeOffset.UtcNow;
        }
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Removed video {Video} from playlist {Playlist}", videoId, id);
        return NoContent();
    }

    private async Task<PlaylistDto> ToDtoAsync(Playlist playlist, CancellationToken ct)
    {
        var itemCount = await _db.PlaylistItems.CountAsync(i => i.PlaylistId == playlist.Id, ct);
        var videoIds = await _db.PlaylistItems.Where(i => i.PlaylistId == playlist.Id).Select(i => i.VideoId).ToListAsync(ct);
        int watched = 0;
        long totalSeconds = 0;
        if (videoIds.Count > 0)
        {
            watched = await _db.PlaybackProgress.CountAsync(p => videoIds.Contains(p.VideoId) && p.IsCompleted, ct);
            var durations = await _db.Videos.Where(v => videoIds.Contains(v.Id)).Select(v => v.DurationSeconds).ToListAsync(ct);
            totalSeconds = durations.Where(d => d.HasValue).Sum(d => d!.Value);
        }
        return new PlaylistDto(playlist.Id, playlist.Name, playlist.Description, itemCount, watched, totalSeconds,
            playlist.CreatedAtUtc, playlist.UpdatedAtUtc);
    }

    private async Task<IReadOnlyList<VideoListDto>> GetSortedItemsAsync(Guid playlistId, string sort, string direction, CancellationToken ct)
    {
        var videoIds = await _db.PlaylistItems.Where(i => i.PlaylistId == playlistId).Select(i => i.VideoId).ToListAsync(ct);
        if (videoIds.Count == 0) return Array.Empty<VideoListDto>();
        // Portable in-memory sort (Sqlite cannot order by DateTimeOffset server-side).
        var videos = await _db.Videos
            .Include(v => v.Channel).Include(v => v.DuplicateOfVideo).Include(v => v.PlaybackProgress)
            .AsNoTracking().Where(v => videoIds.Contains(v.Id)).Take(1000).ToListAsync(ct);
        bool asc = direction.Equals("asc", StringComparison.OrdinalIgnoreCase);
        IEnumerable<Video> sorted = sort.ToLowerInvariant() switch
        {
            "progress" => asc
                ? videos.OrderBy(v => v.PlaybackProgress?.Percentage ?? 0).ThenBy(v => v.PublishedAtUtc)
                : videos.OrderByDescending(v => v.PlaybackProgress?.Percentage ?? 0).ThenByDescending(v => v.PublishedAtUtc),
            _ => asc ? videos.OrderBy(v => v.PublishedAtUtc) : videos.OrderByDescending(v => v.PublishedAtUtc),
        };
        return sorted.Select(v => DtoMapper.ToListDto(v, v.PlaybackProgress)).ToList();
    }
}
