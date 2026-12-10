using UWatchTube.Domain;

namespace UWatchTube.Api.Dtos;

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, long Total);

public sealed record ChannelDto(
    Guid Id, string YouTubeChannelId, string? Handle, string Name, string? Description,
    string? ThumbnailUrl, string? UploadsPlaylistId, string StorageKey,
    bool IsEnabled, bool MonitorUploads, bool MonitorLive, bool IsSubscribed,
    DateTimeOffset AddedAtUtc, DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? LastScanAtUtc, DateTimeOffset? LastSuccessfulScanAtUtc,
    DateTimeOffset? LastLiveCheckAtUtc, DateTimeOffset? LastKnownVideoPublishedAtUtc, string? LastError,
    int DownloadedCount, int DuplicateCount, int UnwatchedCount,
    bool IsCurrentlyLive, Guid? LiveVideoId, string? LiveVideoYouTubeId, string? LiveVideoTitle, string? LiveVideoThumbnailUrl,
    string? CaptureState, string? CaptureMode, bool IsActuallyRecording,
    long? RecordingBytes, DateTimeOffset? RecordingStartedAtUtc, DateTimeOffset? RecordingHeartbeatAtUtc,
    string? CaptureError, DateTimeOffset? NextCaptureRetryAtUtc, int? CaptureAttemptCount);

public sealed record CreateChannelRequest(string Input, bool? MonitorUploads, bool? MonitorLive, bool? DownloadLatestNow);
public sealed record UpdateChannelRequest(string? Name, string? Handle, bool? IsEnabled, bool? MonitorUploads, bool? MonitorLive, string? Description, bool? IsSubscribed);
public sealed record BackfillRequest(int Count);

public sealed record PlaylistDto(
    Guid Id, string Name, string? Description, int VideoCount, int WatchedCount, long TotalDurationSeconds,
    DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc);
public sealed record PlaylistDetailDto(PlaylistDto Playlist, IReadOnlyList<VideoListDto> Items);
public sealed record CreatePlaylistRequest(string Name, string? Description);
public sealed record UpdatePlaylistRequest(string? Name, string? Description);
public sealed record AddPlaylistVideoRequest(Guid VideoId);

public sealed record VideoListDto(
    Guid Id, string YoutubeVideoId, string Title, string? Description,
    Guid ChannelId, string ChannelName, string? ChannelThumbnailUrl,
    DateTimeOffset? PublishedAtUtc, DateTimeOffset? DownloadedAtUtc,
    long? DurationSeconds, long? ViewCount, long? LikeCount, long? CommentCount,
    string VideoType, string? LiveStatus,
    string? ThumbnailUrl, string StreamUrl, string? CaptionsUrl,
    bool HasCaptions, bool IsDuplicate, string DuplicateState, double? DuplicateScore,
    DuplicateRefDto? DuplicateOf,
    double WatchPosition, double WatchPercentage, bool IsCompleted,
    long? FileSizeBytes, int? Width, int? Height, string? MimeType,
    string DownloadState, string ProcessingState,
    string ThumbnailState,
    bool IsCurrentlyLive, string? CaptureState, string? CaptureMode,
    long? RecordingBytes, DateTimeOffset? RecordingHeartbeatAtUtc, string? CaptureError,
    DateTimeOffset? RecordingStartedAtUtc, DateTimeOffset? NextCaptureRetryAtUtc, int? CaptureAttemptCount,
    DateTimeOffset? ActualLiveStartAtUtc, bool IsActuallyRecording,
    bool IsPartialCapture = false, string? CaptureNote = null,
    DateTimeOffset? LastPlayedAtUtc = null,
    bool MediaAvailable = false, string? MediaAvailabilityReason = null);

/// <summary>Truthful live-capture state for a video, derived from its latest RecordLiveStream job.</summary>
public sealed record LiveCaptureInfo(
    bool IsCurrentlyLive,
    string? CaptureState,
    string? CaptureMode,
    long? RecordingBytes,
    DateTimeOffset? RecordingHeartbeatAtUtc,
    string? CaptureError,
    DateTimeOffset? RecordingStartedAtUtc = null,
    DateTimeOffset? NextCaptureRetryAtUtc = null,
    int? CaptureAttemptCount = null,
    bool IsActuallyRecording = false);

public sealed record DuplicateRefDto(Guid Id, string Title, string YoutubeVideoId);
public sealed record CaptionDto(Guid Id, string Language, string Kind, string Url);
public sealed record VideoCommentDto(Guid Id, string Author, string Text, long LikeCount, DateTimeOffset? PublishedAtUtc, IReadOnlyList<VideoCommentDto> Replies, string? YoutubeCommentId = null, bool IsHidden = false, string? AuthorChannelId = null);

public sealed record StorageFileDto(string RelativePath, long SizeBytes, DateTimeOffset? ModifiedUtc);
public sealed record MultiFileVideoDto(Guid? VideoId, string? YoutubeVideoId, string? Title, IReadOnlyList<StorageFileDto> ExtraFiles);
public sealed record StorageAuditDto(IReadOnlyList<StorageFileDto> Orphans, IReadOnlyList<MultiFileVideoDto> MultiFile, IReadOnlyList<StorageFileDto> TempLeftovers, bool Truncated);

/// <summary>One side of a suspected-duplicate pair.</summary>
public sealed record DuplicateSideDto(Guid VideoId, string YoutubeVideoId, string Title,
    string ChannelName, Guid ChannelId, long? DurationSeconds, DateTimeOffset? PublishedAtUtc,
    bool IsCompleted = false);
public sealed record DuplicatePairDto(DuplicateSideDto A, DuplicateSideDto B,
    double Score, bool SameChannel, string? State = null);
public sealed record DuplicatesAuditDto(IReadOnlyList<DuplicatePairDto> Pairs, int ScannedVideos,
    long ComparedPairs, double MinScore, double DuplicateThreshold, double PossibleThreshold,
    bool Truncated, long TotalVideos = 0);
public sealed record DeleteStorageFileRequest(string? RelativePath);

public sealed record BlockedAuthorDto(Guid Id, string? AuthorChannelId, string AuthorName, string? Reason, string YouTubeReportStatus, DateTimeOffset BlockedAtUtc);
public sealed record BlockAuthorRequest(string? AuthorChannelId, string? AuthorName, string? Reason, string? YoutubeCommentId, Guid? VideoId);
public sealed record CommentFriendDto(Guid Id, string? AuthorChannelId, string AuthorName, DateTimeOffset CreatedAtUtc);
public sealed record AddFriendRequest(string? AuthorChannelId, string? AuthorName);
public sealed record CommenterRankDto(string Author, string? AuthorChannelId, int Comments, int Threads, string? Tier);
public sealed record AuthorActivityItemDto(Guid CommentId, string Author, string Text, long LikeCount, DateTimeOffset? PublishedAtUtc,
    string? YoutubeCommentId, Guid VideoId, string VideoTitle, string ChannelName, bool IsThread);
public sealed record AuthorActivityDto(string Author, int ThreadCount, int ReplyCount, long TotalLikes,
    IReadOnlyList<AuthorActivityItemDto> Items, int Page, int PageSize, long Total, bool IsFriend);

public sealed record ForumThreadDto(Guid Id, string Author, string Text, long LikeCount, DateTimeOffset? PublishedAtUtc,
    string? YoutubeCommentId, Guid VideoId, string VideoTitle, string ChannelName, Guid ChannelId,
    int ReplyCount, DateTimeOffset? LastReplyAtUtc, bool IsRead, bool IsHidden = false, string? AuthorChannelId = null,
    IReadOnlyList<ForumReplyDto>? PreviewReplies = null);
public sealed record ForumReplyDto(Guid Id, string Author, string Text, long LikeCount, DateTimeOffset? PublishedAtUtc, string? YoutubeCommentId, bool IsHidden = false, IReadOnlyList<ForumReplyDto>? Replies = null, string? AuthorChannelId = null);
public sealed record ForumThreadDetailDto(ForumThreadDto Thread, IReadOnlyList<ForumReplyDto> Replies);
    public sealed record ForumFeedDto(IReadOnlyList<ForumThreadDto> Items, int Page, int PageSize, long Total, int BlockedHidden, int ReadHidden, int HiddenHidden = 0, long? VideoTotalComments = null);
public sealed record ForumVideoDto(Guid VideoId, string VideoTitle, string ChannelName, Guid ChannelId,
    int ThreadCount, int ReplyCount, int UnreadCount, DateTimeOffset? LastActivityAtUtc, bool IsWatched = false, string? YoutubeVideoId = null);

public sealed record VideoDetailDto(
    VideoListDto Video,
    string? RelativeVideoPath,
    IReadOnlyList<CaptionDto> Captions,
    PlaybackDto? Progress,
    IReadOnlyList<AdSegmentDto>? Segments = null);

public sealed record AdSegmentDto(double StartSeconds, double EndSeconds, string Kind, double Confidence);

public sealed record PlaybackDto(double PositionSeconds, double DurationSeconds, double Percentage, bool IsCompleted, DateTimeOffset? UpdatedAtUtc);
public sealed record UpdateProgressRequest(double PositionSeconds, double DurationSeconds);

public sealed record JobDto(
    Guid Id, string Type, string Status, int Priority, string? DedupeKey,
    Guid? ChannelId, Guid? VideoId, string? VideoTitle, string? ChannelName,
    double ProgressPercent, string? ProgressText,
    int AttemptCount, int MaxAttempts, DateTimeOffset? NextAttemptAtUtc, bool CancellationRequested,
    DateTimeOffset CreatedAtUtc, DateTimeOffset? QueuedAtUtc, DateTimeOffset? StartedAtUtc,
    DateTimeOffset? CompletedAtUtc, DateTimeOffset? HeartbeatAtUtc, string? WorkerInstance, string? LastError);

public sealed record JobLogDto(long Id, DateTimeOffset TimestampUtc, string Level, string Message, string? DataJson);

public sealed record DashboardDto(
    int TotalChannels, int EnabledChannels, long TotalVideos, long DownloadedVideos,
    long UnwatchedVideos, long WatchedVideos, long Duplicates, long PossibleDuplicates,
    int ActiveDownloads, int ActiveLiveRecordings, int FailedJobs,
    DateTimeOffset? LastGlobalScan, DateTimeOffset? NextGlobalScan,
    long MediaStorageBytes, long? FreeDiskBytes);

public sealed record DiagnosticsDto(
    string Version, bool DatabaseOk, string? DatabaseInfo, string MediaRoot, bool MediaRootWritable,
    long? FreeDiskBytes, bool YtDlpFound, string? YtDlpVersion, bool FfmpegFound, string? FfmpegVersion,
    bool FfprobeFound, string? FfprobeVersion, string SchedulerStatus, DateTimeOffset? LastSchedulerTick,
    int WorkerCounts, IReadOnlyList<JobDto> RunningJobs, bool YouTubeApiConfigured,
    int VideosWithMediaMissing, int VideosWithThumbnailMissing, int VideosWithThumbnailFailed, int VideosRequiringRepair,
    string DatabaseProvider, string? DatabaseServer, string? DatabaseName, DateTimeOffset? NextSchedulerTick,
    int DownloadConcurrency, int LiveRecordingConcurrency, int RunningDownloads, int RunningLiveRecordings,
    string StorageState = "Unavailable", string? StorageReason = null, bool NasMountActive = false,
    bool NasMountHealthy = false,
    bool NasIdentityVerified = false, bool MediaRootIsNas = false, bool MediaRootSentinelOk = false,
    bool MediaRootAvailable = false, bool SmbPortReachable = false, long? NasFreeDiskBytes = null,
    DateTimeOffset? LastSuccessfulMountAt = null, DateTimeOffset? LastMountAttemptAt = null,
    int MountAttemptCount = 0, string? LastMountError = null, DateTimeOffset? NextMountRetryAt = null,
    long VideosMarkedDownloaded = 0, long VideosAvailable = 0, long VideosUnavailableDueToStorage = 0,
    int StrayLocalMediaFiles = 0, int PausedStorageJobs = 0,
    bool StorageVerified = false, DateTimeOffset? LastStorageVerifiedAt = null,
    bool? LastSyntheticStreamOk = null, string? LastSyntheticStreamError = null,
    DateTimeOffset? LastSyntheticStreamAt = null, string? StorageDegradedReason = null,
    YouTubeQuotaDto? YouTubeQuota = null);

public sealed record YouTubeQuotaBucketDto(
    string QuotaMetric, string? DisplayName, string? LimitName, string? Unit,
    long? UsedUnits, long? LimitUnits, long? RemainingUnits, double? PercentUsed,
    bool IsPrimary, DateTimeOffset? AsOfUtc, string Status, string? Note);

public sealed record YouTubeQuotaProjectionDto(
    string Basis, long? ProjectedDailyUnits, long? ProjectedMonthUnits,
    DateTimeOffset? MonthStartUtc, DateTimeOffset? MonthEndUtc);

public sealed record YouTubeQuotaDto(
    string Status, string Source, string? ProjectId, DateTimeOffset AsOfUtc,
    DateTimeOffset? QuotaDayStartUtc, DateTimeOffset? QuotaDayEndUtc, DateTimeOffset? NextResetUtc,
    string? QuotaDayLocalDate, string? ResetAtPt, string? ResetAtSgt,
    long? CacheAgeSeconds, bool Partial, string? Error, string? Reason, string? Instructions,
    IReadOnlyList<YouTubeQuotaBucketDto> Buckets, YouTubeQuotaProjectionDto? Projection,
    string? ErrorCategory = null, int? ProviderHttpStatus = null);

public static class YouTubeQuotaDtoMapper
{
    public static YouTubeQuotaDto ToDto(this UWatchTube.Application.YouTubeQuotaSnapshot snapshot)
        => new(
            snapshot.State switch
            {
                UWatchTube.Application.YouTubeQuotaState.Ok => "ok",
                UWatchTube.Application.YouTubeQuotaState.Stale => "stale",
                UWatchTube.Application.YouTubeQuotaState.MissingConfig => "missing-config",
                _ => "unavailable",
            },
            snapshot.Source,
            snapshot.ProjectId,
            snapshot.AsOfUtc,
            snapshot.QuotaDayStartUtc,
            snapshot.QuotaDayEndUtc,
            snapshot.NextResetUtc,
            snapshot.QuotaDayLocalDate,
            snapshot.ResetAtPt,
            snapshot.ResetAtSgt,
            snapshot.CacheAgeSeconds,
            snapshot.Partial,
            snapshot.Error,
            snapshot.Reason,
            snapshot.Instructions,
            snapshot.Buckets.Select(b => new YouTubeQuotaBucketDto(
                b.QuotaMetric, b.DisplayName, b.LimitName, b.Unit,
                b.UsedUnits, b.LimitUnits, b.RemainingUnits, b.PercentUsed,
                b.IsPrimary, b.AsOfUtc, b.Status, b.Note)).ToList(),
            snapshot.Projection is null ? null : new YouTubeQuotaProjectionDto(
                snapshot.Projection.Basis, snapshot.Projection.ProjectedDailyUnits,
                snapshot.Projection.ProjectedMonthUnits, snapshot.Projection.MonthStartUtc,
                snapshot.Projection.MonthEndUtc),
            snapshot.ErrorCategory,
            snapshot.ProviderHttpStatus);
}

public sealed record ApiError(string Code, string Message, object? Details, string TraceId);

public static class DtoMapper
{
    public static string Base => "/api/v1";

    public static VideoListDto ToListDto(Video v, PlaybackProgress? p, LiveCaptureInfo? live = null,
        bool mediaAvailable = true, string? mediaAvailabilityReason = null)
    {
        return new VideoListDto(
            v.Id, v.YouTubeVideoId, v.Title, v.Description,
            v.ChannelId, v.Channel?.Name ?? string.Empty, v.Channel?.ThumbnailUrl,
            v.PublishedAtUtc, v.DownloadedAtUtc,
            v.DurationSeconds, v.ViewCount, v.LikeCount, v.CommentCount,
            v.VideoType.ToString(), v.LiveStatus,
            $"{Base}/videos/{v.Id}/thumbnail", $"{Base}/videos/{v.Id}/stream",
            v.HasCaptions ? $"{Base}/videos/{v.Id}/captions" : null,
            v.HasCaptions, v.IsDuplicate, v.DuplicateState.ToString(), v.DuplicateScore,
            v.DuplicateOfVideo is not null ? new DuplicateRefDto(v.DuplicateOfVideo.Id, v.DuplicateOfVideo.Title, v.DuplicateOfVideo.YouTubeVideoId) : null,
            p?.PositionSeconds ?? 0, p?.Percentage ?? 0, p?.IsCompleted ?? false,
            v.FileSizeBytes, v.Width, v.Height, v.MimeType,
            v.DownloadState, v.ProcessingState, v.ThumbnailState.ToString(),
            live?.IsCurrentlyLive ?? false, live?.CaptureState, live?.CaptureMode,
            live?.RecordingBytes, live?.RecordingHeartbeatAtUtc, live?.CaptureError,
            live?.RecordingStartedAtUtc, live?.NextCaptureRetryAtUtc, live?.CaptureAttemptCount,
            v.ActualLiveStartAtUtc, live?.IsActuallyRecording ?? false,
            v.IsPartialCapture, v.CaptureNote, p?.LastPlayedAtUtc,
            mediaAvailable, mediaAvailabilityReason);
    }
}

// ---- Reco (experimental authenticated homepage recommendations) ----

public sealed record RecoItemDto(
    string YouTubeVideoId, string Title, string? ChannelTitle, string? ChannelId,
    string ThumbnailUrl, DateTimeOffset? PublishedAtUtc, long? DurationSeconds, long? ViewCount,
    bool InLibrary, string LibraryState, Guid? LocalVideoId, Guid? JobId);

public sealed record RecoFeedDto(
    DateTimeOffset GeneratedAtUtc, DateTimeOffset ServedAtUtc, bool FromCache,
    int MaxAgeDays, IReadOnlyList<RecoItemDto> Items);

public sealed record RecoStatusDto(
    bool Enabled, bool CookiesPresent, int MaxAgeDays, int ImportsToday,
    int ImportCapPerDay, int ImportsRemainingToday, DateTimeOffset? ImportCapResetsAtUtc,
    DateTimeOffset ServerTimeUtc);

public sealed record RecoImportDto(
    string YouTubeVideoId, Guid? LocalVideoId, Guid? JobId, string State,
    bool AlreadyImported, bool AlreadyDownloaded, bool ExistingVideo);

public sealed record RecoImportStatusDto(
    string YouTubeVideoId, Guid? LocalVideoId, Guid? JobId, string State, string? Phase,
    double? ProgressPercent, string? ErrorCode, string? ErrorMessage, bool Retryable,
    DateTimeOffset UpdatedAtUtc);
