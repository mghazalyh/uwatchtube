import Foundation

/// Explicit transport failures that the UI can show without guessing.
enum APIClientError: LocalizedError {
    case nonJSONResponse(path: String, contentType: String?)
    case emptyQuotaResponse

    var errorDescription: String? {
        switch self {
        case let .nonJSONResponse(path, contentType):
            let type = contentType ?? "unknown content type"
            return "Backend returned \(type) for \(path) instead of JSON. The server may be outdated or the API route is missing."
        case .emptyQuotaResponse:
            return "Backend returned no quota data."
        }
    }
}

/// Single place for server URL + REST calls. Zero dependencies (URLSession only).
/// Backend: ASP.NET serves JSON at /api/v1 (camelCase), stream supports HTTP Range.
///
/// Server strategy: primary = zrok tunnel (works anywhere), fallback = home LAN.
/// In Auto mode the client health-checks on launch and retries once on the
/// fallback if a request fails with a connection error.
final class APIClient: ObservableObject {
    static let shared = APIClient()

    /// Neutral defaults. Point these at your own deployment, or set the
    /// server URL in Settings — a stored value always wins.
    static let defaultPrimary = "https://your-share.share.zrok.io"
    static let defaultFallback = "http://192.0.2.10:8080"

    @Published var primaryBase: String {
        didSet { UserDefaults.standard.set(primaryBase, forKey: "serverPrimary") }
    }
    @Published var fallbackBase: String {
        didSet { UserDefaults.standard.set(fallbackBase, forKey: "serverFallback") }
    }
    @Published var autoFallback: Bool {
        didSet { UserDefaults.standard.set(autoFallback, forKey: "serverAuto") }
    }
    /// Which base is currently in use. Shown in Settings.
    @Published var activeLabel: String = "Primary"

    private var active: URL?
    private var resolved = false

    private init() {
        let d = UserDefaults.standard
        // Migrate the old single-URL setting into fallback if present.
        let legacy = d.string(forKey: "serverBaseURL")
        let stored = d.string(forKey: "serverPrimary")
        self.primaryBase = stored ?? Self.defaultPrimary
        self.fallbackBase = d.string(forKey: "serverFallback") ?? legacy ?? Self.defaultFallback
        self.autoFallback = d.object(forKey: "serverAuto") as? Bool ?? true
        self.active = Self.sanitized(primaryBase) ?? Self.sanitized(fallbackBase)
    }

    /// Keep scheme + host + port only (so a pasted “…/library” URL still works).
    static func sanitized(_ s: String) -> URL? {
        let t = s.trimmingCharacters(in: .whitespacesAndNewlines)
            .trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        guard var c = URLComponents(string: t), let host = c.host, !host.isEmpty else { return nil }
        if c.scheme == nil { c.scheme = "http" }
        c.path = ""
        c.query = nil
        c.fragment = nil
        return c.url
    }

    var primaryURL: URL? { Self.sanitized(primaryBase) }
    var fallbackURL: URL? { Self.sanitized(fallbackBase) }
    var baseURL: URL? { active ?? primaryURL ?? fallbackURL }

    func absoluteURL(_ path: String?) -> URL? {
        guard let path, !path.isEmpty else { return nil }
        if path.hasPrefix("http") { return URL(string: path) }
        guard let base = baseURL else { return nil }
        return URL(string: path, relativeTo: base)?.absoluteURL
    }

    /// Candidate stream URLs for playback. The tunnel works anywhere, so it
    /// is tried first; the LAN fallback is for when the tunnel is down. With
    /// auto-fallback off, only the active base is used. `play()` walks this
    /// list when an item fails, so a stale `active` (e.g. LAN while on
    /// cellular) cannot strand playback.
    func playbackURLs(_ path: String?) -> [URL] {
        guard let path, !path.isEmpty else { return [] }
        // Resolved base first: a stale primary (dead host) must never strand
        // playback when `ensureResolved()` already chose a working base.
        let bases: [URL?] = autoFallback ? [active, primaryURL, fallbackURL] : [baseURL]
        var seen = Set<String>()
        return bases.compactMap { $0 }.compactMap { base -> URL? in
            if path.hasPrefix("http") { return URL(string: path) }
            return URL(string: path, relativeTo: base)?.absoluteURL
        }.filter { seen.insert($0.absoluteString).inserted }
    }

    /// Local thumbnail URL (may 404 when the file isn't ready yet).
    func videoThumbnail(_ v: VideoDto) -> URL? {
        absoluteURL(v.thumbnailUrl)
    }

    /// YouTube CDN fallback (mirrors the web card): used when the local
    /// thumbnail is missing/failed, so cards never sit empty.
    func ytThumbnail(_ v: VideoDto) -> URL? {
        ytThumbnail(youtubeId: v.youtubeVideoId, live: v.isCurrentlyLive)
    }

    func ytThumbnail(youtubeId: String?, live: Bool) -> URL? {
        guard let yt = youtubeId, !yt.isEmpty else { return nil }
        let leaf = live ? "hqdefault_live.jpg" : "hqdefault.jpg"
        return URL(string: "https://i.ytimg.com/vi/\(yt)/\(leaf)")
    }

    // MARK: - Transport with fallback

    private func check(_ base: URL) async -> Bool {
        do {
            var req = URLRequest(url: base.appendingPathComponent("/api/v1/health"), timeoutInterval: 12)
            req.setValue("application/json", forHTTPHeaderField: "Accept")
            let (_, resp) = try await URLSession.shared.data(for: req)
            return (resp as? HTTPURLResponse)?.statusCode == 200
        } catch { return false }
    }

    /// Pick primary if healthy, else fallback. Called on launch + from Settings.
    func ensureResolved() async {
        if let p = primaryURL, await check(p) {
            await MainActor.run { active = p; activeLabel = "Primary"; resolved = true }
        } else if let f = fallbackURL, await check(f) {
            await MainActor.run { active = f; activeLabel = "Fallback (LAN)"; resolved = true }
        } else {
            await MainActor.run { active = primaryURL; activeLabel = "Primary (unreachable)"; resolved = true }
        }
    }

    func usePrimary() { active = primaryURL; activeLabel = "Primary" }
    func useFallback() { active = fallbackURL; activeLabel = "Fallback (LAN)" }

    private func data(for path: String, method: String = "GET",
                      query: [String: String] = [:],
                      body: [String: Any]? = nil,
                      timeout: TimeInterval = 25,
                      expectJSON: Bool = false) async throws -> Data {
        let bases: [URL] = {
            guard autoFallback else { return [baseURL].compactMap { $0 } }
            let cur = baseURL
            let other = (cur == primaryURL) ? fallbackURL : primaryURL
            return [cur, other].compactMap { $0 }
        }()
        var lastError: Error = URLError(.badURL)
        for (i, base) in bases.enumerated() {
            do {
                var comps = URLComponents(url: base.appendingPathComponent(path), resolvingAgainstBaseURL: false)!
                if !query.isEmpty {
                    comps.queryItems = query.map { URLQueryItem(name: $0.key, value: $0.value) }
                }
                guard let url = comps.url else { throw URLError(.badURL) }
                var req = URLRequest(url: url, timeoutInterval: timeout)
                req.httpMethod = method
                req.setValue("application/json", forHTTPHeaderField: "Accept")
                if let body {
                    req.setValue("application/json", forHTTPHeaderField: "Content-Type")
                    req.httpBody = try JSONSerialization.data(withJSONObject: body)
                }
                let (d, resp) = try await URLSession.shared.data(for: req)
                guard let http = resp as? HTTPURLResponse, http.statusCode < 400 else {
                    throw URLError(.badServerResponse)
                }
                if expectJSON {
                    let mime = (http.mimeType ?? "").lowercased()
                    guard mime == "application/json" || mime.hasSuffix("+json") else {
                        throw APIClientError.nonJSONResponse(path: path, contentType: http.mimeType)
                    }
                }
                if i == 1 {
                    // We failed over — remember it.
                    let b = base
                    await MainActor.run {
                        active = b
                        activeLabel = (b == primaryURL) ? "Primary" : "Fallback (LAN)"
                    }
                }
                return d
            } catch let e as URLError where
                (e.code == .timedOut || e.code == .cannotConnectToHost ||
                 e.code == .cannotFindHost || e.code == .networkConnectionLost ||
                 e.code == .notConnectedToInternet || e.code == .dnsLookupFailed)
                && i == 0 && bases.count > 1 {
                lastError = e
                continue // try the other base
            }
        }
        throw lastError
    }

    private func get<T: Decodable>(_ path: String, query: [String: String] = [:], timeout: TimeInterval = 25) async throws -> T {
        let d = try await data(for: path, query: query, timeout: timeout, expectJSON: true)
        return try JSONDecoder().decode(T.self, from: d)
    }

    private func send(_ path: String, method: String, query: [String: String] = [:], body: [String: Any]? = nil) async throws {
        _ = try await data(for: path, method: method, query: query, body: body)
    }

    private func sendDecode<T: Decodable>(_ path: String, method: String, body: [String: Any]? = nil, timeout: TimeInterval = 25) async throws -> T {
        let d = try await data(for: path, method: method, body: body, timeout: timeout, expectJSON: true)
        return try JSONDecoder().decode(T.self, from: d)
    }

    // MARK: - Library / videos

    func fetchVideos(page: Int = 1, pageSize: Int = 30, search: String = "",
                     watched: String = "all", channelId: String? = nil,
                     duplicateState: String? = nil, videoType: String? = nil,
                     hasCaptions: Bool? = nil,
                     sort: String = "publishedAt", direction: String = "desc") async throws -> Paged<VideoDto> {
        var q: [String: String] = [
            "page": "\(page)", "pageSize": "\(pageSize)",
            "sort": sort, "direction": direction, "watched": watched,
            "includeDuplicates": "true",
        ]
        if !search.isEmpty { q["search"] = search }
        if let channelId, !channelId.isEmpty { q["channelId"] = channelId }
        if let duplicateState, !duplicateState.isEmpty { q["duplicateState"] = duplicateState }
        if let videoType, !videoType.isEmpty { q["videoType"] = videoType }
        if let hasCaptions { q["hasCaptions"] = hasCaptions ? "true" : "false" }
        return try await get("/api/v1/videos", query: q)
    }

    func fetchVideo(id: String) async throws -> VideoDetail {
        try await get("/api/v1/videos/\(id)")
    }

    func fetchChannels() async throws -> [ChannelDto] {
        try await get("/api/v1/channels")
    }

    func fetchDashboard() async throws -> DashboardDto {
        try await get("/api/v1/dashboard")
    }

    func fetchHealth() async throws -> Bool {
        guard let base = baseURL else { return false }
        return await check(base)
    }

    /// Mirrors web playback.ts: throttled 5s PUT while playing + final save on pause/end.
    /// Offline → queued in the outbox (item 35), never a silent no-op.
    func putProgress(id: String, position: Double, duration: Double) async {
        guard duration.isFinite, duration > 0, position.isFinite else { return }
        guard OfflineMonitor.shared.online else {
            Outbox.shared.enqueue(kind: "progress", a: id, b: "\(position)", c: "\(duration)")
            return
        }
        try? await send("/api/v1/videos/\(id)/progress", method: "PUT",
                        body: ["positionSeconds": position, "durationSeconds": duration])
    }

    /// Raw PUT used by the outbox flush (online path only).
    func putProgressRaw(id: String, position: Double, duration: Double) async {
        try? await send("/api/v1/videos/\(id)/progress", method: "PUT",
                        body: ["positionSeconds": position, "durationSeconds": duration])
    }

    func markWatched(id: String) async throws {
        guard OfflineMonitor.shared.online else {
            Outbox.shared.enqueue(kind: "markWatched", a: id)
            return
        }
        try await send("/api/v1/videos/\(id)/mark-watched", method: "POST")
    }

    func markUnwatched(id: String) async throws {
        guard OfflineMonitor.shared.online else {
            Outbox.shared.enqueue(kind: "markUnwatched", a: id)
            return
        }
        try await send("/api/v1/videos/\(id)/mark-unwatched", method: "POST")
    }

    func downloadVideo(id: String) async throws {
        try await send("/api/v1/videos/\(id)/download", method: "POST")
    }

    func deleteVideo(id: String, deleteMedia: Bool) async throws {
        // NOTE: query goes through the `query:` dict — appending "?…" to the
        // path gets percent-encoded and the flag never reaches the server.
        try await send("/api/v1/videos/\(id)", method: "DELETE",
                       query: deleteMedia ? ["deleteMedia": "true"] : [:])
    }

    // MARK: - Channels management (mirrors ChannelsPage)

    func createChannel(input: String, downloadLatest: Bool = false) async throws {
        try await send("/api/v1/channels", method: "POST",
                       body: ["input": input, "monitorUploads": true, "monitorLive": true,
                              "downloadLatestNow": downloadLatest])
    }

    func updateChannel(id: String, patch: [String: Any]) async throws {
        try await send("/api/v1/channels/\(id)", method: "PUT", body: patch)
    }

    func deleteChannel(id: String, deleteMedia: Bool = false) async throws {
        // NOTE: query goes through the `query:` dict — appending "?…" to the
        // path gets percent-encoded and the flag never reaches the server.
        try await send("/api/v1/channels/\(id)", method: "DELETE",
                       query: deleteMedia ? ["deleteMedia": "true"] : [:])
    }

    func scanChannel(id: String) async throws {
        try await send("/api/v1/channels/\(id)/scan", method: "POST")
    }

    func backfillChannel(id: String, count: Int) async throws {
        try await send("/api/v1/channels/\(id)/backfill", method: "POST", body: ["count": count])
    }

    // MARK: - Video comments (mirrors CommentsSection)

    func fetchVideoComments(id: String) async throws -> [VideoCommentDto] {
        try await get("/api/v1/videos/\(id)/comments")
    }

    func refreshVideoComments(id: String) async throws -> [VideoCommentDto] {
        try await sendDecode("/api/v1/videos/\(id)/comments/refresh", method: "POST")
    }

    func markVideoThreadsRead(videoId: String) async throws {
        try await send("/api/v1/comments/videos/\(videoId)/read", method: "POST")
    }

    // MARK: - Forum (mirrors ForumPage / VideoThreadPage / UserActivityPage)

    func fetchForum(page: Int = 1, pageSize: Int = 20, hideRead: Bool = true,
                    sort: String = "active", search: String = "",
                    channelId: String? = nil, videoId: String? = nil,
                    showHidden: Bool = false) async throws -> ForumFeedDto {
        var q: [String: String] = ["page": "\(page)", "pageSize": "\(pageSize)",
                                   "hideRead": hideRead ? "true" : "false", "sort": sort,
                                   "showHidden": showHidden ? "true" : "false"]
        if !search.isEmpty { q["search"] = search }
        if let channelId, !channelId.isEmpty { q["channelId"] = channelId }
        if let videoId { q["videoId"] = videoId }
        return try await get("/api/v1/comments", query: q)
    }

    /// Forum video index (web ForumPage): one row per video with counts.
    func fetchForumVideos(page: Int = 1, pageSize: Int = 20, search: String = "",
                          channelId: String? = nil, sort: String = "active",
                          hideRead: Bool = true) async throws -> ForumVideosDto {
        var q: [String: String] = ["page": "\(page)", "pageSize": "\(pageSize)",
                                   "sort": sort, "hideRead": hideRead ? "true" : "false"]
        if !search.isEmpty { q["search"] = search }
        if let channelId, !channelId.isEmpty { q["channelId"] = channelId }
        return try await get("/api/v1/comments/videos", query: q)
    }

    func fetchThread(id: String) async throws -> ForumThreadDetailDto {
        try await get("/api/v1/comments/\(id)")
    }

    func markThreadRead(id: String) async throws {
        guard OfflineMonitor.shared.online else {
            Outbox.shared.enqueue(kind: "markRead", a: id)
            return
        }
        try await send("/api/v1/comments/\(id)/read", method: "POST")
    }

    func markThreadUnread(id: String) async throws {
        guard OfflineMonitor.shared.online else {
            Outbox.shared.enqueue(kind: "markUnread", a: id)
            return
        }
        try await send("/api/v1/comments/\(id)/unread", method: "POST")
    }

    func hideThread(id: String) async throws {
        try await send("/api/v1/comments/\(id)/hide", method: "POST")
    }

    func unhideThread(id: String) async throws {
        try await send("/api/v1/comments/\(id)/unhide", method: "POST")
    }

    func fetchAuthorActivity(author: String, page: Int = 1) async throws -> AuthorActivityDto {
        try await get("/api/v1/comments/by-author",
                      query: ["author": author, "page": "\(page)", "pageSize": "30"])
    }

    // MARK: - Blocked authors + friends

    func fetchBlockedAuthors() async throws -> [BlockedAuthorDto] {
        try await get("/api/v1/comments/blocked-authors")
    }

    func blockAuthor(authorName: String, authorChannelId: String? = nil,
                     reason: String? = nil, youtubeCommentId: String? = nil,
                     videoId: String? = nil) async throws {
        var b: [String: Any] = ["authorName": authorName]
        if let authorChannelId { b["authorChannelId"] = authorChannelId }
        if let reason { b["reason"] = reason }
        if let youtubeCommentId { b["youtubeCommentId"] = youtubeCommentId }
        if let videoId { b["videoId"] = videoId }
        try await send("/api/v1/comments/blocked-authors", method: "POST", body: b)
    }

    func unblockAuthor(id: String) async throws {
        try await send("/api/v1/comments/blocked-authors/\(id)", method: "DELETE")
    }

    func unblockAuthorByName(_ name: String) async throws {
        try await send("/api/v1/comments/blocked-authors/by-author", method: "DELETE", query: ["authorName": name])
    }

    func fetchFriends() async throws -> [CommentFriendDto] {
        try await get("/api/v1/comments/friends")
    }

    func addFriend(authorName: String, authorChannelId: String? = nil) async throws {
        var b: [String: Any] = ["authorName": authorName]
        if let authorChannelId { b["authorChannelId"] = authorChannelId }
        try await send("/api/v1/comments/friends", method: "POST", body: b)
    }

    func removeFriend(id: String) async throws {
        try await send("/api/v1/comments/friends/\(id)", method: "DELETE")
    }

    // MARK: - Reco (experimental authenticated homepage feed)

    func fetchRecoStatus() async throws -> RecoStatusDto {
        try await get("/api/v1/reco/status")
    }

    func fetchRecoFeed(limit: Int = 40, refresh: Bool = false) async throws -> RecoFeedDto {
        try await get("/api/v1/reco/feed", query: ["limit": "\(limit)", "refresh": refresh ? "1" : "0"])
    }

    func importRecoVideo(youtubeId: String) async throws -> RecoImportDto {
        let data = try await data(for: "/api/v1/reco/import/\(youtubeId)", method: "POST")
        return try JSONDecoder().decode(RecoImportDto.self, from: data)
    }

    func fetchRecoImportStatus(youtubeId: String) async throws -> RecoImportStatusDto {
        try await get("/api/v1/reco/import/\(youtubeId)/status")
    }

    // MARK: - Playlists (mirrors PlaylistsPage / PlaylistDetailPage)

    func fetchPlaylists() async throws -> [PlaylistDto] {
        try await get("/api/v1/playlists")
    }

    func fetchPlaylist(id: String) async throws -> PlaylistDetailDto {
        try await get("/api/v1/playlists/\(id)", query: ["sort": "uploadDate", "direction": "desc"])
    }

    func createPlaylist(name: String, description: String? = nil) async throws {
        var b: [String: Any] = ["name": name]
        if let description { b["description"] = description }
        try await send("/api/v1/playlists", method: "POST", body: b)
    }

    func renamePlaylist(id: String, name: String) async throws {
        try await send("/api/v1/playlists/\(id)", method: "PUT", body: ["name": name])
    }

    func deletePlaylist(id: String) async throws {
        try await send("/api/v1/playlists/\(id)", method: "DELETE")
    }

    func addPlaylistVideo(playlistId: String, videoId: String) async throws {
        try await send("/api/v1/playlists/\(playlistId)/videos", method: "POST", body: ["videoId": videoId])
    }

    func removePlaylistVideo(playlistId: String, videoId: String) async throws {
        try await send("/api/v1/playlists/\(playlistId)/videos/\(videoId)", method: "DELETE")
    }

    // MARK: - Jobs (mirrors JobsPage)

    func fetchJobs(page: Int = 1, pageSize: Int = 30, status: String? = nil) async throws -> Paged<JobDto> {
        var q: [String: String] = ["page": "\(page)", "pageSize": "\(pageSize)"]
        if let status { q["status"] = status }
        return try await get("/api/v1/jobs", query: q)
    }

    func fetchJobLogs(id: String) async throws -> [JobLogDto] {
        try await get("/api/v1/jobs/\(id)/logs")
    }

    func cancelJob(id: String) async throws {
        try await send("/api/v1/jobs/\(id)/cancel", method: "POST")
    }

    func clearJobs(status: String? = nil) async throws {
        var q: [String: String] = [:]
        if let status { q["status"] = status }
        try await send("/api/v1/jobs", method: "DELETE", query: q)
    }

    func retryJob(id: String) async throws {
        try await send("/api/v1/jobs/\(id)/retry", method: "POST")
    }

    // MARK: - Diagnostics / duplicates / server settings

    func fetchDiagnostics() async throws -> DiagnosticsDto {
        try await get("/api/v1/diagnostics")
    }

    func verifyLibrary() async throws {
        try await send("/api/v1/diagnostics/verify-library", method: "POST")
    }

    func fetchStorageAudit() async throws -> StorageAuditDto {
        try await get("/api/v1/diagnostics/storage-audit")
    }

    // MARK: - Diagnostics control center

    func fetchFastDiagnostics() async throws -> FastDiagnosticsDto {
        try await get("/api/v1/diagnostics/fast", timeout: 10)
    }

    /// Dedicated Google quota state. The backend returns a cached snapshot
    /// immediately and never waits on Google. Older backends serve the SPA
    /// HTML here, which is rejected as a non-JSON response. A literal JSON
    /// `null` is treated as an explicit empty result, not a fake snapshot.
    func fetchYouTubeQuota() async throws -> YouTubeQuotaDto {
        let d = try await data(for: "/api/v1/diagnostics/youtube-quota", timeout: 10, expectJSON: true)
        let wrapper = try JSONDecoder().decode(YouTubeQuotaDto?.self, from: d)
        guard let dto = wrapper else { throw APIClientError.emptyQuotaResponse }
        return dto
    }

    func fetchStorageDiagnostics() async throws -> StorageDiagnosticsDto {
        try await get("/api/v1/diagnostics/storage", timeout: 10)
    }

    func recoverStorage() async throws -> StorageRecoverDto {
        try await sendDecode("/api/v1/diagnostics/storage/recover", method: "POST", timeout: 10)
    }

    func probeStorage() async throws -> StorageProbeDto {
        try await sendDecode("/api/v1/diagnostics/storage/probe", method: "POST", timeout: 20)
    }

    func fetchDiagnosticsAlerts() async throws -> DiagnosticsAlertsDto {
        try await get("/api/v1/diagnostics/alerts", timeout: 10)
    }

    func sendTestAlert() async throws -> AlertTestDto {
        try await sendDecode("/api/v1/diagnostics/alerts/test", method: "POST", timeout: 20)
    }

    func fetchRecoveryEvents(page: Int = 1, pageSize: Int = 20) async throws -> RecoveryPageDto {
        try await get("/api/v1/diagnostics/recovery", query: ["page": "\(page)", "pageSize": "\(pageSize)"], timeout: 10)
    }

    func fetchDiagnosticsJobs() async throws -> DiagnosticsJobsSummaryDto {
        try await get("/api/v1/diagnostics/jobs/summary", timeout: 10)
    }

    func startStorageAudit() async throws -> AuditStartDto {
        try await sendDecode("/api/v1/diagnostics/storage/audit", method: "POST", timeout: 10)
    }

    func fetchAuditStatus(jobId: String) async throws -> AuditStatusDto {
        try await get("/api/v1/diagnostics/storage/audit/\(jobId)", timeout: 10)
    }

    func enqueueVerifyLibrary() async throws -> JobAcceptedDto {
        try await sendDecode("/api/v1/diagnostics/verify-library", method: "POST", timeout: 10)
    }

    func fetchJob(id: String) async throws -> JobLiteDto {
        try await get("/api/v1/jobs/\(id)", timeout: 10)
    }

    func fetchDuplicates(minScore: Double = 0.5, channelId: String? = nil,
                         includeWatched: Bool = false) async throws -> DuplicatesAuditDto {
        var q: [String: String] = ["minScore": "\(minScore)"]
        if let channelId, !channelId.isEmpty { q["channelId"] = channelId }
        if includeWatched { q["includeWatched"] = "true" }
        return try await get("/api/v1/diagnostics/duplicates", query: q)
    }

    func fetchServerSettings() async throws -> [String: String] {
        let raw: [String: LenientString] = try await get("/api/v1/settings")
        return raw.mapValues { $0.value }
    }

    func updateServerSettings(_ values: [String: String]) async throws {
        try await send("/api/v1/settings", method: "PUT", body: values)
    }
}
