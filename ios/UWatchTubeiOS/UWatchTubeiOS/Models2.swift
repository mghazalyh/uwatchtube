import Foundation

// Forum / comments / playlists / jobs / diagnostics DTOs.
// Mirrors UWatchTube.Api Dtos + Web src/api/types.ts (camelCase JSON).
// All fields defaulted so missing keys still decode.

struct ForumThreadDto: Decodable, Identifiable, Hashable {
    var id: String = ""
    var author: String = ""
    var authorChannelId: String? = nil
    var text: String = ""
    var likeCount: Int = 0
    var publishedAtUtc: String? = nil
    var youtubeCommentId: String? = nil
    var videoId: String = ""
    var videoTitle: String = ""
    var channelName: String = ""
    var channelId: String = ""
    var replyCount: Int = 0
    var lastReplyAtUtc: String? = nil
    var isRead: Bool = false
    var isHidden: Bool? = nil
    var previewReplies: [ForumReplyDto] = []
}

struct ForumReplyDto: Decodable, Identifiable, Hashable {
    var id: String = ""
    var author: String = ""
    var authorChannelId: String? = nil
    var text: String = ""
    var likeCount: Int = 0
    var publishedAtUtc: String? = nil
    var youtubeCommentId: String? = nil
    var isHidden: Bool? = nil
    var replies: [ForumReplyDto]? = nil
}

struct ForumThreadDetailDto: Decodable {
    var thread: ForumThreadDto = ForumThreadDto()
    var replies: [ForumReplyDto] = []
}

struct ForumFeedDto: Decodable {
    var items: [ForumThreadDto] = []
    var page: Int = 1
    var pageSize: Int = 30
    var total: Int = 0
    var blockedHidden: Int = 0
    var readHidden: Int = 0
    var hiddenHidden: Int? = nil
    var videoTotalComments: Int? = nil
}

struct VideoCommentDto: Decodable, Identifiable {
    var id: String = ""
    var author: String = ""
    var authorChannelId: String? = nil
    var text: String = ""
    var likeCount: Int = 0
    var publishedAtUtc: String? = nil
    var replies: [VideoCommentDto] = []
    var youtubeCommentId: String? = nil
    var isHidden: Bool = false
}

struct BlockedAuthorDto: Decodable, Identifiable {
    var id: String = ""
    var authorChannelId: String? = nil
    var authorName: String = ""
    var reason: String? = nil
    var youTubeReportStatus: String = ""
    var blockedAtUtc: String = ""
}

struct ForumVideoDto: Decodable, Identifiable {
    var videoId: String = ""
    var videoTitle: String = ""
    var channelName: String = ""
    var channelId: String = ""
    var youtubeVideoId: String? = nil
    var threadCount: Int = 0
    var replyCount: Int = 0
    var unreadCount: Int = 0
    var lastActivityAtUtc: String? = nil
    var isWatched: Bool = false
    var id: String { videoId }
}

struct ForumVideosDto: Decodable {
    var items: [ForumVideoDto] = []
    var page: Int = 1
    var pageSize: Int = 20
    var total: Int = 0
}

struct CommentFriendDto: Decodable, Identifiable {
    var id: String = ""
    var authorChannelId: String? = nil
    var authorName: String = ""
    var createdAtUtc: String = ""
}

struct AuthorActivityItemDto: Decodable, Identifiable {
    var commentId: String = ""
    var author: String = ""
    var text: String = ""
    var likeCount: Int = 0
    var publishedAtUtc: String? = nil
    var youtubeCommentId: String? = nil
    var videoId: String = ""
    var videoTitle: String = ""
    var channelName: String = ""
    var isThread: Bool = false
    var id: String { commentId }
}

struct AuthorActivityDto: Decodable {
    var author: String = ""
    var threadCount: Int = 0
    var replyCount: Int = 0
    var totalLikes: Int = 0
    var items: [AuthorActivityItemDto] = []
    var page: Int = 1
    var pageSize: Int = 30
    var total: Int = 0
    var isFriend: Bool = false
}

struct PlaylistDto: Decodable, Identifiable, Hashable {
    var id: String = ""
    var name: String = ""
    var description: String? = nil
    var videoCount: Int = 0
    var watchedCount: Int = 0
    var totalDurationSeconds: Double = 0
    var createdAtUtc: String = ""
    var updatedAtUtc: String = ""
}

struct PlaylistDetailDto: Decodable {
    var playlist: PlaylistDto = PlaylistDto()
    var items: [VideoDto] = []
}

struct JobDto: Decodable, Identifiable {
    var id: String = ""
    var type: String = ""
    var status: String = ""
    var priority: Int = 0
    var dedupeKey: String? = nil
    var channelId: String? = nil
    var videoId: String? = nil
    var videoTitle: String? = nil
    var channelName: String? = nil
    var progressPercent: Double = 0
    var progressText: String? = nil
    var attemptCount: Int = 0
    var maxAttempts: Int = 0
    var nextAttemptAtUtc: String? = nil
    var cancellationRequested: Bool = false
    var createdAtUtc: String = ""
    var queuedAtUtc: String? = nil
    var startedAtUtc: String? = nil
    var completedAtUtc: String? = nil
    var heartbeatAtUtc: String? = nil
    var workerInstance: String? = nil
    var lastError: String? = nil

    var title: String { videoTitle ?? channelName ?? type }
}

struct JobLogDto: Decodable, Identifiable {
    var id: Int = 0
    var timestampUtc: String = ""
    var level: String = ""
    var message: String = ""
    var dataJson: String? = nil
}

struct DiagnosticsDto: Decodable {
    var version: String = ""
    var databaseOk: Bool = false
    var databaseInfo: String? = nil
    var mediaRoot: String = ""
    var mediaRootWritable: Bool = false
    var freeDiskBytes: Int? = nil
    var ytDlpFound: Bool = false
    var ytDlpVersion: String? = nil
    var ffmpegFound: Bool = false
    var ffmpegVersion: String? = nil
    var ffprobeFound: Bool = false
    var ffprobeVersion: String? = nil
    var schedulerStatus: String = ""
    var lastSchedulerTick: String? = nil
    var workerCounts: Int = 0
    var youTubeApiConfigured: Bool = false
    var videosWithMediaMissing: Int = 0
    var videosWithThumbnailMissing: Int = 0
    var databaseProvider: String = ""
    var downloadConcurrency: Int = 0
    var liveRecordingConcurrency: Int = 0
    var runningDownloads: Int = 0
    var runningLiveRecordings: Int = 0
    var youTubeQuota: YouTubeQuotaDto? = nil
}

struct YouTubeQuotaBucketDto: Decodable, Identifiable {
    var quotaMetric: String = ""
    var displayName: String? = nil
    var limitName: String? = nil
    var unit: String? = nil
    var usedUnits: Int64? = nil
    var limitUnits: Int64? = nil
    var remainingUnits: Int64? = nil
    var percentUsed: Double? = nil
    var isPrimary: Bool = false
    var asOfUtc: String? = nil
    var status: String = ""
    var note: String? = nil
    var id: String { quotaMetric }

    private enum CodingKeys: String, CodingKey {
        case quotaMetric, displayName, limitName, unit, usedUnits, limitUnits
        case remainingUnits, percentUsed, isPrimary, asOfUtc, status, note
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        quotaMetric = (try? c.decodeIfPresent(String.self, forKey: .quotaMetric)) ?? ""
        displayName = try? c.decodeIfPresent(String.self, forKey: .displayName)
        limitName = try? c.decodeIfPresent(String.self, forKey: .limitName)
        unit = try? c.decodeIfPresent(String.self, forKey: .unit)
        usedUnits = try? c.decodeIfPresent(Int64.self, forKey: .usedUnits)
        limitUnits = try? c.decodeIfPresent(Int64.self, forKey: .limitUnits)
        remainingUnits = try? c.decodeIfPresent(Int64.self, forKey: .remainingUnits)
        percentUsed = try? c.decodeIfPresent(Double.self, forKey: .percentUsed)
        isPrimary = (try? c.decodeIfPresent(Bool.self, forKey: .isPrimary)) ?? false
        asOfUtc = try? c.decodeIfPresent(String.self, forKey: .asOfUtc)
        status = (try? c.decodeIfPresent(String.self, forKey: .status)) ?? "unavailable"
        note = try? c.decodeIfPresent(String.self, forKey: .note)
    }
}

struct YouTubeQuotaProjectionDto: Decodable {
    var basis: String = ""
    var projectedDailyUnits: Int64? = nil
    var projectedMonthUnits: Int64? = nil
    var monthStartUtc: String? = nil
    var monthEndUtc: String? = nil

    private enum CodingKeys: String, CodingKey {
        case basis, projectedDailyUnits, projectedMonthUnits, monthStartUtc, monthEndUtc
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        basis = (try? c.decodeIfPresent(String.self, forKey: .basis)) ?? ""
        projectedDailyUnits = try? c.decodeIfPresent(Int64.self, forKey: .projectedDailyUnits)
        projectedMonthUnits = try? c.decodeIfPresent(Int64.self, forKey: .projectedMonthUnits)
        monthStartUtc = try? c.decodeIfPresent(String.self, forKey: .monthStartUtc)
        monthEndUtc = try? c.decodeIfPresent(String.self, forKey: .monthEndUtc)
    }
}

struct YouTubeQuotaDto: Decodable {
    var status: String = "unavailable"
    var source: String = ""
    var projectId: String? = nil
    var asOfUtc: String = ""
    var quotaDayStartUtc: String? = nil
    var quotaDayEndUtc: String? = nil
    var nextResetUtc: String? = nil
    var quotaDayLocalDate: String? = nil
    var resetAtPt: String? = nil
    var resetAtSgt: String? = nil
    var cacheAgeSeconds: Int64? = nil
    var partial: Bool = false
    var error: String? = nil
    var reason: String? = nil
    var instructions: String? = nil
    var buckets: [YouTubeQuotaBucketDto] = []
    var projection: YouTubeQuotaProjectionDto? = nil
    var errorCategory: String? = nil
    var providerHttpStatus: Int? = nil

    private enum CodingKeys: String, CodingKey {
        case status, source, projectId, asOfUtc, quotaDayStartUtc, quotaDayEndUtc
        case nextResetUtc, quotaDayLocalDate, resetAtPt, resetAtSgt, cacheAgeSeconds
        case partial, error, reason, instructions, buckets, projection
        case errorCategory, providerHttpStatus
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        status = (try? c.decodeIfPresent(String.self, forKey: .status)) ?? "unavailable"
        source = (try? c.decodeIfPresent(String.self, forKey: .source)) ?? ""
        projectId = try? c.decodeIfPresent(String.self, forKey: .projectId)
        asOfUtc = (try? c.decodeIfPresent(String.self, forKey: .asOfUtc)) ?? ""
        quotaDayStartUtc = try? c.decodeIfPresent(String.self, forKey: .quotaDayStartUtc)
        quotaDayEndUtc = try? c.decodeIfPresent(String.self, forKey: .quotaDayEndUtc)
        nextResetUtc = try? c.decodeIfPresent(String.self, forKey: .nextResetUtc)
        quotaDayLocalDate = try? c.decodeIfPresent(String.self, forKey: .quotaDayLocalDate)
        resetAtPt = try? c.decodeIfPresent(String.self, forKey: .resetAtPt)
        resetAtSgt = try? c.decodeIfPresent(String.self, forKey: .resetAtSgt)
        cacheAgeSeconds = try? c.decodeIfPresent(Int64.self, forKey: .cacheAgeSeconds)
        partial = (try? c.decodeIfPresent(Bool.self, forKey: .partial)) ?? false
        error = try? c.decodeIfPresent(String.self, forKey: .error)
        reason = try? c.decodeIfPresent(String.self, forKey: .reason)
        instructions = try? c.decodeIfPresent(String.self, forKey: .instructions)
        buckets = (try? c.decodeIfPresent([YouTubeQuotaBucketDto].self, forKey: .buckets)) ?? []
        projection = try? c.decodeIfPresent(YouTubeQuotaProjectionDto.self, forKey: .projection)
        errorCategory = try? c.decodeIfPresent(String.self, forKey: .errorCategory)
        providerHttpStatus = try? c.decodeIfPresent(Int.self, forKey: .providerHttpStatus)
    }
}

struct DuplicateSideDto: Decodable {
    var videoId: String = ""
    var youtubeVideoId: String = ""
    var title: String = ""
    var channelName: String = ""
    var channelId: String = ""
    var durationSeconds: Double? = nil
    var publishedAtUtc: String? = nil
    var isCompleted: Bool = false
}

struct DuplicatePairDto: Decodable, Identifiable {
    var a: DuplicateSideDto = DuplicateSideDto()
    var b: DuplicateSideDto = DuplicateSideDto()
    var score: Double = 0
    var sameChannel: Bool = true
    /// Duplicate | PossibleDuplicate | Unique (server verdict, new scoring).
    var state: String? = nil
    var id: String { a.videoId + b.videoId }
}

struct DuplicatesAuditDto: Decodable {    var pairs: [DuplicatePairDto] = []
    var scannedVideos: Int = 0
    var minScore: Double = 0
    var duplicateThreshold: Double = 0
    var possibleThreshold: Double = 0
    var totalVideos: Int = 0
}

struct StorageFileDto: Decodable {
    var relativePath: String = ""
    var sizeBytes: Int = 0
    var modifiedUtc: String? = nil
}

struct MultiFileVideoDto: Decodable {
    var videoId: String? = nil
    var youtubeVideoId: String? = nil
    var title: String? = nil
    var extraFiles: [StorageFileDto] = []
}

struct StorageAuditDto: Decodable {
    var orphans: [StorageFileDto] = []
    var multiFile: [MultiFileVideoDto] = []
    var tempLeftovers: [StorageFileDto] = []
    var truncated: Bool = false
}

/// Lenient string for the server settings dictionary (values may be numbers/bools).
struct LenientString: Decodable {
    let value: String
    init(from decoder: Decoder) throws {
        let c = try decoder.singleValueContainer()
        if let s = try? c.decode(String.self) { value = s }
        else if let b = try? c.decode(Bool.self) { value = b ? "true" : "false" }
        else if let i = try? c.decode(Int.self) { value = "\(i)" }
        else if let d = try? c.decode(Double.self) { value = "\(d)" }
        else { value = "" }
    }
}

// MARK: - Reco (experimental authenticated homepage feed)

struct RecoItemDto: Decodable, Identifiable {
    var youTubeVideoId: String = ""
    var title: String = ""
    var channelTitle: String? = nil
    var channelId: String? = nil
    var thumbnailUrl: String? = nil
    var publishedAtUtc: String? = nil
    var durationSeconds: Double? = nil
    var viewCount: Int? = nil
    var inLibrary: Bool = false
    var libraryState: String = "absent"
    var localVideoId: String? = nil
    var jobId: String? = nil
    var id: String { youTubeVideoId }
}

struct RecoFeedDto: Decodable {
    var generatedAtUtc: String = ""
    var servedAtUtc: String = ""
    var fromCache: Bool = false
    var maxAgeDays: Int = 14
    var items: [RecoItemDto] = []
}

struct RecoStatusDto: Decodable {
    var enabled: Bool = false
    var cookiesPresent: Bool = false
    var maxAgeDays: Int = 14
    var importsToday: Int = 0
    var importCapPerDay: Int = 10
    var importsRemainingToday: Int = 0
    var importCapResetsAtUtc: String? = nil
    var serverTimeUtc: String = ""
}

struct RecoImportDto: Decodable {
    var youTubeVideoId: String = ""
    var localVideoId: String? = nil
    var jobId: String? = nil
    var state: String = "queued"
    var alreadyImported: Bool = false
    var alreadyDownloaded: Bool = false
    var existingVideo: Bool = false
}

struct RecoImportStatusDto: Decodable {
    var youTubeVideoId: String = ""
    var localVideoId: String? = nil
    var jobId: String? = nil
    var state: String = "absent"
    var phase: String? = nil
    var progressPercent: Double? = nil
    var errorCode: String? = nil
    var errorMessage: String? = nil
    var retryable: Bool = false
    var updatedAtUtc: String = ""
}

// MARK: - Diagnostics control center (fast/slow split, self-heal status)

struct FastDiagnosticsDto: Decodable {
    struct Backend: Decodable { var status: String?; var databaseAvailable: Bool?; var uptimeSeconds: Int?; var version: String? }
    struct Storage: Decodable { var state: String?; var verified: Bool?; var mountHealthy: Bool?; var degraded: Bool?; var reason: String?; var snapshotAgeSeconds: Int?; var isStale: Bool? }
    struct Workers: Decodable { var running: Int?; var queued: Int?; var pausedStorageJobs: Int? }
    struct Scheduler: Decodable { var status: String?; var lastTick: String? }
    struct Versions: Decodable { var ytDlp: String?; var ffmpeg: String?; var ffprobe: String? }
    struct Tools: Decodable { var lastRefreshedAt: String?; var lastRefreshAttemptAt: String?; var lastError: String?; var versions: Versions? }
    var generatedAt: String? = nil
    var generation: Int? = nil
    var backend: Backend? = nil
    var storage: Storage? = nil
    var workers: Workers? = nil
    var scheduler: Scheduler? = nil
    var tools: Tools? = nil
    var youTubeQuota: YouTubeQuotaDto? = nil
}

struct StorageDiagnosticsDto: Decodable {
    var storageState: String? = nil
    var storageReason: String? = nil
    var storageVerified: Bool? = nil
    var storageDegradedReason: String? = nil
    var nasMountActive: Bool? = nil
    var nasMountHealthy: Bool? = nil
    var nasIdentityVerified: Bool? = nil
    var mediaRootSentinelOk: Bool? = nil
    var mountSource: String? = nil
    var mountPoint: String? = nil
    var nasFreeDiskBytes: Int64? = nil
    var lastSuccessfulMountAt: String? = nil
    var lastMountAttemptAt: String? = nil
    var lastMountError: String? = nil
    var nextMountRetryAt: String? = nil
    var mountAttemptCount: Int? = nil
    var smbPortReachable: Bool? = nil
    var videosMarkedDownloaded: Int64? = nil
    var videosAvailable: Int64? = nil
    var videosWithMediaMissing: Int64? = nil
    var videosUnavailableDueToStorage: Int64? = nil
    var strayLocalMediaFiles: Int? = nil
    var pausedStorageJobs: Int? = nil
    var lastSyntheticStreamOk: Bool? = nil
    var lastSyntheticStreamError: String? = nil
    var lastSyntheticStreamVerifiedAt: String? = nil
    var storageVerifiedAt: String? = nil
    var snapshotGeneratedAt: String? = nil
    var snapshotAgeSeconds: Int? = nil
    var isStale: Bool? = nil
    var generation: Int? = nil
}

struct DiagnosticsIncidentDto: Decodable, Identifiable {
    var incidentId: String? = nil
    var severity: String? = nil
    var since: String? = nil
    var id: String { incidentId ?? UUID().uuidString }
}

struct DiagnosticsAlertsDto: Decodable {
    var activeIncidents: [DiagnosticsIncidentDto] = []
    var activeIncidentCount: Int? = nil
    var lastResolvedIncident: DiagnosticsIncidentDto? = nil
    var alertChannelConfigured: Bool? = nil
    var lastDeliveryAttemptAt: String? = nil
    var lastDeliverySucceeded: Bool? = nil
    var lastDeliveryFailureReason: String? = nil
    var lastSuccessfulDeliveryAt: String? = nil
}

struct StorageRecoverDto: Decodable {
    var requested: Bool? = nil
    var alreadyHealthy: Bool? = nil
    var alreadyInProgress: Bool? = nil
    var debounced: Bool? = nil
    var state: String? = nil
    var reason: String? = nil
}

struct StorageProbeDto: Decodable {
    var verificationId: String? = nil
    var operationStatus: String? = nil
    var storageVerified: Bool? = nil
    var syntheticStreamStatus: Int? = nil
    var syntheticStreamLatencyMs: Int? = nil
    var verifiedAt: String? = nil
    var failureReason: String? = nil
    var detail: String? = nil
}

struct AlertTestDto: Decodable {
    var delivered: Bool? = nil
    var exitCode: Int? = nil
    var reason: String? = nil
}

struct RecoveryEventDto: Decodable, Identifiable {
    var eventId: Int64? = nil
    var timestamp: String? = nil
    var category: String? = nil
    var severity: String? = nil
    var outcome: String? = nil
    var summary: String? = nil
    var id: String { "\(eventId ?? 0)-\(timestamp ?? "")" }
}

struct RecoveryPageDto: Decodable {
    var page: Int = 1
    var pageSize: Int = 20
    var total: Int = 0
    var items: [RecoveryEventDto] = []
}

struct JobLiteDto: Decodable {
    var jobId: String? = nil
    var jobType: String? = nil
    var status: String? = nil
    var progressPercent: Double? = nil
    var progressText: String? = nil
    var createdAt: String? = nil
    var startedAt: String? = nil
    var completedAt: String? = nil
    var durationMs: Int64? = nil
    var errorMessage: String? = nil
}

struct DiagnosticsJobsSummaryDto: Decodable {
    var queuedJobs: Int = 0
    var runningJobs: Int = 0
    var retryWaitingJobs: Int = 0
    var pausedStorageJobs: Int = 0
    var failedJobs: Int = 0
    var completedJobs: Int = 0
    var latestVerifyLibraryJob: JobLiteDto? = nil
    var latestStorageAuditJob: JobLiteDto? = nil
}

struct AuditStartDto: Decodable {
    var jobId: String? = nil
    var status: String? = nil
    var alreadyRunning: Bool? = nil
}

struct AuditSummaryDto: Decodable {
    var videosMarkedDownloaded: Int? = nil
    var filesScanned: Int? = nil
    var directoriesScanned: Int? = nil
    var orphanedMediaFiles: Int? = nil
    var invalidOrIncompleteFiles: Int? = nil
    var missingReferencedMedia: Int? = nil
    var truncated: Bool? = nil
    var durationMs: Int64? = nil
}

struct AuditStatusDto: Decodable {
    var jobId: String? = nil
    var jobType: String? = nil
    var status: String? = nil
    var progressPercent: Double? = nil
    var progressText: String? = nil
    var startedAt: String? = nil
    var completedAt: String? = nil
    var durationMs: Int64? = nil
    var errorMessage: String? = nil
    var summary: AuditSummaryDto? = nil
}

struct JobAcceptedDto: Decodable {
    var jobId: String? = nil
    var queued: Bool? = nil
}
