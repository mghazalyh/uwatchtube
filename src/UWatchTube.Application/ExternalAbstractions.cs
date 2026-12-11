using UWatchTube.Domain;

namespace UWatchTube.Application;

public sealed record ChannelInfo(
    string YouTubeChannelId,
    string Name,
    string? Handle,
    string? Description,
    string? ThumbnailUrl,
    string? UploadsPlaylistId);

public sealed record PlaylistVideo(string YouTubeVideoId, DateTimeOffset? PublishedAtUtc, string? Title);

public sealed record YouTubeVideoDetails(
    string YouTubeVideoId,
    string Title,
    string? Description,
    DateTimeOffset? PublishedAtUtc,
    long? DurationSeconds,
    long? ViewCount,
    long? LikeCount,
    long? CommentCount,
    string? LiveStatus,
    string? ThumbnailUrl,
    DateTimeOffset? ScheduledStartAtUtc = null,
    DateTimeOffset? ActualStartAtUtc = null,
    DateTimeOffset? ActualEndAtUtc = null,
    string? Availability = null);

public sealed record YouTubeComment(
    string YouTubeCommentId,
    string Author,
    string Text,
    long LikeCount,
    DateTimeOffset? PublishedAtUtc,
    IReadOnlyList<YouTubeComment>? Replies = null,
    int TotalReplyCount = 0,
    string? AuthorChannelId = null);

public interface IYouTubeApiClient
{
    Task<ChannelInfo> GetChannelAsync(string channelIdOrHandleOrUrl, CancellationToken ct = default);
    Task<IReadOnlyList<PlaylistVideo>> GetRecentUploadsAsync(string uploadsPlaylistId, int maxResults, CancellationToken ct = default);
    Task<IReadOnlyList<YouTubeVideoDetails>> GetVideoDetailsAsync(IReadOnlyList<string> videoIds, CancellationToken ct = default);
    Task<IReadOnlyList<YouTubeComment>> GetTopCommentsAsync(string youtubeVideoId, int maxResults, CancellationToken ct = default);
    Task<IReadOnlyList<YouTubeComment>> GetCommentRepliesAsync(string topLevelYouTubeCommentId, int maxResults, CancellationToken ct = default);
    /// <summary>Reports a comment as spam on YouTube. Requires OAuth
    /// (YOUTUBE_OAUTH_ACCESS_TOKEN); without a token returns
    /// (false, "SkippedNoOAuth"). Local blocking always applies regardless.</summary>
    Task<(bool Attempted, string Status)> TryReportSpamAsync(string youtubeCommentId, CancellationToken ct = default);
}

public sealed record VideoProbeResult(
    bool Found,
    string? YouTubeVideoId,
    string? Title,
    string? LiveStatus,
    bool IsLive,
    DateTimeOffset? ActualStartTime,
    string? ChannelId,
    string? ChannelName,
    long? DurationSeconds = null,
    string? Availability = null);

public sealed record DownloadProgress(
    double Percent,
    long? DownloadedBytes,
    long? TotalBytes,
    string? Speed,
    string? Eta,
    string? Filename);

public sealed record DownloadResult(
    bool Success,
    string? FilePath,
    long? FileSizeBytes,
    long? DurationSeconds,
    int ExitCode,
    string? Error,
    bool Canceled)
{
    /// <summary>Live-capture strategy that produced this result: "FromStart" or "CurrentPoint".</summary>
    public string? LiveCaptureMode { get; init; }
    /// <summary>True when the stream died mid-capture but usable media was
    /// preserved on disk. The file must be validated (ffprobe) before use.</summary>
    public bool PartialCapture { get; init; }
}

public interface IYtDlpService
{
    Task<VideoProbeResult> ProbeAsync(string videoUrl, CancellationToken ct = default);
    Task<DownloadResult> DownloadAsync(string videoUrl, string tempFilePath, string? format, IProgress<DownloadProgress>? progress, CancellationToken ct = default);
    Task<VideoProbeResult> ProbeLiveAsync(string channelLiveUrl, CancellationToken ct = default);
    Task<DownloadResult> RecordLiveAsync(string videoUrl, string tempFilePath, IProgress<DownloadProgress>? progress, Action<string>? onLiveMode = null, CancellationToken ct = default);
    Task<IReadOnlyList<CaptionDownload>> DownloadCaptionsAsync(string videoUrl, string targetDir, string? language, CancellationToken ct = default);
    /// <summary>Checks whether a video is actually downloadable right now
    /// (playable formats exist). Distinguishes "not yet" (processing,
    /// network) from "never" (members-only, private, removed) via Error.</summary>
    Task<(bool Available, string? Error)> CheckVodAvailableAsync(string youtubeVideoId, CancellationToken ct = default);
}

public sealed record CaptionDownload(string Language, string Kind, string FilePath);

/// <summary>Local speech-to-text fallback (whisper.cpp): transcribes our own
/// downloaded media file when YouTube won't hand over subtitles (PO/429
/// walls). Returns the absolute path of a timestamped VTT, or null.</summary>
public interface IWhisperService
{
    Task<string?> TranscribeToVttAsync(string mediaFileAbs, string outputDir, CancellationToken ct = default);
}

/// <summary>Repeat-read ad detection over stored captions: spans of wording
/// recurring across a channel's videos (sponsor reads, intros, outros).
/// Pure matching, no external calls. Returns stored segment count.</summary>
public interface IAdSegmentDetector
{
    Task<int> DetectAndStoreAsync(Guid videoId, CancellationToken ct = default);
}

public sealed record MediaProbeResult(
    bool Success,
    string? VideoCodec,
    string? AudioCodec,
    string? Container,
    int? Width,
    int? Height,
    double? DurationSeconds,
    long? FileSizeBytes,
    string? Error);

public sealed record TranscodeResult(bool Success, string? OutputPath, string? Error);

public interface IFfmpegService
{
    Task<MediaProbeResult> ProbeAsync(string filePath, CancellationToken ct = default);
    Task<TranscodeResult> EnsurePlaybackCompatibleAsync(string inputPath, string outputPath, CancellationToken ct = default);
    /// <summary>Lossless remux moving the moov atom first (faststart) so
    /// browsers start playback without fetching the file tail.</summary>
    Task<TranscodeResult> RemuxFaststartAsync(string inputPath, string outputPath, CancellationToken ct = default);
}

public interface ITranscriptProvider
{
    Task<string?> GetTranscriptAsync(Guid videoId, CancellationToken ct = default);
}

public sealed record DuplicateMatch(Guid VideoId, string Title, double Score, DuplicateState State);

public interface IDuplicateDetector
{
    Task<DuplicateMatch?> FindBestMatchAsync(Guid channelId, Guid newVideoId, string normalizedText, int wordCount, uint[] signature, double duplicateThreshold, double possibleThreshold, CancellationToken ct = default);
    /// <summary>Re-runs duplicate classification over stored captions (existing
    /// library), bounded per call. Used after caption-source improvements.</summary>
    Task<int> RecomputeStatesAsync(int max, CancellationToken ct = default);
}

// Future AI extension points (no implementation required for v1).
public interface IEmbeddingService
{
    Task<float[]?> EmbedAsync(string text, CancellationToken ct = default);
}

public interface IVideoSummarizer
{
    Task<string?> SummarizeAsync(string transcript, CancellationToken ct = default);
}

public interface IAiService : IEmbeddingService, IVideoSummarizer
{
}
