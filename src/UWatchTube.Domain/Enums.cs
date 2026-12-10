namespace UWatchTube.Domain;

public enum VideoType
{
    Unknown = 0,
    Normal = 1,
    Live = 2,
    Premiere = 3
}

public enum DuplicateState
{
    Unknown = 0,
    Unique = 1,
    PossibleDuplicate = 2,
    Duplicate = 3
}

public enum CaptionKind
{
    Unknown = 0,
    Manual = 1,
    Automatic = 2,
    Transcribed = 3
}

public enum ThumbnailState
{
    Pending = 0,
    Processing = 1,
    Available = 2,
    Failed = 3,
    Missing = 4
}

public enum JobType
{
    Unknown = 0,
    ScanAllChannels = 1,
    ScanChannel = 2,
    DownloadVideo = 3,
    MonitorLiveChannel = 4,
    RecordLiveStream = 5,
    ProcessCaptions = 6,
    DetectDuplicate = 7,
    RefreshMetadata = 8,
    GenerateThumbnail = 9,
    Cleanup = 10,
    VerifyLibrary = 11,
    FetchLiveVod = 12,
    RepairFaststart = 13,
    CleanupMedia = 14,
    SyncWatchedToYouTube = 15,
    StorageAudit = 16
}

public enum JobStatus
{
    Queued = 0,
    Running = 1,
    Succeeded = 2,
    Failed = 3,
    Canceled = 4,
    RetryWaiting = 5,
    Interrupted = 6
}

public enum SystemEventLevel
{
    Info = 0,
    Warning = 1,
    Error = 2
}
