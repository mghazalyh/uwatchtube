namespace UWatchTube.Domain;

public sealed class Channel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string YouTubeChannelId { get; set; } = string.Empty;
    public string? Handle { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? ThumbnailUrl { get; set; }
    public string? UploadsPlaylistId { get; set; }
    public string StorageKey { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    /// <summary>
    /// Active subscription. Removing a subscription sets this false (and stops
    /// monitoring) while preserving downloaded videos and required metadata.
    /// </summary>
    public bool IsSubscribed { get; set; } = true;
    public bool MonitorUploads { get; set; } = true;
    public bool MonitorLive { get; set; } = true;
    public DateTimeOffset AddedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastScanAtUtc { get; set; }
    public DateTimeOffset? LastSuccessfulScanAtUtc { get; set; }
    public DateTimeOffset? LastLiveCheckAtUtc { get; set; }
    public DateTimeOffset? LastKnownVideoPublishedAtUtc { get; set; }
    public string? LastError { get; set; }
    /// <summary>True for channels auto-created by a Reco import so the UI can
    /// distinguish them from manually disabled/unsubscribed channels. They are
    /// never enabled for scanning or monitoring.</summary>
    public bool IsRecoPlaceholder { get; set; }

    public ICollection<Video> Videos { get; set; } = new List<Video>();
}

public sealed class Video
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string YouTubeVideoId { get; set; } = string.Empty;
    public Guid ChannelId { get; set; }
    public Channel? Channel { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public DateTimeOffset? PublishedAtUtc { get; set; }
    public DateTimeOffset DiscoveredAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DownloadedAtUtc { get; set; }
    public long? DurationSeconds { get; set; }
    public long? ViewCount { get; set; }
    public long? LikeCount { get; set; }
    public long? CommentCount { get; set; }
    public VideoType VideoType { get; set; } = VideoType.Unknown;
    public string? LiveStatus { get; set; }
    public DateTimeOffset? ScheduledStartAtUtc { get; set; }
    public DateTimeOffset? ActualLiveStartAtUtc { get; set; }
    public DateTimeOffset? ActualLiveEndAtUtc { get; set; }
    /// <summary>Provider availability ("public", "private", "subscriber_only", …).</summary>
    public string? Availability { get; set; }
    /// <summary>When lifecycle metadata was last successfully refreshed.</summary>
    public DateTimeOffset? MetadataRefreshedAtUtc { get; set; }
    /// <summary>When reconciliation should next revisit this unresolved video.</summary>
    public DateTimeOffset? NextMetadataRefreshAtUtc { get; set; }
    public int MetadataRefreshAttempts { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string? MimeType { get; set; }
    public long? FileSizeBytes { get; set; }
    public string? RelativeVideoPath { get; set; }
    public string? RelativeThumbnailPath { get; set; }
    public ThumbnailState ThumbnailState { get; set; } = ThumbnailState.Pending;
    public string? ThumbnailLastError { get; set; }
    public DateTimeOffset? ThumbnailUpdatedAtUtc { get; set; }
    public bool HasCaptions { get; set; }
    public string? PreferredCaptionLanguage { get; set; }
    /// <summary>Last time caption tracks were attempted (success or
    /// truthfully-absent). Drives backfill spacing for captionless videos.</summary>
    public DateTimeOffset? LastCaptionAttemptAtUtc { get; set; }
    public bool IsDownloaded { get; set; }
    public bool IsDuplicate { get; set; }
    public Guid? DuplicateOfVideoId { get; set; }
    public Video? DuplicateOfVideo { get; set; }
    public double? DuplicateScore { get; set; }
    public DuplicateState DuplicateState { get; set; } = DuplicateState.Unknown;
    public string DownloadState { get; set; } = "Pending";
    public string ProcessingState { get; set; } = "Pending";
    /// <summary>True when the recording was interrupted (stream died) but the
    /// preserved partial was finalized as a playable video.</summary>
    public bool IsPartialCapture { get; set; }
    /// <summary>Why the capture is partial (e.g. the YouTube removal error).</summary>
    public string? CaptureNote { get; set; }
    /// <summary>Provenance for rows created outside channel scanning, e.g. "reco".</summary>
    public string? ImportedFrom { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public ICollection<Caption> Captions { get; set; } = new List<Caption>();
    public ICollection<VideoAdSegment> AdSegments { get; set; } = new List<VideoAdSegment>();
    public ICollection<VideoComment> Comments { get; set; } = new List<VideoComment>();
    public PlaybackProgress? PlaybackProgress { get; set; }
}

public sealed class Caption
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid VideoId { get; set; }
    public Video? Video { get; set; }
    public string Language { get; set; } = "en";
    public CaptionKind Kind { get; set; } = CaptionKind.Unknown;
    public string? RelativePath { get; set; }
    public string? RawText { get; set; }
    public string? NormalizedText { get; set; }
    public string? NormalizedHash { get; set; }
    public string? MinHashSignature { get; set; }
    public int WordCount { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Auto-detected ad/read segment (repeat-detected sponsor, intro or
/// outro). Replaced on every re-detection; consumed by clients to auto-skip.</summary>
public sealed class VideoAdSegment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid VideoId { get; set; }
    public Video? Video { get; set; }
    public double StartSeconds { get; set; }
    public double EndSeconds { get; set; }
    /// <summary>intro | sponsor | outro.</summary>
    public string Kind { get; set; } = "sponsor";
    public double Confidence { get; set; }
    /// <summary>repeat (cross-video shingle match).</summary>
    public string Source { get; set; } = "repeat";
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class VideoComment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid VideoId { get; set; }
    public Video? Video { get; set; }
    public string YouTubeCommentId { get; set; } = string.Empty;
    public string? ParentYouTubeCommentId { get; set; }
    public string Author { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public long LikeCount { get; set; }
    public DateTimeOffset? PublishedAtUtc { get; set; }
    public DateTimeOffset FetchedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>YouTube author channel id (snippet.authorChannelId.value), when known.</summary>
    public string? AuthorChannelId { get; set; }
}

/// <summary>User read-state for a comment thread. Row presence means read;
/// deleting the row marks unread. Survives restarts and devices.</summary>
public sealed class CommentReadState
{
    public Guid VideoCommentId { get; set; }
    public VideoComment? VideoComment { get; set; }
    public DateTimeOffset ReadAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>User-hidden comment thread. Row presence means hidden.</summary>
public sealed class CommentHiddenState
{
    public Guid VideoCommentId { get; set; }
    public VideoComment? VideoComment { get; set; }
    public DateTimeOffset HiddenAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Marked friend: rendered in red everywhere, with an activity page.</summary>
public sealed class CommentFriend
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? AuthorChannelId { get; set; }
    public string AuthorName { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class BlockedCommentAuthor
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>Robust identity; null when blocked from a comment that lacked it.</summary>
    public string? AuthorChannelId { get; set; }
    public string AuthorName { get; set; } = string.Empty;
    public string? Reason { get; set; }
    /// <summary>YouTube-side report outcome: Applied | SkippedNoOAuth | Failed:...</summary>
    public string YouTubeReportStatus { get; set; } = "SkippedNoOAuth";
    public DateTimeOffset BlockedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public Guid? FirstSeenVideoId { get; set; }
}

public sealed class Playlist
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public ICollection<PlaylistItem> Items { get; set; } = new List<PlaylistItem>();
}

public sealed class PlaylistItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PlaylistId { get; set; }
    public Playlist? Playlist { get; set; }
    public Guid VideoId { get; set; }
    public Video? Video { get; set; }
    public DateTimeOffset AddedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class PlaybackProgress
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid VideoId { get; set; }
    public Video? Video { get; set; }
    public double PositionSeconds { get; set; }
    public double DurationSeconds { get; set; }
    public double Percentage { get; set; }
    public bool IsCompleted { get; set; }
    public DateTimeOffset? FirstPlayedAtUtc { get; set; }
    public DateTimeOffset? LastPlayedAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>When this watch was mirrored to YouTube (null = not yet).</summary>
    public DateTimeOffset? YouTubeSyncedAtUtc { get; set; }
    /// <summary>Last mirror failure reason (cleared on success).</summary>
    public string? YouTubeSyncError { get; set; }
    public int YouTubeSyncAttempts { get; set; }
}

/// <summary>Persistent admission record for a Reco import attempt. Drives the
/// daily allowance and survives restarts.</summary>
public sealed class RecoImportAdmission
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string YouTubeVideoId { get; set; } = string.Empty;
    public Guid? LocalVideoId { get; set; }
    public Guid? JobId { get; set; }
    public DateTimeOffset AcceptedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>admitted | existing | failed</summary>
    public string State { get; set; } = "admitted";
    public string? Error { get; set; }
}

public sealed class Job
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public JobType Type { get; set; }
    public JobStatus Status { get; set; } = JobStatus.Queued;
    public int Priority { get; set; }
    public string? DedupeKey { get; set; }
    public Guid? ChannelId { get; set; }
    public Guid? VideoId { get; set; }
    public string? PayloadJson { get; set; }
    public double ProgressPercent { get; set; }
    public string? ProgressText { get; set; }
    public int AttemptCount { get; set; }
    public int MaxAttempts { get; set; } = 5;
    public DateTimeOffset? NextAttemptAtUtc { get; set; }
    public bool CancellationRequested { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? QueuedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public DateTimeOffset? HeartbeatAtUtc { get; set; }
    public string? WorkerInstance { get; set; }
    public string? LastError { get; set; }

    public ICollection<JobLog> Logs { get; set; } = new List<JobLog>();
}

public sealed class JobLog
{
    public long Id { get; set; }
    public Guid JobId { get; set; }
    public Job? Job { get; set; }
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
    public string Level { get; set; } = "Information";
    public string Message { get; set; } = string.Empty;
    public string? DataJson { get; set; }
}

public sealed class ApplicationSetting
{
    public string Key { get; set; } = string.Empty;
    public string? Value { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class SystemEvent
{
    public long Id { get; set; }
    public string Type { get; set; } = string.Empty;
    public SystemEventLevel Level { get; set; } = SystemEventLevel.Info;
    public string Message { get; set; } = string.Empty;
    public string? DataJson { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
