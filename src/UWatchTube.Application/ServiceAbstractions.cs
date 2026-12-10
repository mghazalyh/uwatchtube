using UWatchTube.Domain;

namespace UWatchTube.Application;

public interface IStorageService
{
    string MediaRoot { get; }
    string TempRoot { get; }
    string ToAbsolute(string relativePath);
    string VideoAbsolutePath(string storageKey, string youtubeVideoId, string fileName = "video.mp4");
    Task EnsureChannelDirectoryAsync(string storageKey, CancellationToken ct = default);
    Task EnsureVideoDirectoryAsync(string storageKey, string youtubeVideoId, CancellationToken ct = default);
    Task<string> NewTempFileAsync(string extension, CancellationToken ct = default);
    Task MoveTempToFinalAsync(string tempPath, string relativeFinalPath, CancellationToken ct = default);
    bool FinalExists(string relativePath);
    /// <summary>Throws when the verified media root is not safe to write to.</summary>
    void EnsureWritable();
    Task CleanupOldTempFilesAsync(TimeSpan maxAge, CancellationToken ct = default);
}

public interface ISettingsService
{
    Task<UWatchTubeOptions> GetAsync(CancellationToken ct = default);
    Task UpdateAsync(IDictionary<string, string?> values, CancellationToken ct = default);
    Task<string?> GetValueAsync(string key, CancellationToken ct = default);
}

public sealed record ClaimedJob(Guid JobId, JobType Type, Guid? ChannelId, Guid? VideoId, string? PayloadJson, int AttemptCount, string? DedupeKey);

public interface IJobQueue
{
    Task<Guid> EnqueueAsync(JobType type, int priority = 0, string? dedupeKey = null, Guid? channelId = null, Guid? videoId = null, string? payloadJson = null, int maxAttempts = 5, CancellationToken ct = default);
    Task<ClaimedJob?> ClaimNextAsync(string workerInstance, CancellationToken ct = default);
    /// <summary>
    /// Claim next job restricted to <paramref name="onlyTypes"/> and/or excluding
    /// <paramref name="excludeTypes"/>. Used to reserve capacity (e.g. live recordings).
    /// </summary>
    Task<ClaimedJob?> ClaimNextAsync(string workerInstance, IReadOnlyCollection<JobType>? onlyTypes, IReadOnlyCollection<JobType>? excludeTypes, CancellationToken ct = default);
    Task HeartbeatAsync(Guid jobId, double progressPercent = double.NaN, string? progressText = null, CancellationToken ct = default);
    Task CompleteAsync(Guid jobId, bool success, string? error = null, bool retry = false, TimeSpan? retryDelay = null, CancellationToken ct = default);
    /// <summary>Park a job until infrastructure recovers. Unlike a normal
    /// retry this does not consume an attempt: storage outages are not the
    /// job's fault. The storage monitor wakes these jobs on recovery.</summary>
    Task DeferAsync(Guid jobId, string reason, TimeSpan delay, CancellationToken ct = default);
    Task<bool> HasActiveJobAsync(string dedupeKey, CancellationToken ct = default);
    Task RequestCancelAsync(Guid jobId, CancellationToken ct = default);
    Task<bool> IsCancellationRequestedAsync(Guid jobId, CancellationToken ct = default);
    Task AppendLogAsync(Guid jobId, string level, string message, string? dataJson = null, CancellationToken ct = default);
}

public interface IToolDiscovery
{
    ToolStatus YtDlp { get; }
    ToolStatus Ffmpeg { get; }
    ToolStatus Ffprobe { get; }
    DateTimeOffset? LastRefreshedAtUtc { get; }
    DateTimeOffset? LastRefreshAttemptAtUtc { get; }
    string? LastRefreshError { get; }
    Task RefreshAsync(CancellationToken ct = default);
    /// <summary>Refresh only when stale; single-flight. Never called on a
    /// diagnostics request thread (the warmup service owns scheduling).</summary>
    Task EnsureFreshAsync(TimeSpan maxAge, CancellationToken ct = default);
}

public sealed record ThumbnailResult(
    bool Success,
    string? RelativePath,
    string? ContentType,
    long? FileSizeBytes,
    string? Error,
    bool FilePreexisted);

public interface IThumbnailService
{
    /// <summary>
    /// Idempotent fetch-and-store for a video thumbnail. Safe to run repeatedly;
    /// never redownloads the video itself. Returns success only when a valid
    /// image file exists and the database record reflects it.
    /// </summary>
    Task<ThumbnailResult> FetchAndStoreAsync(Guid videoId, string? jobId = null, CancellationToken ct = default);
}

public sealed record ToolStatus(string Name, string ResolvedPath, bool Found, string? Version);
