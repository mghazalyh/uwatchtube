using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure.Reco;

/// <summary>Recommendation feed: authenticated homepage → Data API enrichment
/// → 14-day filter → newest-first, with a scoped metadata cache. Library
/// state is always re-read from the database so a fresh import is never
/// served as NEW from a stale cache.</summary>
public sealed class RecoFeedService
{
    private readonly RecoYouTubeClient _client;
    private readonly IYouTubeApiClient _yt;
    private readonly UWatchTubeDbContext _db;
    private readonly ISettingsService _settings;
    private readonly ILogger<RecoFeedService> _logger;

    private static readonly SemaphoreSlim RefreshGate = new(1, 1);
    private static List<Enriched> _cache = new();
    private static DateTimeOffset _cacheGeneratedAt = DateTimeOffset.MinValue;
    private static string _cacheKey = string.Empty;

    private sealed record Enriched(
        string YouTubeVideoId, string Title, string? ChannelTitle, string? ChannelId,
        DateTimeOffset? PublishedAtUtc, long? DurationSeconds, long? ViewCount);

    public RecoFeedService(RecoYouTubeClient client, IYouTubeApiClient yt,
        UWatchTubeDbContext db, ISettingsService settings, ILogger<RecoFeedService> logger)
    {
        _client = client;
        _yt = yt;
        _db = db;
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public sealed record RecoMeta(bool Enabled, bool CookiesPresent, int MaxAgeDays, int ImportCapPerDay);

    public async Task<RecoMeta> MetaAsync(CancellationToken ct)
    {
        var opts = await _settings.GetAsync(ct);
        return new RecoMeta(opts.RecoFeedEnabled, await _client.CookiesPresentAsync(ct),
            opts.RecoMaxAgeDays, opts.RecoImportCapPerDay);
    }

    public async Task<RecoFeedResult> GetAsync(int limit, bool refresh, CancellationToken ct = default)
    {
        var opts = await _settings.GetAsync(ct);
        if (!opts.RecoFeedEnabled)
            throw new RecoException("feature_disabled", "The Reco feed is disabled.", 403);

        limit = Math.Clamp(limit, 1, Math.Clamp(opts.RecoFeedMaxItems, 1, 100));
        var maxAge = Math.Max(1, opts.RecoMaxAgeDays);
        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromDays(maxAge);
        var cacheKey = $"{maxAge}|{opts.YouTubeCookiesFile}";

        List<Enriched> enriched;
        DateTimeOffset generatedAt;
        bool fromCache;
        var fresh = refresh || _cache.Count == 0 || cacheKey != _cacheKey
            || DateTimeOffset.UtcNow - _cacheGeneratedAt >= TimeSpan.FromMinutes(Math.Max(1, opts.RecoFeedCacheMinutes));
        if (!fresh)
        {
            enriched = _cache; generatedAt = _cacheGeneratedAt; fromCache = true;
        }
        else
        {
            await RefreshGate.WaitAsync(ct);
            try
            {
                // Another request may have refreshed while we waited.
                if (!refresh && _cache.Count > 0 && cacheKey == _cacheKey
                    && DateTimeOffset.UtcNow - _cacheGeneratedAt < TimeSpan.FromMinutes(Math.Max(1, opts.RecoFeedCacheMinutes)))
                {
                    enriched = _cache; generatedAt = _cacheGeneratedAt; fromCache = true;
                }
                else
                {
                    (enriched, generatedAt) = await FetchAndEnrichAsync(ct);
                    _cache = enriched;
                    _cacheGeneratedAt = generatedAt;
                    _cacheKey = cacheKey;
                    fromCache = false;
                }
            }
            finally { RefreshGate.Release(); }
        }

        // Apply the age boundary on every response (cached snapshots age out).
        var nowCutoff = DateTimeOffset.UtcNow - TimeSpan.FromDays(maxAge);
        var withinAge = enriched
            .Where(e => e.PublishedAtUtc is not null && e.PublishedAtUtc.Value >= nowCutoff
                        && e.PublishedAtUtc.Value <= DateTimeOffset.UtcNow.AddMinutes(10))
            .OrderByDescending(e => e.PublishedAtUtc)
            .ThenBy(e => e.YouTubeVideoId, StringComparer.Ordinal)
            .ToList();

        // Never recommend channels already in the library's channel list
        // (subscribed, manually added, or previously created by an import).
        withinAge = await WithoutKnownChannelsAsync(withinAge, ct);
        var eligible = withinAge.Take(limit).ToList();

        var items = await WithLibraryStateAsync(eligible, ct);
        _ = cutoff;
        return new RecoFeedResult(items, generatedAt, DateTimeOffset.UtcNow, fromCache, maxAge);
    }

    private async Task<(List<Enriched>, DateTimeOffset)> FetchAndEnrichAsync(CancellationToken ct)
    {
        var (candidates, _) = await _client.GetHomeCandidatesAsync(ct);
        if (candidates.Count == 0)
        {
            _logger.LogWarning("Reco homepage returned no video candidates");
            throw new RecoException("feed_empty",
                "YouTube's homepage returned no videos for this account right now.", 502);
        }
        var ids = candidates.Select(c => c.YouTubeVideoId).Distinct().Take(100).ToList();
        var byId = new Dictionary<string, YouTubeVideoDetails>(StringComparer.Ordinal);
        foreach (var chunk in ids.Chunk(50))
        {
            var batch = await _yt.GetVideoDetailsAsync(chunk, ct);
            foreach (var d in batch) byId[d.YouTubeVideoId] = d;
        }
        var enriched = new List<Enriched>();
        foreach (var cand in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (!byId.TryGetValue(cand.YouTubeVideoId, out var d)) continue;
            if (!string.IsNullOrEmpty(d.LiveStatus)
                && !string.Equals(d.LiveStatus, "none", StringComparison.OrdinalIgnoreCase))
                continue; // live/upcoming are not importable recommendations
            enriched.Add(new Enriched(d.YouTubeVideoId, d.Title, cand.ChannelTitle,
                cand.ChannelId, d.PublishedAtUtc, d.DurationSeconds, d.ViewCount));
        }
        _logger.LogInformation("Reco feed: {Candidates} candidates, {Enriched} enriched", candidates.Count, enriched.Count);
        return (enriched, DateTimeOffset.UtcNow);
    }

    /// <summary>Drop recommendations whose channel already exists in the
    /// Channels table. Prefers the homepage channel id; falls back to an exact
    /// name match for entries that omit the browse id.</summary>
    private async Task<List<Enriched>> WithoutKnownChannelsAsync(List<Enriched> items, CancellationToken ct)
    {
        if (items.Count == 0) return items;
        var ids = items.Select(i => i.ChannelId).Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!).Distinct().ToList();
        var titles = items.Select(i => i.ChannelTitle).Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var knownIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var knownNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (ids.Count > 0)
        {
            foreach (var cid in await _db.Channels.AsNoTracking()
                         .Where(c => ids.Contains(c.YouTubeChannelId))
                         .Select(c => c.YouTubeChannelId).ToListAsync(ct))
                knownIds.Add(cid);
        }
        if (titles.Count > 0)
        {
            var lowered = titles.Select(t => t.ToLowerInvariant()).ToList();
            foreach (var name in await _db.Channels.AsNoTracking()
                         .Where(c => lowered.Contains(c.Name.ToLower()))
                         .Select(c => c.Name).ToListAsync(ct))
                knownNames.Add(name);
        }
        var kept = items.Where(i =>
                !(i.ChannelId is not null && knownIds.Contains(i.ChannelId))
                && !(i.ChannelTitle is not null && knownNames.Contains(i.ChannelTitle)))
            .ToList();
        if (kept.Count != items.Count)
            _logger.LogInformation("Reco: excluded {Count} items from known channels", items.Count - kept.Count);
        return kept;
    }

    private async Task<IReadOnlyList<RecoFeedItem>> WithLibraryStateAsync(
        IReadOnlyList<Enriched> items, CancellationToken ct)
    {
        if (items.Count == 0) return Array.Empty<RecoFeedItem>();
        var ids = items.Select(i => i.YouTubeVideoId).ToList();
        var rows = await _db.Videos.AsNoTracking()
            .Where(v => ids.Contains(v.YouTubeVideoId))
            .Select(v => new { v.Id, v.YouTubeVideoId, v.IsDownloaded, v.DownloadState, v.ProcessingState, v.RelativeVideoPath })
            .ToListAsync(ct);
        var byYt = rows.GroupBy(r => r.YouTubeVideoId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var localIds = rows.Select(r => r.Id).ToList();
        var activeJobs = await _db.Jobs.AsNoTracking()
            .Where(j => j.Type == JobType.DownloadVideo && j.VideoId != null
                && localIds.Contains(j.VideoId.Value)
                && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running || j.Status == JobStatus.RetryWaiting))
            .Select(j => new { j.VideoId, j.Id })
            .ToListAsync(ct);
        var jobByVideo = activeJobs.GroupBy(j => j.VideoId!.Value).ToDictionary(g => g.Key, g => g.First().Id);

        var result = new List<RecoFeedItem>(items.Count);
        foreach (var i in items)
        {
            byYt.TryGetValue(i.YouTubeVideoId, out var row);
            string state;
            if (row is null) state = "absent";
            else if (string.Equals(row.DownloadState, "Downloaded", StringComparison.OrdinalIgnoreCase)
                     && row.IsDownloaded) state = "ready";
            else if (string.Equals(row.DownloadState, "Failed", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(row.ProcessingState, "Failed", StringComparison.OrdinalIgnoreCase)) state = "failed";
            else if (string.Equals(row.DownloadState, "Downloading", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(row.DownloadState, "QueuedForDownload", StringComparison.OrdinalIgnoreCase)) state = "downloading";
            else if (string.Equals(row.ProcessingState, "ProcessingAssets", StringComparison.OrdinalIgnoreCase)) state = "processing";
            else state = "queued";
            result.Add(new RecoFeedItem(
                i.YouTubeVideoId, i.Title, i.ChannelTitle, i.ChannelId,
                $"https://i.ytimg.com/vi/{i.YouTubeVideoId}/hqdefault.jpg",
                i.PublishedAtUtc, i.DurationSeconds, i.ViewCount,
                row is not null, state, row?.Id,
                row is not null && jobByVideo.TryGetValue(row.Id, out var jid) ? jid : null));
        }
        return result;
    }
}
