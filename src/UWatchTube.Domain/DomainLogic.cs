using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace UWatchTube.Domain;

public static class StoragePaths
{
    public static string NormalizeRelative(string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative))
            throw new ArgumentException("Relative path must not be empty.", nameof(relative));
        var normalized = relative.Replace('\\', '/').Trim().TrimStart('/');
        if (normalized.Contains(".."))
            throw new ArgumentException("Relative path must not contain '..'.", nameof(relative));
        if (Path.IsPathRooted(normalized))
            throw new ArgumentException("Relative path must not be rooted.", nameof(relative));
        foreach (var c in Path.GetInvalidPathChars())
        {
            if (normalized.Contains(c))
                throw new ArgumentException($"Relative path contains invalid character.", nameof(relative));
        }
        return normalized;
    }

    public static string VideoRelativePath(string storageKey, string youtubeVideoId, string fileName = "video.mp4")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(youtubeVideoId);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        SanitizeId(storageKey, nameof(storageKey));
        SanitizeId(youtubeVideoId, nameof(youtubeVideoId));
        SanitizeFileName(fileName);
        return $"{storageKey}/{youtubeVideoId}/{fileName}";
    }

    public static string ThumbnailRelativePath(string storageKey, string youtubeVideoId)
        => VideoRelativePath(storageKey, youtubeVideoId, "thumbnail.jpg");

    public static string CaptionRelativePath(string storageKey, string youtubeVideoId, string language)
    {
        SanitizeId(language, nameof(language));
        return VideoRelativePath(storageKey, youtubeVideoId, $"captions.{language}.vtt");
    }

    public static string MetadataRelativePath(string storageKey, string youtubeVideoId)
        => VideoRelativePath(storageKey, youtubeVideoId, "metadata.json");

    public static string ThumbnailRelativePathForExtension(string storageKey, string youtubeVideoId, string extension)
    {
        if (string.IsNullOrWhiteSpace(extension) || !extension.StartsWith('.'))
            throw new ArgumentException("Extension must start with '.'.", nameof(extension));
        return VideoRelativePath(storageKey, youtubeVideoId, "thumbnail" + extension.ToLowerInvariant());
    }

    public static string ToAbsolute(string mediaRoot, string relative)
    {
        if (string.IsNullOrWhiteSpace(mediaRoot))
            throw new ArgumentException("Media root required.", nameof(mediaRoot));
        var rel = NormalizeRelative(relative);
        var combined = Path.GetFullPath(Path.Combine(mediaRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
        var rootFull = Path.GetFullPath(mediaRoot);
        if (!combined.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Path traversal detected: resolved path escapes media root.");
        return combined;
    }

    public static void SanitizeId(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Value required.", paramName);
        if (value.Contains('/') || value.Contains('\\') || value.Contains(".."))
            throw new ArgumentException($"Value '{paramName}' must not contain path separators.", paramName);
        foreach (var c in Path.GetInvalidFileNameChars())
        {
            if (value.Contains(c))
                throw new ArgumentException($"Value '{paramName}' contains invalid character.", paramName);
        }
    }

    public static void SanitizeFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            throw new ArgumentException("File name required.", nameof(fileName));
        if (fileName.Contains('/') || fileName.Contains('\\'))
            throw new ArgumentException("File name must not contain separators.", nameof(fileName));
        foreach (var c in Path.GetInvalidFileNameChars())
        {
            if (fileName.Contains(c))
                throw new ArgumentException("File name contains invalid character.", nameof(fileName));
        }
    }

    public static string SanitizeFileNameForStorage(string desired, string fallback = "file")
    {
        if (string.IsNullOrWhiteSpace(desired))
            return fallback;
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars());
        var sb = new StringBuilder(desired.Length);
        foreach (var ch in desired)
        {
            if (invalid.Contains(ch) || ch == '/' || ch == '\\')
                sb.Append('_');
            else
                sb.Append(ch);
        }
        var result = sb.ToString().Trim().Trim('.');
        return string.IsNullOrWhiteSpace(result) ? fallback : result;
    }
}

/// <summary>
/// Minimum-duration policy. Eligibility is always derived from the video's
/// DurationSeconds plus the current setting, so lowering the setting later
/// automatically re-admits videos (no irreversible skip state).
/// Rule: duration &lt; minimum → skip; duration == minimum → allow.
/// </summary>
public static class DurationPolicy
{
    public const int DefaultMinimumSeconds = 720;

    /// <summary>Listing eligibility (Library/History/counts). Unknown duration
    /// is not evidence of shortness, live videos are exempt, and interrupted
    /// partial captures are always shown (what was recorded must stay viewable).</summary>
    public static bool IsListEligible(long? durationSeconds, int minimumSeconds, bool isLive, bool isPartialCapture = false)
    {
        if (minimumSeconds <= 0) return true;
        if (isLive) return true;
        if (isPartialCapture) return true;
        if (durationSeconds is null) return true;
        return durationSeconds.Value >= minimumSeconds;
    }

    /// <summary>Download eligibility. Unknown duration must be resolved via
    /// metadata first (returns false until then); live videos are exempt.</summary>
    public static bool IsDownloadEligible(long? durationSeconds, int minimumSeconds, bool isLive)
    {
        if (minimumSeconds <= 0) return true;
        if (isLive) return true;
        if (durationSeconds is null) return false;
        return durationSeconds.Value >= minimumSeconds;
    }

    public static string FormatDuration(long totalSeconds)
        => $"{totalSeconds / 60}m {totalSeconds % 60:00}s";

    public static string FormatMinimum(int minimumSeconds)
        => minimumSeconds < 60 ? $"{minimumSeconds}s" : $"{minimumSeconds / 60}m";

    public static string SkipMessage(long durationSeconds, int minimumSeconds)
        => $"Skipped: video is {FormatDuration(durationSeconds)}; minimum duration is {FormatMinimum(minimumSeconds)}.";
}

public static class JobDedupeKeys
{    public static string ScanChannel(Guid channelId) => $"scan-channel:{channelId:N}";
    public static string DownloadVideo(Guid videoId) => $"download-video:{videoId:N}";
    public static string RecordLive(string youtubeVideoId) => $"record-live:{youtubeVideoId}";
    public static string Captions(Guid videoId) => $"captions:{videoId:N}";
    public static string Duplicate(Guid videoId) => $"duplicate:{videoId:N}";
    public static string Thumbnail(Guid videoId) => $"thumbnail:{videoId:N}";
    public static string ScanAll() => "scan-all-channels";
    public static string MonitorLive(Guid channelId) => $"monitor-live:{channelId:N}";
    public static string FetchLiveVod(string youtubeVideoId) => $"fetch-live-vod:{youtubeVideoId}";
    public static string RepairFaststart(Guid videoId) => $"repair-faststart:{videoId:N}";
    public static string MediaRetention(DateTimeOffset now) => $"media-retention:{now:yyyyMMdd}";
    public static string YouTubeSync(Guid videoId) => $"youtube-sync:{videoId:N}";
}

public static class JobRetryPolicy
{
    public static TimeSpan DelayForAttempt(int attemptCount, TimeSpan? baseDelay = null, TimeSpan? maxDelay = null)
    {
        var baseD = baseDelay ?? TimeSpan.FromSeconds(30);
        var max = maxDelay ?? TimeSpan.FromHours(4);
        if (attemptCount < 1) attemptCount = 1;
        var exponent = Math.Min(attemptCount - 1, 10);
        var seconds = baseD.TotalSeconds * Math.Pow(2, exponent);
        // Deterministic jitter based on attempt to keep tests stable (no Random).
        var jitterFactor = 1.0 + (((attemptCount * 37) % 20) / 100.0); // 1.00-1.19
        seconds *= jitterFactor;
        seconds = Math.Min(seconds, max.TotalSeconds);
        return TimeSpan.FromSeconds(seconds);
    }

    public static bool ShouldRetry(int attemptCount, int maxAttempts) => attemptCount < maxAttempts;

    public static DateTimeOffset NextAttemptAtUtc(int attemptCount, DateTimeOffset now, TimeSpan? baseDelay = null)
        => now + DelayForAttempt(attemptCount, baseDelay);
}

public static class ScanSchedule
{
    public static DateTimeOffset NextScanAt(DateTimeOffset? lastScanAtUtc, TimeSpan interval, DateTimeOffset now)
    {
        if (interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(interval), "Interval must be positive.");
        if (lastScanAtUtc is null)
            return now;
        var next = lastScanAtUtc.Value + interval;
        return next <= now ? now : next;
    }

    public static bool IsDue(DateTimeOffset? lastScanAtUtc, TimeSpan interval, DateTimeOffset now)
    {
        if (interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(interval));
        if (lastScanAtUtc is null) return true;
        return (now - lastScanAtUtc.Value) >= interval;
    }

    /// <summary>
    /// After restart, run a single catch-up scan if any channel is overdue, rather than
    /// enqueueing one job per missed interval.
    /// </summary>
    public static bool NeedsCatchUpScan(IEnumerable<DateTimeOffset?> lastScans, TimeSpan interval, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(lastScans);
        return lastScans.Any(last => IsDue(last, interval, now));
    }
}

public static class PlaybackProgressCalculator
{
    public static double ClampPosition(double positionSeconds, double durationSeconds)
    {
        if (double.IsNaN(positionSeconds) || double.IsInfinity(positionSeconds) || positionSeconds < 0)
            return 0;
        if (double.IsNaN(durationSeconds) || double.IsInfinity(durationSeconds) || durationSeconds <= 0)
            return Math.Min(positionSeconds < 0 ? 0 : positionSeconds, 0);
        if (positionSeconds > durationSeconds)
            return durationSeconds;
        return positionSeconds;
    }

    public static double Percentage(double positionSeconds, double durationSeconds)
    {
        if (durationSeconds <= 0 || double.IsNaN(durationSeconds) || double.IsInfinity(durationSeconds))
            return 0;
        var clamped = ClampPosition(positionSeconds, durationSeconds);
        var pct = clamped / durationSeconds;
        if (pct < 0) return 0;
        if (pct > 1) return 1;
        return pct;
    }

    public static bool IsCompleted(double percentage, double threshold)
    {
        if (threshold <= 0 || threshold > 1)
            throw new ArgumentOutOfRangeException(nameof(threshold), "Threshold must be in (0,1].");
        if (percentage < 0 || percentage > 1) return false;
        return percentage >= threshold;
    }
}

public static class TranscriptNormalizer
{
    private static readonly Regex BracketMarker = new(@"\[[^\]]*\]|\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        var s = text.Normalize(NormalizationForm.FormC);
        s = BracketMarker.Replace(s, " ");
        s = s.ToLowerInvariant();
        // Remove punctuation for comparison but keep letters/digits/whitespace.
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (char.IsLetterOrDigit(ch) || char.IsWhiteSpace(ch))
                sb.Append(ch);
            else
                sb.Append(' ');
        }
        s = Whitespace.Replace(sb.ToString(), " ").Trim();
        return s;
    }

    public static string Sha256Hex(string normalized)
    {
        ArgumentNullException.ThrowIfNull(normalized);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static IReadOnlyList<string> Tokenize(string normalized)
    {
        if (string.IsNullOrWhiteSpace(normalized))
            return Array.Empty<string>();
        return normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    public static string StripVttToText(string? vtt)
    {
        if (string.IsNullOrWhiteSpace(vtt))
            return string.Empty;
        var lines = vtt.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        var sb = new StringBuilder();
        string? prev = null;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("NOTE", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("STYLE", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.Contains("-->")) continue; // timestamp
            if (System.Text.RegularExpressions.Regex.IsMatch(line, @"^\d+$")) continue; // cue number
            if (line.StartsWith("<") && line.EndsWith(">")) continue;
            // Remove inline tags like <c>...</c>, <00:00:00.000>
            line = Regex.Replace(line, @"<[^>]+>", " ");
            line = Whitespace.Replace(line, " ").Trim();
            if (line.Length == 0) continue;
            // Dedupe consecutive repeated auto-caption lines.
            if (prev != null && string.Equals(prev, line, StringComparison.OrdinalIgnoreCase))
                continue;
            prev = line;
            sb.AppendLine(line);
        }
        return sb.ToString().Trim();
    }
}

public static class MinHash
{
    public const int DefaultComponents = 128;
    public const int ShingleSize = 5;

    public static string[] Shingles(IReadOnlyList<string> words, int shingleSize = ShingleSize)
    {
        if (words.Count < shingleSize)
            return words.Count == 0 ? Array.Empty<string>() : new[] { string.Join(" ", words) };
        var result = new string[words.Count - shingleSize + 1];
        for (int i = 0; i < result.Length; i++)
            result[i] = string.Join(" ", words.Skip(i).Take(shingleSize));
        return result;
    }

    public static IReadOnlyList<string> TrimEdges(IReadOnlyList<string> words, double trimFraction = 0.05)
    {
        if (words.Count == 0) return words;
        int trim = (int)Math.Floor(words.Count * trimFraction);
        if (trim * 2 >= words.Count) return words;
        return words.Skip(trim).Take(words.Count - trim * 2).ToList();
    }

    private static uint Hash32(string s, uint seed)
    {
        // FNV-1a with seed mixing (deterministic, no runtime randomization).
        unchecked
        {
            uint h = 2166136261u ^ seed;
            foreach (var b in Encoding.UTF8.GetBytes(s))
            {
                h ^= b;
                h *= 16777619u;
            }
            h ^= h >> 13;
            h *= 0x5bd1e995u;
            h ^= h >> 15;
            return h;
        }
    }

    public static uint[] Signature(IReadOnlyList<string> words, int components = DefaultComponents, int shingleSize = ShingleSize, bool trimEdges = true)
    {
        if (components <= 0) throw new ArgumentOutOfRangeException(nameof(components));
        var effective = trimEdges ? TrimEdges(words) : words;
        var shingles = Shingles(effective, shingleSize);
        var sig = new uint[components];
        if (shingles.Length == 0)
            return sig;
        for (int i = 0; i < components; i++)
        {
            uint min = uint.MaxValue;
            uint seed = (uint)(0x9E3779B9u + i * 0x85EBCA6Bu);
            foreach (var sh in shingles)
            {
                var h = Hash32(sh, seed);
                if (h < min) min = h;
            }
            sig[i] = min;
        }
        return sig;
    }

    public static double Similarity(uint[] a, uint[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 0;
        int equal = 0;
        for (int i = 0; i < a.Length; i++)
            if (a[i] == b[i]) equal++;
        return (double)equal / a.Length;
    }

    public static string Encode(uint[] sig) => string.Join(",", sig);
    public static uint[] Decode(string? encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded)) return Array.Empty<uint>();
        return encoded.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(p => uint.TryParse(p, out var v) ? v : 0u).ToArray();
    }

    public static bool LengthCandidate(int wordsA, int wordsB, double minRatio = 0.60)
    {
        if (wordsA <= 0 || wordsB <= 0) return false;
        var ratio = (double)Math.Min(wordsA, wordsB) / Math.Max(wordsA, wordsB);
        return ratio >= minRatio;
    }
}

public sealed class MediaProbeInfo
{
    public string? VideoCodec { get; set; }
    public string? AudioCodec { get; set; }
    public string? Container { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
}

public static class MediaCompatibility
{
    private static readonly HashSet<string> CompatibleVideo = new(StringComparer.OrdinalIgnoreCase) { "h264", "avc", "hevc", "h265", "av1", "vp9" };
    private static readonly HashSet<string> CompatibleAudio = new(StringComparer.OrdinalIgnoreCase) { "aac", "mp3", "opus", "ac3", "eac3" };

    public static bool NeedsTranscode(MediaProbeInfo? probe)
    {
        if (probe is null) return true; // cannot verify -> treat as needing work/validation
        // Prefer H.264+AAC but accept other browser-playable codecs without transcode.
        var videoOk = probe.VideoCodec != null && CompatibleVideo.Contains(NormalizeCodec(probe.VideoCodec));
        var audioOk = probe.AudioCodec == null || CompatibleAudio.Contains(NormalizeCodec(probe.AudioCodec));
        // Only force transcode for truly incompatible codecs (e.g., av01s? no, av1 ok). Force for unknown video.
        if (!videoOk) return true;
        return !audioOk;
    }

    public static bool PreferH264(MediaProbeInfo? probe)
    {
        if (probe is null) return false;
        var v = probe.VideoCodec == null ? string.Empty : NormalizeCodec(probe.VideoCodec);
        return !v.Equals("h264", StringComparison.OrdinalIgnoreCase) && !v.Equals("avc", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeCodec(string codec)
    {
        codec = codec.Trim().ToLowerInvariant();
        if (codec.StartsWith("avc1")) return "h264";
        if (codec.StartsWith("mp4a")) return "aac";
        if (codec.StartsWith("hev1") || codec.StartsWith("hvc1")) return "hevc";
        return codec;
    }
}
