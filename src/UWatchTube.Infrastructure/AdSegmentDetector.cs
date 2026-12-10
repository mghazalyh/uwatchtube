using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure;

/// <summary>Repeat-read ad detection: a video's caption wording that recurs
/// across sibling videos (same sponsor read / intro / outro) becomes
/// timestamped skip segments. Runs right after captions land (yt-dlp or
/// Whisper alike); history window rolls, so new copy is learned after ~2
/// sightings with zero maintenance. No external calls, ever.</summary>
public sealed class AdSegmentDetector : IAdSegmentDetector
{
    private readonly UWatchTubeDbContext _db;
    private readonly IStorageService _storage;
    private readonly UWatchTubeOptions _opts;
    private readonly ILogger<AdSegmentDetector> _logger;

    /// <summary>History window: recent captioned siblings per channel.</summary>
    private const int HistoryVideos = 15;

    public AdSegmentDetector(UWatchTubeDbContext db, IStorageService storage,
        IOptions<UWatchTubeOptions> opts, ILogger<AdSegmentDetector> logger)
    {
        _db = db;
        _storage = storage;
        _opts = opts?.Value ?? throw new ArgumentNullException(nameof(opts));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<int> DetectAndStoreAsync(Guid videoId, CancellationToken ct = default)
    {
        if (!_opts.AdSegmentsEnabled) return 0;
        var video = await _db.Videos.Include(v => v.Channel)
            .FirstOrDefaultAsync(v => v.Id == videoId, ct);
        if (video?.Channel is null) return 0;
        if (video.IsPartialCapture) return 0;

        var own = await BestCaptionAsync(videoId, ct);
        if (own is null) return 0;
        List<AdSegmentMath.Cue> cues;
        try
        {
            var abs = _storage.ToAbsolute(own.RelativePath!);
            var vtt = await File.ReadAllTextAsync(abs, ct);
            cues = AdSegmentMath.ParseVttCues(vtt);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ad detection skipped for {YtId}: VTT unreadable", video.YouTubeVideoId);
            return 0;
        }
        if (cues.Count == 0) return 0;

        // History: recent captioned siblings (best English row each).
        var siblingIds = await _db.Videos.AsNoTracking()
            .Where(v => v.ChannelId == video.ChannelId && v.Id != videoId && !v.IsPartialCapture)
            .OrderByDescending(v => v.DownloadedAtUtc)
            .Select(v => v.Id)
            .Take(HistoryVideos * 2)
            .ToListAsync(ct);
        var history = new HashSet<string>(StringComparer.Ordinal);
        int historyVideos = 0;
        foreach (var sid in siblingIds)
        {
            if (historyVideos >= HistoryVideos) break;
            var row = await _db.Captions.AsNoTracking()
                .Where(c => c.VideoId == sid && c.NormalizedText != null)
                .OrderBy(c => c.Kind == CaptionKind.Manual ? 0 : c.Kind == CaptionKind.Automatic ? 1 : 2)
                .Select(c => c.NormalizedText!)
                .FirstOrDefaultAsync(ct);
            if (string.IsNullOrWhiteSpace(row)) continue;
            foreach (var s in AdSegmentMath.ShingleSet(
                TranscriptNormalizer.Tokenize(TranscriptNormalizer.Normalize(row))))
                history.Add(s);
            historyVideos++;
        }
        if (historyVideos == 0)
        {
            _logger.LogInformation("Ad detection: no captioned siblings for {YtId} yet", video.YouTubeVideoId);
            return 0;
        }

        var spans = AdSegmentMath.FindRepeatSpans(cues, history);
        var old = await _db.AdSegments.Where(s => s.VideoId == videoId).ToListAsync(ct);
        _db.AdSegments.RemoveRange(old);
        double duration = video.DurationSeconds is > 0 ? video.DurationSeconds.Value
            : cues.Count > 0 ? cues[^1].EndSeconds : 0;
        int stored = 0;
        foreach (var span in spans)
        {
            var kind = span.StartSeconds < 30 ? "intro"
                : duration > 0 && span.EndSeconds > duration - 30 ? "outro" : "sponsor";
            _db.AdSegments.Add(new VideoAdSegment
            {
                VideoId = videoId,
                StartSeconds = Math.Round(span.StartSeconds, 1),
                EndSeconds = Math.Round(span.EndSeconds, 1),
                Kind = kind,
                Confidence = Math.Round(Math.Min(0.95, 0.6 + 0.3 * span.Density + (span.EndSeconds - span.StartSeconds >= 60 ? 0.1 : 0)), 2),
                Source = "repeat",
            });
            stored++;
        }
        await _db.SaveChangesAsync(ct);
        if (stored > 0)
            _logger.LogInformation("Ad detection: {Count} segment(s) for {YtId} ({Kinds})",
                stored, video.YouTubeVideoId,
                string.Join(",", spans.Select(s => s.StartSeconds < 30 ? "intro" : duration > 0 && s.EndSeconds > duration - 30 ? "outro" : "sponsor").Distinct()));
        return stored;
    }

    private async Task<Caption?> BestCaptionAsync(Guid videoId, CancellationToken ct) =>
        await _db.Captions.AsNoTracking()
            .Where(c => c.VideoId == videoId && c.NormalizedText != null && c.RelativePath != null)
            .OrderBy(c => c.Kind == CaptionKind.Manual ? 0 : c.Kind == CaptionKind.Automatic ? 1 : 2)
            .FirstOrDefaultAsync(ct);
}
