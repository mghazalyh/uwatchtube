import Foundation

// Mirrors UWatchTube.Api Dtos (JSON is camelCase) + Web src/api/types.ts.
// All optionals default to nil so missing keys still decode.
struct Paged<T: Decodable>: Decodable {
    var items: [T] = []
    var page: Int = 1
    var pageSize: Int = 30
    var total: Int = 0
}

struct DuplicateRef: Codable, Hashable {
    var id: String? = nil
    var title: String? = nil
    var youtubeVideoId: String? = nil
}

struct VideoDto: Codable, Identifiable, Hashable {
    var id: String = ""
    var youtubeVideoId: String? = nil
    var title: String = ""
    var description: String? = nil
    var channelId: String? = nil
    var channelName: String = ""
    var channelThumbnailUrl: String? = nil
    var publishedAtUtc: String? = nil
    var downloadedAtUtc: String? = nil
    var durationSeconds: Double? = nil
    var viewCount: Int? = nil
    var likeCount: Int? = nil
    var commentCount: Int? = nil
    var videoType: String? = nil
    var liveStatus: String? = nil
    var thumbnailUrl: String? = nil
    var streamUrl: String? = nil
    var captionsUrl: String? = nil
    var hasCaptions: Bool = false
    var isDuplicate: Bool = false
    var duplicateState: String? = nil
    var duplicateScore: Double? = nil
    var duplicateOf: DuplicateRef? = nil
    var watchPosition: Double = 0
    var watchPercentage: Double = 0
    var isCompleted: Bool = false
    var lastPlayedAtUtc: String? = nil
    var fileSizeBytes: Int? = nil
    var width: Int? = nil
    var height: Int? = nil
    var mimeType: String? = nil
    var downloadState: String? = nil
    var processingState: String? = nil
    var thumbnailState: String? = nil
    var isCurrentlyLive: Bool = false
    var captureState: String? = nil
    var captureMode: String? = nil
    var captureError: String? = nil
    var isPartialCapture: Bool? = nil
    var captureNote: String? = nil
    var mediaAvailable: Bool? = nil
    var mediaAvailabilityReason: String? = nil
}

extension VideoDto {
    /// Server says the media is on storage that is temporarily disconnected.
    var isStorageOutage: Bool {
        guard mediaAvailable == false else { return false }
        switch mediaAvailabilityReason {
        case "nas_mount_missing", "nas_reconnecting", "nas_unavailable",
             "nas_identity_mismatch", "nas_insufficient_space":
            return true
        default:
            return false
        }
    }

    /// Server verified storage but the file itself is gone.
    var mediaFileMissing: Bool {
        mediaAvailable == false && mediaAvailabilityReason == "file_missing"
    }

    /// Human-facing state for the detail card / badges.
    var availabilityLabel: String {
        if isCurrentlyLive { return "Live" }
        if mediaFileMissing { return "Media missing on server" }
        if isStorageOutage { return "NAS reconnecting…" }
        return downloadState ?? ""
    }
}

struct CaptionDto: Decodable {
    var id: String? = nil
    var language: String? = nil
    var kind: String? = nil
    var url: String? = nil
}

struct PlaybackDto: Decodable {
    var positionSeconds: Double = 0
    var durationSeconds: Double = 0
    var percentage: Double = 0
    var isCompleted: Bool = false
    var updatedAtUtc: String? = nil
}

struct VideoDetail: Decodable {
    var video: VideoDto = VideoDto()
    var relativeVideoPath: String? = nil
    var captions: [CaptionDto] = []
    var progress: PlaybackDto? = nil
    var segments: [SegmentDto] = []
}

struct SegmentDto: Decodable {
    var startSeconds: Double = 0
    var endSeconds: Double = 0
    var kind: String = "sponsor"
    var confidence: Double = 0

    var id: String { "\(startSeconds)-\(endSeconds)" }
}

struct ChannelDto: Decodable, Identifiable {
    var id: String = ""
    var youTubeChannelId: String? = nil
    var handle: String? = nil
    var name: String = ""
    var description: String? = nil
    var thumbnailUrl: String? = nil
    var isEnabled: Bool = true
    var monitorUploads: Bool = true
    var monitorLive: Bool = false
    var isSubscribed: Bool = true
    var downloadedCount: Int = 0
    var duplicateCount: Int = 0
    var unwatchedCount: Int = 0
    var isCurrentlyLive: Bool = false
    var isActuallyRecording: Bool = false
}

struct DashboardDto: Decodable {
    var totalChannels: Int = 0
    var enabledChannels: Int = 0
    var totalVideos: Int = 0
    var downloadedVideos: Int = 0
    var unwatchedVideos: Int = 0
    var watchedVideos: Int = 0
    var duplicates: Int = 0
    var possibleDuplicates: Int = 0
    var activeDownloads: Int = 0
    var activeLiveRecordings: Int = 0
    var failedJobs: Int = 0
    var mediaStorageBytes: Int = 0
    var freeDiskBytes: Int? = nil
}

func formatDuration(_ s: Double?) -> String {
    guard let s, s.isFinite, s > 0 else { return "" }
    let v = Int(s)
    let h = v / 3600, m = (v % 3600) / 60, sec = v % 60
    if h > 0 { return String(format: "%d:%02d:%02d", h, m, sec) }
    return String(format: "%d:%02d", m, sec)
}

/// Zero-padded clock for skip toasts (1:22 -> "00:01:22").
func formatClock(_ s: Double) -> String {
    guard s.isFinite, s >= 0 else { return "" }
    let v = Int(s)
    return String(format: "%02d:%02d:%02d", v / 3600, (v % 3600) / 60, v % 60)
}

/// Playback speed label: 1 -> "1×", 1.5 -> "1.5×".
func speedLabel(_ v: Double) -> String {
    v == v.rounded() ? "\(Int(v))×" : String(format: "%.1f×", v)
}

func formatBytes(_ bytes: Int?) -> String {
    guard let bytes, bytes > 0 else { return "" }
    let v = Double(bytes)
    if v < 1024 { return "\(bytes) B" }
    if v < 1024 * 1024 { return String(format: "%.1f KB", v / 1024) }
    if v < 1024 * 1024 * 1024 { return String(format: "%.1f MB", v / (1024 * 1024)) }
    return String(format: "%.1f GB", v / (1024 * 1024 * 1024))
}

/// A video is playable when its file is on disk (or it's live right now).
/// Anything else 404s at /stream (video_not_downloaded) and would poison
/// autoplay with an endless fail-rebuild loop — so queues, discovery and
/// pre-flight all honor this one rule.
func isPlayableVideo(_ v: VideoDto) -> Bool {
    v.isCurrentlyLive || (v.downloadState == "Downloaded" && v.mediaAvailable != false)
}

/// Client-side "recently listened" ledger (videoId -> unix time).
/// Used to order Resume by recency without a server change.
final class RecentsStore {
    static let shared = RecentsStore()
    private let key = "recentlyPlayedV1"
    private var map: [String: Double] = [:]

    private init() {
        if let d = UserDefaults.standard.dictionary(forKey: key) {
            for (k, v) in d {
                if let t = v as? Double { map[k] = t }
            }
        }
    }

    func touch(_ id: String) {
        map[id] = Date().timeIntervalSince1970
        var m = map
        if m.count > 500 {
            m = Dictionary(uniqueKeysWithValues:
                m.sorted { $0.value > $1.value }.prefix(300).map { ($0.key, $0.value) })
            map = m
        }
        UserDefaults.standard.set(m, forKey: key)
    }

    func stamp(_ id: String) -> Double { map[id] ?? 0 }
}

/// Crash-resilient "now playing" snapshot (theory-proof resume).
/// Saved locally every progress tick + on pause/end, independent of the
/// server PUT (which can lag up to ~5s and needs network). On launch the app
/// offers one-tap resume at the exact spot — even mid-video after a kill.
struct SessionSnapshot: Codable {
    var video: VideoDto
    var position: Double
    var duration: Double
    var completed: Bool
    var updatedAt: Double

    /// Resumable when started (>10s in), unfinished, and fresh (< 7 days).
    var isResumable: Bool {
        guard !completed else { return false }
        guard position > 10 else { return false }
        if duration > 0, position >= duration - 10 { return false }
        return Date().timeIntervalSince1970 - updatedAt < 7 * 86400
    }

    var remaining: Double {
        guard duration > 0 else { return 0 }
        return max(0, duration - position)
    }
}

final class SessionRestore {
    static let shared = SessionRestore()
    private let key = "sessionV1"
    private let flagKey = "wasPlayingV1"

    private init() {}

    /// True if the previous run was still playing when it died (crash/kill
    /// rather than a clean pause/stop). Read once at launch.
    var crashedLastTime: Bool {
        UserDefaults.standard.bool(forKey: flagKey)
    }

    func setPlaying(_ playing: Bool) {
        UserDefaults.standard.set(playing, forKey: flagKey)
    }

    func save(video: VideoDto, position: Double, duration: Double, completed: Bool) {
        guard let data = try? JSONEncoder().encode(
            SessionSnapshot(video: video, position: position, duration: duration,
                            completed: completed,
                            updatedAt: Date().timeIntervalSince1970)) else { return }
        UserDefaults.standard.set(data, forKey: key)
    }

    func load() -> SessionSnapshot? {
        guard let data = UserDefaults.standard.data(forKey: key),
              let s = try? JSONDecoder().decode(SessionSnapshot.self, from: data),
              s.isResumable else { return nil }
        return s
    }

    func clear(videoId: String) {
        guard let data = UserDefaults.standard.data(forKey: key),
              let s = try? JSONDecoder().decode(SessionSnapshot.self, from: data),
              s.video.id == videoId else { return }
        UserDefaults.standard.removeObject(forKey: key)
    }
}
