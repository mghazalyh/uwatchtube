using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure;

/// <summary>Same-channel duplicate detection over caption transcripts.
/// Two-tier scoring: exact wording (MinHash 5-word shingles) plus a
/// drift-tolerant word-trigram Jaccard corroborated by duration, so
/// reuploads captured by different caption sources (YouTube vs Whisper with
/// its own wording) are still caught. Pure matching, no external calls.</summary>
public sealed class DuplicateDetector : IDuplicateDetector
{
    private readonly UWatchTubeDbContext _db;
    private readonly ILogger<DuplicateDetector> _logger;

    public DuplicateDetector(UWatchTubeDbContext db, ILogger<DuplicateDetector> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<DuplicateMatch?> FindBestMatchAsync(Guid channelId, Guid newVideoId, string normalizedText, int wordCount, uint[] signature, double duplicateThreshold, double possibleThreshold, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(normalizedText);
        ArgumentNullException.ThrowIfNull(signature);
        try
        {
            if (string.IsNullOrWhiteSpace(normalizedText) || wordCount == 0 || signature.Length == 0)
            {
                _logger.LogInformation("No transcript for video {Video}; skipping near-duplicate", newVideoId);
                return null;
            }
            var self = await _db.Videos.AsNoTracking()
                .Where(v => v.Id == newVideoId)
                .Select(v => new { v.DurationSeconds })
                .FirstOrDefaultAsync(ct);
            var ownGrams = DuplicateSimilarity.WordGrams(normalizedText);
            // Only same channel, earlier videos with captions. Date ordering is
            // applied in memory: Sqlite cannot translate DateTimeOffset
            // orderings server-side (same portability rule as list endpoints).
            var candidates = (await _db.Captions.AsNoTracking()
                .Include(c => c.Video)
                .Where(c => c.Video != null && c.Video.ChannelId == channelId && c.VideoId != newVideoId
                    && c.NormalizedText != null && c.MinHashSignature != null)
                .Take(500)
                .Select(c => new
                {
                    c.VideoId,
                    Title = c.Video!.Title,
                    c.NormalizedText,
                    c.MinHashSignature,
                    c.WordCount,
                    Duration = c.Video!.DurationSeconds,
                    PublishedAtUtc = c.Video!.PublishedAtUtc,
                    DiscoveredAtUtc = c.Video!.DiscoveredAtUtc,
                })
                .ToListAsync(ct))
                .OrderBy(c => c.PublishedAtUtc ?? c.DiscoveredAtUtc)
                .ToList();

            DuplicateMatch? best = null;
            foreach (var cand in candidates)
            {
                if (string.IsNullOrWhiteSpace(cand.NormalizedText) || string.IsNullOrWhiteSpace(cand.MinHashSignature))
                    continue;
                var durRatio = DuplicateSimilarity.DurationRatio(self?.DurationSeconds, cand.Duration);
                // Prefilter: either word counts are comparable (same-source) or
                // durations match (allows reuploads with a different ad insert).
                if (!MinHash.LengthCandidate(wordCount, cand.WordCount)
                    && durRatio < DuplicateSimilarity.DurationPrefilter)
                    continue;
                var candSig = MinHash.Decode(cand.MinHashSignature);
                if (candSig.Length != signature.Length) continue;
                var minHash = MinHash.Similarity(signature, candSig);
                var trigram = DuplicateSimilarity.Jaccard(ownGrams, DuplicateSimilarity.WordGrams(cand.NormalizedText));
                var verdict = DuplicateSimilarity.Decide(minHash, trigram, durRatio,
                    duplicateThreshold, possibleThreshold);
                if (best is null || verdict.Score > best.Score)
                {
                    best = new DuplicateMatch(cand.VideoId, cand.Title, verdict.Score, verdict.State);
                }
                // Duplicate is terminal: nothing can beat it.
                if (verdict.State == DuplicateState.Duplicate && verdict.Score >= 0.999) break;
            }
            if (best is null)
                return new DuplicateMatch(Guid.Empty, string.Empty, 0, DuplicateState.Unique);
            _logger.LogInformation("Duplicate check for {Video}: best {Score:F3} {State} vs {Match}",
                newVideoId, best.Score, best.State, best.VideoId);
            return best;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Duplicate detection failed for video {Video}", newVideoId);
            throw;
        }
    }

    /// <summary>Re-run classification across the existing library using the
    /// improved scoring. Processes in channel+publish order so "earlier" is
    /// stable; bounded per call like the other backfills.</summary>
    public async Task<int> RecomputeStatesAsync(int max, CancellationToken ct = default)
    {
        var opts = await _db.Settings.AsNoTracking()
            .Where(s => s.Key == "DuplicateThreshold" || s.Key == "PossibleDuplicateThreshold")
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        double dupT = 0.90, possT = 0.80;
        if (opts.TryGetValue("DuplicateThreshold", out var dv) &&
            double.TryParse(dv, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var dParsed)) dupT = dParsed;
        if (opts.TryGetValue("PossibleDuplicateThreshold", out var pv) &&
            double.TryParse(pv, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var pParsed)) possT = pParsed;

        // Targets: the most recently touched captioned videos, bounded per call.
        var targets = await _db.Videos.AsNoTracking()
            .Where(v => v.HasCaptions)
            .OrderByDescending(v => v.UpdatedAtUtc)
            .Take(max)
            .Select(v => new { v.Id, v.ChannelId, v.DurationSeconds, v.PublishedAtUtc, v.DiscoveredAtUtc })
            .ToListAsync(ct);
        if (targets.Count == 0) return 0;
        var channelIds = targets.Select(t => t.ChannelId).Distinct().ToList();
        var targetIds = targets.Select(t => t.Id).ToHashSet();

        // One pass: every captioned sibling in those channels (best track each).
        var rows = await _db.Captions.AsNoTracking()
            .Where(c => c.Video != null && channelIds.Contains(c.Video!.ChannelId)
                && c.NormalizedText != null && c.MinHashSignature != null)
            .Select(c => new
            {
                c.VideoId,
                ChannelId = c.Video!.ChannelId,
                Title = c.Video!.Title,
                c.NormalizedText,
                c.MinHashSignature,
                c.NormalizedHash,
                c.WordCount,
                c.Kind,
                Duration = c.Video!.DurationSeconds,
                PublishedAtUtc = c.Video!.PublishedAtUtc,
                DiscoveredAtUtc = c.Video!.DiscoveredAtUtc,
            })
            .ToListAsync(ct);
        var best = rows
            .GroupBy(r => r.VideoId)
            .ToDictionary(g => g.Key, g => g
                .OrderBy(r => r.Kind == CaptionKind.Manual ? 0 : r.Kind == CaptionKind.Automatic ? 1 : 2)
                .First());
        // Cache grams + signatures once (the N² blowup came from recomputing these).
        var grams = best.ToDictionary(kv => kv.Key, kv => DuplicateSimilarity.WordGrams(kv.Value.NormalizedText));
        var sigs = best.ToDictionary(kv => kv.Key, kv => MinHash.Decode(kv.Value.MinHashSignature));

        var states = new Dictionary<Guid, DuplicateMatch?>();
        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();
            if (!best.TryGetValue(target.Id, out var own))
            {
                states[target.Id] = null;
                continue;
            }
            DuplicateMatch? match = null;
            // Only EARLIER videos compare (published first, tie -> id), so a
            // reupload points at its original instead of a mutual pair.
            var targetWhen = target.PublishedAtUtc ?? target.DiscoveredAtUtc;
            foreach (var cand in best.Values
                         .Where(r => r.ChannelId == target.ChannelId && r.VideoId != target.Id)
                         .Where(r =>
                         {
                             var candWhen = r.PublishedAtUtc ?? r.DiscoveredAtUtc;
                             if (candWhen < targetWhen) return true;
                             if (candWhen > targetWhen) return false;
                             return string.CompareOrdinal(r.VideoId.ToString(), target.Id.ToString()) < 0;
                         })
                         .OrderBy(r => r.PublishedAtUtc ?? r.DiscoveredAtUtc))
            {
                // Exact transcript hash: definitive.
                if (!string.IsNullOrWhiteSpace(own.NormalizedHash) &&
                    string.Equals(own.NormalizedHash, cand.NormalizedHash, StringComparison.OrdinalIgnoreCase))
                {
                    match = new DuplicateMatch(cand.VideoId, cand.Title, 1.0, DuplicateState.Duplicate);
                    break;
                }
                var durRatio = DuplicateSimilarity.DurationRatio(target.DurationSeconds, cand.Duration);
                if (!MinHash.LengthCandidate(own.WordCount, cand.WordCount)
                    && durRatio < DuplicateSimilarity.DurationPrefilter)
                    continue;
                var cs = sigs[cand.VideoId];
                var os = sigs[target.Id];
                if (cs.Length != os.Length || os.Length == 0) continue;
                var minHash = MinHash.Similarity(os, cs);
                var trigram = DuplicateSimilarity.Jaccard(grams[target.Id], grams[cand.VideoId]);
                var verdict = DuplicateSimilarity.Decide(minHash, trigram, durRatio, dupT, possT);
                if (match is null || verdict.Score > match.Score)
                    match = new DuplicateMatch(cand.VideoId, cand.Title, verdict.Score, verdict.State);
                if (verdict.State == DuplicateState.Duplicate && verdict.Score >= 0.999) break;
            }
            states[target.Id] = match;
        }

        int changed = 0;
        var videos = await _db.Videos.Where(v => targetIds.Contains(v.Id)).ToListAsync(ct);
        foreach (var video in videos)
        {
            states.TryGetValue(video.Id, out var match);
            var state = match?.State ?? DuplicateState.Unique;
            var score = match?.Score;
            var matchId = match is null || match.VideoId == Guid.Empty ? (Guid?)null : match.VideoId;
            if (video.DuplicateState == state && video.DuplicateScore == score
                && video.DuplicateOfVideoId == matchId) continue;
            video.DuplicateState = state;
            video.IsDuplicate = state == DuplicateState.Duplicate;
            video.DuplicateScore = score;
            video.DuplicateOfVideoId = matchId;
            video.UpdatedAtUtc = DateTimeOffset.UtcNow;
            changed++;
        }
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Duplicate recompute: scanned {Scanned}, changed {Changed}", targets.Count, changed);
        return changed;
    }
}

public sealed class CaptionProcessor
{
    private readonly UWatchTubeDbContext _db;
    private readonly IStorageService _storage;
    private readonly ILogger<CaptionProcessor> _logger;

    public CaptionProcessor(UWatchTubeDbContext db, IStorageService storage, ILogger<CaptionProcessor> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task ProcessVttAsync(Guid videoId, string language, string kind, string vttContent, string relativePath, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(vttContent);
        try
        {
            var raw = TranscriptNormalizer.StripVttToText(vttContent);
            var normalized = TranscriptNormalizer.Normalize(raw);
            var hash = string.IsNullOrEmpty(normalized) ? null : TranscriptNormalizer.Sha256Hex(normalized);
            var words = TranscriptNormalizer.Tokenize(normalized);
            var sig = words.Count == 0 ? Array.Empty<uint>() : MinHash.Signature(words);
            var existing = await _db.Captions.FirstOrDefaultAsync(c => c.VideoId == videoId && c.Language == language, ct);
            if (existing is null)
            {
                _db.Captions.Add(new Caption
                {
                    VideoId = videoId, Language = language,
                    Kind = Enum.TryParse<CaptionKind>(kind, true, out var k) ? k : CaptionKind.Unknown,
                    RelativePath = relativePath, RawText = raw, NormalizedText = normalized,
                    NormalizedHash = hash, MinHashSignature = sig.Length == 0 ? null : MinHash.Encode(sig),
                    WordCount = words.Count
                });
            }
            else
            {
                existing.Kind = Enum.TryParse<CaptionKind>(kind, true, out var k2) ? k2 : existing.Kind;
                existing.RelativePath = relativePath;
                existing.RawText = raw;
                existing.NormalizedText = normalized;
                existing.NormalizedHash = hash;
                existing.MinHashSignature = sig.Length == 0 ? null : MinHash.Encode(sig);
                existing.WordCount = words.Count;
            }
            var video = await _db.Videos.FirstOrDefaultAsync(v => v.Id == videoId, ct);
            if (video is not null)
            {
                video.HasCaptions = words.Count > 0;
                video.PreferredCaptionLanguage = language;
                video.UpdatedAtUtc = DateTimeOffset.UtcNow;
            }
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Processed captions for video {Video} lang {Lang} words {Words}", videoId, language, words.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Caption processing failed for video {Video}", videoId);
            throw;
        }
    }
}

public sealed class DbTranscriptProvider : ITranscriptProvider
{
    private readonly UWatchTubeDbContext _db;
    public DbTranscriptProvider(UWatchTubeDbContext db) => _db = db ?? throw new ArgumentNullException(nameof(db));
    public async Task<string?> GetTranscriptAsync(Guid videoId, CancellationToken ct = default)
    {
        var cap = await _db.Captions.AsNoTracking()
            .Where(c => c.VideoId == videoId)
            .OrderBy(c => c.Kind == CaptionKind.Manual ? 0 : c.Kind == CaptionKind.Automatic ? 1 : 2)
            .FirstOrDefaultAsync(ct);
        return cap?.NormalizedText;
    }
}
