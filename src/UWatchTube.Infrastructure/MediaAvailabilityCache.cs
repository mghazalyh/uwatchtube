using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure;

/// <summary>
/// Cached media-availability counts. The naive implementation stat'ed every
/// video and thumbnail over SMB inside GET /diagnostics, which can take tens
/// of seconds under load. This refreshes off the request path and exposes the
/// last successful snapshot (with its age).
/// </summary>
public sealed class MediaAvailabilityCache
{
    private readonly object _gate = new();
    public long Downloaded { get; private set; }
    public int MediaMissing { get; private set; }
    public int ThumbnailMissing { get; private set; }
    public int ThumbnailFailed { get; private set; }
    public DateTimeOffset? RefreshedAtUtc { get; private set; }
    public bool HasValue => RefreshedAtUtc is not null;

    public void Set(long downloaded, int mediaMissing, int thumbMissing, int thumbFailed)
    {
        lock (_gate)
        {
            Downloaded = downloaded;
            MediaMissing = mediaMissing;
            ThumbnailMissing = thumbMissing;
            ThumbnailFailed = thumbFailed;
            RefreshedAtUtc = DateTimeOffset.UtcNow;
        }
    }
}

public sealed class MediaAvailabilityRefreshService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly MediaAvailabilityCache _cache;
    private readonly ILogger<MediaAvailabilityRefreshService> _logger;

    public MediaAvailabilityRefreshService(IServiceScopeFactory scopes, MediaAvailabilityCache cache, ILogger<MediaAvailabilityRefreshService> logger)
    {
        _scopes = scopes; _cache = cache; _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await RefreshAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _logger.LogDebug(ex, "media availability refresh failed"); }
            try { await Task.Delay(TimeSpan.FromMinutes(10), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IStorageService>();
        var health = scope.ServiceProvider.GetRequiredService<IStorageHealth>().Snapshot;
        long downloaded = await db.Videos.LongCountAsync(v => v.IsDownloaded, ct);
        if (!health.IsWritable)
        {
            _cache.Set(downloaded, 0, 0, 0);
            return;
        }
        var videos = await db.Videos.AsNoTracking()
            .Select(v => new { v.RelativeVideoPath, v.RelativeThumbnailPath, v.ThumbnailState })
            .Take(10000).ToListAsync(ct);
        int mediaMissing = 0, thumbMissing = 0, thumbFailed = 0;
        foreach (var v in videos)
        {
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(v.RelativeVideoPath))
            {
                try { if (!System.IO.File.Exists(storage.ToAbsolute(v.RelativeVideoPath))) mediaMissing++; }
                catch { mediaMissing++; }
            }
            if (string.IsNullOrWhiteSpace(v.RelativeThumbnailPath)) thumbMissing++;
            else
            {
                try { if (!System.IO.File.Exists(storage.ToAbsolute(v.RelativeThumbnailPath))) thumbMissing++; }
                catch { thumbMissing++; }
            }
            if (v.ThumbnailState == ThumbnailState.Failed || v.ThumbnailState == ThumbnailState.Missing) thumbFailed++;
        }
        _cache.Set(downloaded, mediaMissing, thumbMissing, thumbFailed);
    }
}
