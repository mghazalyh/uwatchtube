import SwiftUI
import UIKit

/// Experimental Reco feed: the signed-in YouTube homepage, filtered to the
/// last RecoMaxAgeDays and newest-first. Tapping a NEW item imports it through
/// the normal backend download pipeline, then opens the standard player when
/// ready. No Reco-specific player or downloader.
struct RecoView: View {
    @EnvironmentObject var api: APIClient
    @Environment(\.scenePhase) private var scenePhase

    @State private var feed: RecoFeedDto?
    @State private var status: RecoStatusDto?
    @State private var loading = true
    @State private var error: String?
    @State private var confirmTarget: RecoItemDto?
    @State private var importing = false
    @State private var imports: [String: ImportState] = [:]
    @State private var pollTasks: [String: Task<Void, Never>] = [:]
    @State private var nav: LocalVideoRef?
    @State private var hiddenVideos: Set<String> =
        Set(UserDefaults.standard.stringArray(forKey: "recoHiddenVideos") ?? [])
    @State private var hiddenChannels: Set<String> =
        Set(UserDefaults.standard.stringArray(forKey: "recoHiddenChannels") ?? [])
    @Environment(\.openURL) private var openURL

    struct ImportState: Equatable {
        var state: String
        var progress: Double?
        var error: String?
    }

    struct LocalVideoRef: Identifiable, Hashable {
        let id: String
    }

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 12) {
                header
                if status?.cookiesPresent == false {
                    banner("YouTube cookies are missing on the server. Re-export cookies.txt.", .orange)
                }
                if let error {
                    errorCard(error)
                } else if loading && feed == nil {
                    skeleton
                } else if let items = feed?.items, visible(items).isEmpty {
                    emptyCard
                } else if let items = feed?.items {
                    ForEach(visible(items)) { item in
                        card(item)
                            .contextMenu { menu(for: item) }
                    }
                    if let f = feed {
                        Text("Updated \(timeAgo(f.generatedAtUtc))\(f.fromCache ? " · cached" : "") · newest first · ≤\(f.maxAgeDays) days")
                            .font(.caption2).foregroundStyle(T.faint)
                            .frame(maxWidth: .infinity, alignment: .center)
                    }
                }
                Color.clear.frame(height: 100)
            }
            .padding(16)
        }
        .background(T.bg)
        .refreshable { await load(refresh: true) }
        .task { await load(refresh: false) }
        .onDisappear { cancelPolls() }
        .navigationDestination(item: $nav) { ref in
            VideoDetailView(videoId: ref.id)
        }
        .sheet(item: $confirmTarget) { item in
            confirmSheet(item)
        }
    }

    // MARK: - Header

    private var header: some View {
        VStack(alignment: .leading, spacing: 4) {
            Text("Reco")
                .font(.system(size: 28, weight: .black))
                .foregroundStyle(LinearGradient(colors: [.white, T.accent], startPoint: .leading, endPoint: .trailing))
            HStack(spacing: 6) {
                Label("YouTube homepage", systemImage: "sparkles")
                if let s = status {
                    Text("· \(s.importsRemainingToday)/\(s.importCapPerDay) imports left today")
                }
            }
            .font(.caption).foregroundStyle(T.sub)
        }
    }

    private func channelKey(_ item: RecoItemDto) -> String {
        if let cid = item.channelId, !cid.isEmpty { return "id:" + cid }
        return "name:" + (item.channelTitle ?? "").lowercased()
    }

    private func visible(_ items: [RecoItemDto]) -> [RecoItemDto] {
        items.filter { !hiddenVideos.contains($0.youTubeVideoId) && !hiddenChannels.contains(channelKey($0)) }
    }

    @ViewBuilder
    private func menu(for item: RecoItemDto) -> some View {
        let state = imports[item.youTubeVideoId]?.state ?? item.libraryState
        Button {
            open(item)
        } label: {
            Label(state == "ready" ? "Play" : state == "failed" ? "Retry import" : "Download & Play",
                  systemImage: state == "ready" ? "play.fill" : "arrow.down.circle")
        }
        Button {
            openOnYouTube(item)
        } label: {
            Label("Open on YouTube", systemImage: "arrow.up.right.square")
        }
        if let cid = item.channelId, !cid.isEmpty {
            Button {
                Task { await subscribe(item, channelId: cid) }
            } label: {
                Label("Subscribe to channel", systemImage: "plus.circle")
            }
        }
        Button {
            copyLink(item)
        } label: {
            Label("Copy link", systemImage: "link")
        }
        if let url = URL(string: "https://www.youtube.com/watch?v=\(item.youTubeVideoId)") {
            ShareLink(item: url) {
                Label("Share", systemImage: "square.and.arrow.up")
            }
        }
        Button(role: .destructive) {
            hideVideo(item)
        } label: {
            Label("Not interested", systemImage: "hand.thumbsdown")
        }
        Button(role: .destructive) {
            hideChannel(item)
        } label: {
            Label("Hide channel", systemImage: "eye.slash")
        }
    }

    private func openOnYouTube(_ item: RecoItemDto) {
        H.tap()
        if let app = URL(string: "youtube://watch?v=\(item.youTubeVideoId)"), UIApplication.shared.canOpenURL(app) {
            openURL(app)
        } else if let web = URL(string: "https://www.youtube.com/watch?v=\(item.youTubeVideoId)") {
            openURL(web)
        }
    }

    private func copyLink(_ item: RecoItemDto) {
        H.tap()
        UIPasteboard.general.string = "https://www.youtube.com/watch?v=\(item.youTubeVideoId)"
        ToastCenter.shared.showOK("Link copied.")
    }

    private func subscribe(_ item: RecoItemDto, channelId: String) async {
        H.tap()
        do {
            try await api.createChannel(input: channelId, downloadLatest: false)
            ToastCenter.shared.showOK("Subscribed to \(item.channelTitle ?? "channel") — it will stop appearing in Reco.")
            await load(refresh: true)
        } catch {
            ToastCenter.shared.showError("Couldn't subscribe — \(error.localizedDescription)")
        }
    }

    private func hideVideo(_ item: RecoItemDto) {
        H.tap()
        let id = item.youTubeVideoId
        hiddenVideos.insert(id)
        saveHidden()
        ToastCenter.shared.show("Hidden.", undo: {
            hiddenVideos.remove(id)
            saveHidden()
        })
    }

    private func hideChannel(_ item: RecoItemDto) {
        H.tap()
        let key = channelKey(item)
        hiddenChannels.insert(key)
        saveHidden()
        ToastCenter.shared.show("Channel hidden.", undo: {
            hiddenChannels.remove(key)
            saveHidden()
        })
    }

    private func saveHidden() {
        UserDefaults.standard.set(Array(hiddenVideos), forKey: "recoHiddenVideos")
        UserDefaults.standard.set(Array(hiddenChannels), forKey: "recoHiddenChannels")
    }

    // MARK: - Card

    private func card(_ item: RecoItemDto) -> some View {
        let state = imports[item.youTubeVideoId]?.state ?? item.libraryState
        return VStack(alignment: .leading, spacing: 8) {
            Button {
                open(item)
            } label: {
                VStack(alignment: .leading, spacing: 8) {
                    ZStack(alignment: .topLeading) {
                        Thumb(url: api.absoluteURL(item.thumbnailUrl))
                        HStack {
                            stateBadge(state)
                            Spacer()
                            DurationBadge(seconds: item.durationSeconds)
                        }
                        .padding(8)
                    }
                    VStack(alignment: .leading, spacing: 3) {
                        Text(item.title).font(.subheadline).bold()
                            .foregroundStyle(.white).lineLimit(2)
                        Text("\(item.channelTitle ?? "") · \(timeAgo(item.publishedAtUtc)) · \(formatViews(item.viewCount))")
                            .font(.caption).foregroundStyle(T.sub).lineLimit(1)
                    }
                    if state == "downloading" || state == "processing" {
                        ProgressView(value: (imports[item.youTubeVideoId]?.progress ?? 0) / 100)
                            .tint(T.accent)
                    }
                    if let err = imports[item.youTubeVideoId]?.error, !err.isEmpty {
                        Text(err).font(.caption2).foregroundStyle(T.accent).lineLimit(2)
                    }
                }
            }
            .buttonStyle(.plain)
            .disabled(state == "downloading" || state == "processing" || state == "queued")
        }
        .padding(12)
        .background(T.card)
        .clipShape(RoundedRectangle(cornerRadius: T.cardRadius))
    }

    private func stateBadge(_ state: String) -> some View {
        let (text, color): (String, Color) = switch state {
        case "ready": ("IN LIBRARY", T.ok)
        case "queued": ("QUEUED", .orange)
        case "downloading": ("DOWNLOADING", .orange)
        case "processing": ("PROCESSING", .orange)
        case "failed": ("FAILED", T.accent)
        default: ("NEW", T.accent)
        }
        return Text(text)
            .font(.caption2).bold().foregroundStyle(.white)
            .padding(.horizontal, 8).padding(.vertical, 4)
            .background(color).clipShape(Capsule())
    }

    // MARK: - Opening / importing

    private func open(_ item: RecoItemDto) {
        H.tap()
        let localState = imports[item.youTubeVideoId]?.state ?? item.libraryState
        if localState == "ready", let local = item.localVideoId {
            nav = LocalVideoRef(id: local)
            return
        }
        if localState == "failed" {
            // Explicit retry path: confirm again (counts as a new admission).
            confirmTarget = item
            return
        }
        confirmTarget = item
    }

    private func confirmSheet(_ item: RecoItemDto) -> some View {
        VStack(spacing: 16) {
            Capsule().fill(.white.opacity(0.3)).frame(width: 44, height: 5).padding(.top, 8)
            Text("Download and play?").font(.headline).foregroundStyle(.white)
            VStack(spacing: 6) {
                Text(item.title).font(.subheadline).bold()
                    .foregroundStyle(.white).multilineTextAlignment(.center).lineLimit(3)
                Text("\(item.channelTitle ?? "") · \(formatDuration(item.durationSeconds))")
                    .font(.caption).foregroundStyle(T.sub)
                Text("Storage depends on video quality. \(status.map { "\($0.importsRemainingToday) of \($0.importCapPerDay) imports left today." } ?? "")")
                    .font(.caption2).foregroundStyle(T.faint).multilineTextAlignment(.center)
            }
            HStack(spacing: 12) {
                Button("Cancel") { confirmTarget = nil }
                    .font(.subheadline).foregroundStyle(T.sub)
                    .padding(.horizontal, 20).padding(.vertical, 11)
                    .background(T.card2).clipShape(Capsule())
                Button(importing ? "Starting…" : "Download & Play") {
                    Task { await startImport(item) }
                }
                .font(.subheadline).bold().foregroundStyle(.white)
                .padding(.horizontal, 20).padding(.vertical, 11)
                .background(T.accent).clipShape(Capsule())
                .disabled(importing)
            }
            Spacer()
        }
        .padding(20)
        .presentationDetents([.height(340)])
        .presentationDragIndicator(.hidden)
        .preferredColorScheme(.dark)
    }

    private func startImport(_ item: RecoItemDto) async {
        await MainActor.run { importing = true }
        defer { Task { @MainActor in importing = false } }
        do {
            let res = try await api.importRecoVideo(youtubeId: item.youTubeVideoId)
            await MainActor.run {
                confirmTarget = nil
                imports[item.youTubeVideoId] = ImportState(state: res.state, progress: 0, error: nil)
                ToastCenter.shared.showOK("Queued — downloading now.")
            }
            if res.alreadyDownloaded || res.state == "ready", let local = res.localVideoId {
                await MainActor.run { nav = LocalVideoRef(id: local) }
                return
            }
            startPolling(item.youTubeVideoId)
        } catch {
            await MainActor.run {
                confirmTarget = nil
                ToastCenter.shared.showError("Import failed — \(error.localizedDescription)")
            }
        }
    }

    // MARK: - Polling (lifecycle-aware, one task per video)

    private func startPolling(_ ytId: String) {
        guard pollTasks[ytId] == nil else { return }
        pollTasks[ytId] = Task {
            while !Task.isCancelled {
                if scenePhase != .active {
                    try? await Task.sleep(nanoseconds: 1_500_000_000)
                    continue
                }
                do {
                    let s = try await api.fetchRecoImportStatus(youtubeId: ytId)
                    await MainActor.run {
                        imports[ytId] = ImportState(state: s.state, progress: s.progressPercent,
                                                     error: s.errorMessage)
                    }
                    if s.state == "ready", let local = s.localVideoId {
                        await MainActor.run { nav = LocalVideoRef(id: local) }
                        break
                    }
                    if s.state == "failed" || s.state == "absent" { break }
                } catch {
                    // Transient: keep polling; server state is authoritative.
                }
                try? await Task.sleep(nanoseconds: 2_000_000_000)
            }
            await MainActor.run { pollTasks[ytId] = nil }
        }
    }

    private func cancelPolls() {
        for (_, t) in pollTasks { t.cancel() }
        pollTasks.removeAll()
    }

    // MARK: - Loading / errors

    private func load(refresh: Bool) async {
        await MainActor.run { if feed == nil { loading = true }; error = nil }
        do {
            let st = try await api.fetchRecoStatus()
            await MainActor.run { status = st }
            if !st.enabled {
                await MainActor.run { loading = false; error = "Reco is disabled on the server." }
                return
            }
            let f = try await api.fetchRecoFeed(limit: 60, refresh: refresh)
            await MainActor.run { feed = f; loading = false }
        } catch {
            await MainActor.run {
                self.error = readable(error)
                loading = false
            }
        }
    }

    private func readable(_ e: Error) -> String {
        let text = e.localizedDescription
        if text.contains("feature_disabled") { return "Reco is disabled on the server." }
        if text.contains("cookies_missing") { return "YouTube cookies are missing on the server." }
        if text.contains("youtube_auth_failed") { return "YouTube rejected the saved session. Re-export cookies." }
        if text.contains("feed_empty") { return "YouTube returned no recommendations right now." }
        return "Couldn't load recommendations. \(text)"
    }

    private func banner(_ text: String, _ color: Color) -> some View {
        Text(text).font(.caption).foregroundStyle(.white)
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(10).background(color.opacity(0.25))
            .clipShape(RoundedRectangle(cornerRadius: 10))
    }

    private func errorCard(_ msg: String) -> some View {
        VStack(spacing: 10) {
            Image(systemName: "sparkles").font(.largeTitle).foregroundStyle(T.accent)
            Text(msg).font(.caption).foregroundStyle(T.sub).multilineTextAlignment(.center)
            Button("Try again") { Task { await load(refresh: true) } }
                .font(.subheadline).bold().foregroundStyle(.white)
                .padding(.horizontal, 20).padding(.vertical, 10)
                .background(T.accent).clipShape(Capsule())
        }
        .frame(maxWidth: .infinity).padding(.top, 40)
    }

    private var emptyCard: some View {
        VStack(spacing: 8) {
            Image(systemName: "sparkles").font(.largeTitle).foregroundStyle(T.faint)
            Text("No recent recommendations").foregroundStyle(.white).bold()
            Text("Nothing from your homepage in the last \(feed?.maxAgeDays ?? 14) days.")
                .font(.caption).foregroundStyle(T.sub)
        }
        .frame(maxWidth: .infinity).padding(.top, 60)
    }

    private var skeleton: some View {
        VStack(spacing: 14) {
            ForEach(0..<4, id: \.self) { _ in
                VStack(alignment: .leading, spacing: 8) {
                    RoundedRectangle(cornerRadius: T.cardRadius).fill(T.card)
                        .aspectRatio(16/9, contentMode: .fit)
                    RoundedRectangle(cornerRadius: 6).fill(T.card).frame(height: 16)
                }
            }
        }
        .redacted(reason: .placeholder)
    }
}
