import AVFoundation
import SwiftUI

/// Video surface backed by AVPlayerLayer. Unlike SwiftUI's VideoPlayer
/// (AVPlayerViewController), this never pauses when the app backgrounds —
/// audio just keeps going, like YouTube/Spotify.
struct PlayerVideoView: UIViewRepresentable {
    let player: AVPlayer?

    func makeUIView(context: Context) -> PlayerUIView {
        let v = PlayerUIView()
        v.playerLayer.player = player
        v.playerLayer.videoGravity = .resizeAspect
        return v
    }

    func updateUIView(_ uiView: PlayerUIView, context: Context) {
        if uiView.playerLayer.player !== player {
            uiView.playerLayer.player = player
        }
    }

    final class PlayerUIView: UIView {
        override static var layerClass: AnyClass { AVPlayerLayer.self }
        var playerLayer: AVPlayerLayer { layer as! AVPlayerLayer }
    }
}

// MARK: - Detail

struct VideoDetailView: View {
    @EnvironmentObject var api: APIClient
    @EnvironmentObject var player: PlayerManager
    @Environment(\.dismiss) private var dismissDetail
    let videoId: String

    @State private var detail: VideoDetail?
    @State private var error: String?
    @State private var sheet: SheetKind?
    @State private var descOpen = false
    @State private var confirmDelete = false

    enum SheetKind: String, Identifiable {
        case player, playlist
        var id: String { rawValue }
    }

    var body: some View {
        ScrollView {
            if let v = detail?.video {
                hero(v)
                info(v)
                CommentsSection(videoId: videoId, total: detail?.video.commentCount)
                    .padding(16)
                    .padding(.bottom, 90)
            } else if error != nil {
                VStack(spacing: 10) {
                    Image(systemName: "exclamationmark.triangle.fill")
                        .font(.largeTitle).foregroundStyle(T.accent)
                    Text("Failed to load video").foregroundStyle(.white).bold()
                    Button("Retry") { Task { await load() } }
                        .foregroundStyle(.white).padding(.horizontal, 20).padding(.vertical, 10)
                        .background(T.accent).clipShape(Capsule())
                }
                .padding(.top, 80)
            } else {
                VStack(spacing: 12) {
                    RoundedRectangle(cornerRadius: T.cardRadius).fill(T.card)
                        .aspectRatio(16/9, contentMode: .fit)
                    RoundedRectangle(cornerRadius: 6).fill(T.card).frame(height: 20)
                    RoundedRectangle(cornerRadius: 6).fill(T.card).frame(width: 160, height: 14)
                }
                .redacted(reason: .placeholder)
                .padding(16)
            }
        }
        .background(T.bg)
        .navigationBarTitleDisplayMode(.inline)
        .task { await load() }
        // Keep live/recording state fresh while watching, like the web page.
        .onReceive(Timer.publish(every: 15, on: .main, in: .common).autoconnect()) { _ in
            if detail?.video.isCurrentlyLive == true || detail?.video.isStorageOutage == true {
                Task { await load() }
            }
        }
        // ONE sheet only (fullscreen + sheet on the same view fight each other
        // and kill drag-to-dismiss — item: collapse must work first try).
        .sheet(item: $sheet) { kind in
            switch kind {
            case .player:
                PlayerView()
                    .presentationDetents([.medium, .large])
                    .presentationDragIndicator(.visible)
            case .playlist:
                AddToPlaylistSheet(videoId: videoId, onDone: { sheet = nil })
            }
        }
        // Single control path: the global bottom mini player (MiniPlayerBar).
        // The old sticky top video bar duplicated its play/pause and wasted
        // space, so it's gone — reopen the player from the hero Play button
        // or the mini bar. Playback itself is untouched.
    }

    // MARK: Hero thumbnail with gradient + floating play

    private func hero(_ v: VideoDto) -> some View {
        ZStack(alignment: .bottomLeading) {
            Thumb(url: api.absoluteURL(v.thumbnailUrl),
                  fallback: api.ytThumbnail(v), radius: 0)
            LinearGradient(colors: [.clear, .black.opacity(0.85)],
                           startPoint: .center, endPoint: .bottom)
            HStack(alignment: .bottom) {
                VStack(alignment: .leading, spacing: 4) {
                    if v.isCurrentlyLive { LiveBadge() }
                    Text(v.title).font(.title3).bold().foregroundStyle(.white).lineLimit(3)
                    Text("\(v.channelName) · \(formatViews(v.viewCount)) · \(timeAgo(v.publishedAtUtc))")
                        .font(.caption).foregroundStyle(.white.opacity(0.75))
                }
                Spacer()
                Button {
                    let at = detail?.progress?.positionSeconds ?? v.watchPosition
                    player.play(v, startAt: at, segments: detail?.segments ?? [])
                    if isPlayableVideo(v) { sheet = .player }
                } label: {
                    Image(systemName: "play.fill")
                        .font(.title2).foregroundStyle(.white)
                        .frame(width: 60, height: 60)
                        .background(
                            LinearGradient(colors: [T.accent, T.accent2],
                                           startPoint: .topLeading, endPoint: .bottomTrailing)
                        )
                        .clipShape(Circle())
                        .shadow(color: T.accent.opacity(0.5), radius: 16)
                }
            }
            .padding(16)
        }
        .aspectRatio(16/10, contentMode: .fit)
    }

    // MARK: Meta + actions

    private func info(_ v: VideoDto) -> some View {
        VStack(spacing: 14) {
            // Duplicate banner (web parity).
            if (v.isDuplicate || v.duplicateState == "PossibleDuplicate"),
               let dup = v.duplicateOf {
                NavigationLink(value: VideoRef(id: dup.id ?? "")) {
                    HStack(spacing: 8) {
                        Image(systemName: "doc.on.doc.fill").foregroundStyle(T.accent)
                        Text(v.isDuplicate ? "Duplicate" : "Possible duplicate")
                            .font(.caption).bold().foregroundStyle(.white)
                        if let s = v.duplicateScore {
                            Text("\(Int(s * 100))% like “\(dup.title ?? "")”")
                                .font(.caption).foregroundStyle(T.sub).lineLimit(1)
                        }
                    }
                    .padding(10)
                    .background(T.accent.opacity(0.15))
                    .clipShape(RoundedRectangle(cornerRadius: 10))
                }
                .buttonStyle(.plain)
            }
            // Partial-capture + live state (web parity).
            if v.isPartialCapture == true {
                Label("PARTIAL CAPTURE — recording was interrupted.",
                      systemImage: "exclamationmark.triangle.fill")
                .font(.caption).bold().foregroundStyle(.orange)
                .padding(10)
                .background(Color.orange.opacity(0.12))
                .clipShape(RoundedRectangle(cornerRadius: 10))
            }
            if v.isCurrentlyLive {
                HStack(spacing: 8) {
                    LiveBadge()
                    if let mode = v.captureMode {
                        Text(mode).font(.caption).foregroundStyle(T.sub)
                    }
                    if let err = v.captureError {
                        Text(err).font(.caption2).foregroundStyle(T.accent).lineLimit(1)
                    }
                }
            }

            let resumeAt = detail?.progress?.positionSeconds ?? v.watchPosition
            if isPlayableVideo(v) {
                Button {
                    H.tap()
                    player.play(v, startAt: resumeAt, segments: detail?.segments ?? [])
                    sheet = .player
                } label: {
                    Label(resumeAt > 5 ? "Resume · \(formatDuration(resumeAt))" : "Play now",
                          systemImage: "play.fill")
                    .font(.headline).foregroundStyle(.white)
                    .frame(maxWidth: .infinity).padding(.vertical, 14)
                    .background(
                        LinearGradient(colors: [T.accent, T.accent2],
                                       startPoint: .leading, endPoint: .trailing)
                    )
                    .clipShape(RoundedRectangle(cornerRadius: 14))
                }
                .accessibilityLabel(resumeAt > 5 ? "Resume video" : "Play video")
            } else if v.isStorageOutage {
                // Temporary NAS outage: never queue a duplicate download.
                VStack(spacing: 8) {
                    Button {
                        H.tap()
                        Task { await load() }
                    } label: {
                        Label("NAS reconnecting — Retry", systemImage: "externaldrive.badge.exclamationmark")
                            .font(.headline).foregroundStyle(.orange)
                            .frame(maxWidth: .infinity).padding(.vertical, 14)
                            .background(Color.orange.opacity(0.14))
                            .clipShape(RoundedRectangle(cornerRadius: 14))
                    }
                    .accessibilityLabel("Retry when NAS reconnects")
                    NavigationLink(destination: DiagnosticsView()) {
                        Label("View storage status", systemImage: "waveform.path.ecg")
                            .font(.caption).bold().foregroundStyle(T.accent)
                    }
                }
            } else {
                // Not on disk yet (pending/queued) or genuinely missing: queue it.
                Button {
                    H.tap()
                    Task {
                        do {
                            try await api.downloadVideo(id: v.id)
                            ToastCenter.shared.showOK("Download queued — play starts when it lands.")
                            await load()
                        } catch {
                            ToastCenter.shared.showError("Couldn't queue — \(error.localizedDescription)")
                        }
                    }
                } label: {
                    Label(v.mediaFileMissing ? "Redownload" : "Download first (\(v.downloadState ?? "pending"))",
                          systemImage: "arrow.down.circle.fill")
                    .font(.headline).foregroundStyle(.white)
                    .frame(maxWidth: .infinity).padding(.vertical, 14)
                    .background(T.card2)
                    .clipShape(RoundedRectangle(cornerRadius: 14))
                }
                .accessibilityLabel(v.mediaFileMissing ? "Redownload video" : "Download video")
            }

            HStack(spacing: 10) {
                stat(icon: "clock.fill", text: formatDuration(v.durationSeconds))
                stat(icon: "hand.thumbsup.fill", text: "\(v.likeCount ?? 0)")
                if v.hasCaptions { stat(icon: "captions.bubble.fill", text: "CC") }
                if v.isCompleted {
                    stat(icon: "checkmark.circle.fill", text: "Watched", color: T.ok)
                }
            }

            // Playlist + forum shortcuts (work while audio plays on).
            HStack(spacing: 10) {
                Button { sheet = .playlist } label: {
                    Label("Save", systemImage: "plus")
                        .font(.caption).bold().foregroundStyle(.white)
                        .padding(.horizontal, 16).padding(.vertical, 10)
                        .background(T.card2).clipShape(Capsule())
                }
                NavigationLink(destination: ForumVideoThreadsView(videoId: v.id)) {
                    Label("Threads", systemImage: "bubble.left.and.bubble.right.fill")
                        .font(.caption).bold().foregroundStyle(.white)
                        .padding(.horizontal, 16).padding(.vertical, 10)
                        .background(T.card2).clipShape(Capsule())
                }
                .buttonStyle(.plain)
            }

            HStack(spacing: 10) {
                Avatar(url: api.absoluteURL(v.channelThumbnailUrl), name: v.channelName, size: 44)
                VStack(alignment: .leading, spacing: 2) {
                    Text(v.channelName).font(.subheadline).bold().foregroundStyle(.white)
                    Text(v.availabilityLabel)
                        .font(.caption)
                        .foregroundStyle(v.isStorageOutage ? Color.orange : (v.mediaFileMissing ? T.accent : T.sub))
                }
                Spacer()
                Button(v.isCompleted ? "Unwatch" : "Watched") {
                    Task { await flipWatched(v) }
                }
                .font(.caption).bold().foregroundStyle(.white)
                .padding(.horizontal, 14).padding(.vertical, 8)
                .background(T.card2).clipShape(Capsule())
                .accessibilityLabel(v.isCompleted ? "Mark as unwatched" : "Mark as watched")
            }
            .padding(14)
            .background(T.card).clipShape(RoundedRectangle(cornerRadius: T.cardRadius))

            // Download / delete (web parity) with confirm on delete.
            HStack(spacing: 10) {
                if v.downloadState != "Downloaded" {
                    Button {
                        H.tap()
                        Task {
                            do {
                                try await api.downloadVideo(id: v.id)
                                ToastCenter.shared.showOK("Download queued.")
                                await load()
                            } catch {
                                ToastCenter.shared.showError("Couldn't queue — \(error.localizedDescription)")
                            }
                        }
                    } label: {
                        Label("Download", systemImage: "arrow.down.circle")
                            .font(.caption).bold().foregroundStyle(.white)
                            .padding(.horizontal, 16).padding(.vertical, 10)
                            .background(T.card2).clipShape(Capsule())
                    }
                }
                Spacer()
                Button(role: .destructive) { confirmDelete = true } label: {
                    Label("Delete", systemImage: "trash")
                        .font(.caption).bold().foregroundStyle(T.accent)
                        .padding(.horizontal, 16).padding(.vertical, 10)
                        .background(T.card2).clipShape(Capsule())
                }
                .accessibilityLabel("Delete video")
            }
            .confirmationDialog("Delete this video?", isPresented: $confirmDelete, titleVisibility: .visible) {
                Button("Delete record only", role: .destructive) {
                    Task { await removeVideo(v, media: false) }
                }
                Button("Delete record + files", role: .destructive) {
                    Task { await removeVideo(v, media: true) }
                }
                Button("Cancel", role: .cancel) {}
            } message: {
                Text("“\(v.title)” will be removed from your library.")
            }

            // Captions (web parity).
            if let caps = detail?.captions, !caps.isEmpty {
                VStack(alignment: .leading, spacing: 6) {
                    Text("Captions").font(.subheadline).bold().foregroundStyle(.white)
                    ForEach(caps, id: \.id) { c in
                        if let url = api.absoluteURL(c.url) {
                            Link(destination: url) {
                                Label("\(c.language ?? "?") (\(c.kind ?? ""))",
                                      systemImage: "captions.bubble")
                                .font(.caption).foregroundStyle(T.accent)
                            }
                        }
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(14)
                .background(T.card).clipShape(RoundedRectangle(cornerRadius: T.cardRadius))
            }

            if let d = v.description, !d.isEmpty {
                Button { withAnimation { descOpen.toggle() } } label: {
                    VStack(alignment: .leading, spacing: 6) {
                        Text("About").font(.subheadline).bold().foregroundStyle(.white)
                        Text(d).font(.caption).foregroundStyle(T.sub)
                            .lineLimit(descOpen ? nil : 3)
                    }
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(14)
                    .background(T.card).clipShape(RoundedRectangle(cornerRadius: T.cardRadius))
                }
                .buttonStyle(.plain)
            }

            Text("Audio keeps playing when you leave, lock the phone, or use other apps.")
                .font(.caption).foregroundStyle(T.faint)
                .multilineTextAlignment(.center)
        }
        .padding(16)
    }

    private func stat(icon: String, text: String, color: Color = .white) -> some View {
        Label(text, systemImage: icon)
            .font(.caption).bold().foregroundStyle(color)
            .padding(.horizontal, 12).padding(.vertical, 8)
            .background(T.card).clipShape(Capsule())
    }

    private func load() async {
        do {
            let d = try await api.fetchVideo(id: videoId)
            await MainActor.run { detail = d; error = nil }
        } catch {
            await MainActor.run { self.error = error.localizedDescription }
        }
    }

    /// Optimistic watched flip with rollback + toast (items 12/14/15).
    /// Lists merge the change via notification (no refetch jump).
    private func flipWatched(_ v: VideoDto) async {
        H.tap()
        let was = v.isCompleted
        await MainActor.run { detail?.video.isCompleted = !was }
        do {
            if was { try await api.markUnwatched(id: v.id) }
            else { try await api.markWatched(id: v.id) }
            NotificationCenter.default.post(
                name: .progressSaved, object: nil,
                userInfo: ["id": v.id, "position": v.watchPosition,
                           "duration": v.durationSeconds ?? 0, "completed": !was])
            ToastCenter.shared.showOK(was ? "Marked unwatched." : "Marked watched.")
            await load()
        } catch {
            await MainActor.run { detail?.video.isCompleted = was }
            ToastCenter.shared.showError("Couldn't update — \(error.localizedDescription)")
        }
    }

    private func removeVideo(_ v: VideoDto, media: Bool) async {
        H.tap()
        do {
            try await api.deleteVideo(id: v.id, deleteMedia: media)
            SessionRestore.shared.clear(videoId: v.id)
            NotificationCenter.default.post(
                name: .videoRemoved, object: nil, userInfo: ["id": v.id])
            ToastCenter.shared.showOK(media ? "Video + files deleted." : "Video deleted.")
            dismissDetail()
        } catch {
            ToastCenter.shared.showError("Couldn't delete — \(error.localizedDescription)")
        }
    }
}

// MARK: - Full player

struct PlayerView: View {
    @EnvironmentObject var player: PlayerManager
    @Environment(\.dismiss) var dismiss

    @State private var pos: Double = 0
    @State private var dur: Double = 1
    @State private var upNext: String?
    /// True while the finger is on the scrubber: the sync timer must not
    /// fight it, and seeks fire on release (not per-pixel).
    @State private var scrubbing = false

    /// Downward drag anywhere on the top half minimizes (dismisses the sheet).
    private var dismissDrag: some Gesture {
        DragGesture(minimumDistance: 15)
            .onEnded { value in
                if value.translation.height > 60
                    && abs(value.translation.width) < abs(value.translation.height) {
                    H.tap()
                    dismiss()
                }
            }
    }

    var body: some View {
        ZStack {
            T.bg.ignoresSafeArea()
            if let art = player.currentVideo.flatMap({ APIClient.shared.absoluteURL($0.thumbnailUrl) }) {
                Thumb(url: art, radius: 0)
                    .blur(radius: 60).opacity(0.35)
                    .ignoresSafeArea()
            }
            VStack(spacing: 18) {
                Capsule().fill(.white.opacity(0.3)).frame(width: 44, height: 5)
                    .padding(.top, 8)
                    // Explicit drag-to-minimize: works first try, independent of
                    // the sheet's own gesture (video layer can swallow touches).
                    .gesture(dismissDrag)
                if let p = player.player {
                    PlayerVideoView(player: p)
                        .frame(height: 230)
                        .clipShape(RoundedRectangle(cornerRadius: T.cardRadius))
                        .shadow(radius: 24)
                        .gesture(dismissDrag)
                } else {
                    ProgressView().frame(height: 230)
                }
                if let v = player.currentVideo {
                    VStack(spacing: 8) {
                        VStack(spacing: 4) {
                            Text(v.title).font(.headline).bold().foregroundStyle(.white)
                                .multilineTextAlignment(.center).lineLimit(2)
                            Text(v.channelName).font(.subheadline).foregroundStyle(T.sub)
                        if PlayQueue.shared.autoplay, let up = upNext {
                            Text("Up next: \(up)").font(.caption).foregroundStyle(T.accent).lineLimit(1)
                        } else if PlayQueue.shared.autoplay, let pre = player.upNextPreview {
                            Text("Up next: \(pre.title)").font(.caption).foregroundStyle(T.accent).lineLimit(1)
                        }
                        }
                        .padding(.horizontal)
                        // Info card: channel + stats so the sheet never feels empty.
                        HStack(spacing: 10) {
                            Avatar(url: APIClient.shared.absoluteURL(v.channelThumbnailUrl),
                                   name: v.channelName, size: 36)
                            VStack(alignment: .leading, spacing: 2) {
                                Text(v.channelName).font(.caption).bold().foregroundStyle(.white).lineLimit(1)
                                Text("\(formatViews(v.viewCount)) · \(v.likeCount ?? 0) likes · \(formatDuration(v.durationSeconds))")
                                    .font(.caption2).foregroundStyle(T.sub).lineLimit(1)
                                if v.isCurrentlyLive {
                                    Text("● LIVE NOW").font(.caption2).bold().foregroundStyle(T.live)
                                } else if !(v.downloadState ?? "").isEmpty {
                                    Text(v.downloadState ?? "").font(.caption2).foregroundStyle(T.faint)
                                }
                            }
                            Spacer()
                            if v.isCompleted {
                                Label("Watched", systemImage: "checkmark.circle.fill")
                                    .font(.caption2).bold().foregroundStyle(T.ok)
                            }
                        }
                        .padding(10)
                        .background(T.card)
                        .clipShape(RoundedRectangle(cornerRadius: 12))
                    }
                }
                // Scrubber: live preview while dragging, single tolerant seek
                // on release. The sync timer stays out of the way mid-drag.
                VStack(spacing: 6) {
                    Slider(value: $pos, in: 0...max(dur, 1), onEditingChanged: { editing in
                        scrubbing = editing
                        if !editing {
                            player.seekScrub(to: pos)
                            player.saveProgressNow()
                        }
                    })
                    .tint(T.accent)
                    .accessibilityLabel("Seek")
                    HStack {
                        Text(formatDuration(pos)).font(.caption).foregroundStyle(T.sub)
                        Spacer()
                        Text(formatDuration(dur)).font(.caption).foregroundStyle(T.sub)
                    }
                }
                .padding(.horizontal, 4)
                HStack(spacing: 28) {
                    Button { player.seek(by: -15) } label: {
                        Image(systemName: "gobackward.15").font(.title2)
                    }
                    .accessibilityLabel("Back 15 seconds")
                    Button { player.toggle() } label: {
                        Image(systemName: player.isPlaying ? "pause.circle.fill" : "play.circle.fill")
                            .font(.system(size: 68))
                            .foregroundStyle(
                                LinearGradient(colors: [T.accent, T.accent2],
                                               startPoint: .topLeading, endPoint: .bottomTrailing)
                            )
                    }
                    .accessibilityLabel(player.isPlaying ? "Pause" : "Play")
                    Button { player.seek(by: 15) } label: {
                        Image(systemName: "goforward.15").font(.title2)
                    }
                    .accessibilityLabel("Forward 15 seconds")
                    Button { player.playNext() } label: {
                        Image(systemName: "forward.end.fill").font(.title2)
                    }
                    .accessibilityLabel("Next video")
                }
                .foregroundStyle(.white)
                // Playback speed: 1x / 1.5x / 2x / 3x, remembered across videos.
                VStack(spacing: 10) {
                    HStack(spacing: 10) {
                        Image(systemName: "speedometer")
                            .foregroundStyle(player.speed > 1 ? T.accent : T.sub)
                        Text("Speed").font(.subheadline).bold().foregroundStyle(.white)
                        Spacer()
                        Text(speedLabel(player.speed))
                            .font(.caption).bold()
                            .foregroundStyle(player.speed > 1 ? T.accent : T.sub)
                    }
                    Picker("Playback speed", selection: Binding(
                        get: { player.speed },
                        set: { player.setSpeed($0) }
                    )) {
                        ForEach(PlayerManager.speedOptions, id: \.self) { s in
                            Text(speedLabel(s)).tag(s)
                        }
                    }
                    .pickerStyle(.segmented)
                    .accessibilityLabel("Playback speed")
                }
                .padding(12)
                .background(T.card)
                .clipShape(RoundedRectangle(cornerRadius: 12))
                // Audio boost: per-video gain for soft videos. Off unless you
                // enable it, and it never carries to the next video.
                VStack(spacing: 8) {
                    HStack(spacing: 10) {
                        Image(systemName: player.boostOn ? "speaker.wave.3.fill" : "speaker.wave.2")
                            .foregroundStyle(player.boostOn ? T.accent : T.sub)
                        Text("Audio boost").font(.subheadline).bold().foregroundStyle(.white)
                        Spacer()
                        if player.boostOn {
                            Text(String(format: "%.1f×", player.boostLevel))
                                .font(.caption).bold().foregroundStyle(T.accent)
                        }
                        Toggle("", isOn: Binding(
                            get: { player.boostOn },
                            set: { player.setBoost(on: $0) }
                        ))
                        .labelsHidden()
                        .tint(T.accent)
                        .accessibilityLabel("Audio boost for this video")
                    }
                    if player.boostOn {
                        HStack(spacing: 8) {
                            Text("1×").font(.caption2).foregroundStyle(T.faint)
                            Slider(value: Binding(
                                get: { player.boostLevel },
                                set: { player.setBoostLevel($0) }
                            ), in: 1...3, step: 0.1)
                            .tint(T.accent)
                            .accessibilityLabel("Boost level")
                            Text("3×").font(.caption2).foregroundStyle(T.faint)
                        }
                        Text("Boosted for this video only — the next one starts normal.")
                            .font(.caption2).foregroundStyle(T.faint)
                    }
                }
                .padding(12)
                .background(T.card)
                .clipShape(RoundedRectangle(cornerRadius: 12))
                HStack(spacing: 12) {
                    Button {
                        H.tap()
                        dismiss() // back to comments; sticky mini bar keeps video going
                    } label: {
                        Label("Minimize", systemImage: "chevron.down")
                            .font(.subheadline).bold().foregroundStyle(.white)
                            .padding(.horizontal, 18).padding(.vertical, 10)
                            .background(T.accent).clipShape(Capsule())
                    }
                    .accessibilityLabel("Minimize player, keep playing while browsing comments")
                    Button("Stop") {
                        H.tap()
                        player.pause()
                        dismiss()
                    }
                    .font(.subheadline).bold().foregroundStyle(.white.opacity(0.7))
                    .padding(.horizontal, 18).padding(.vertical, 10)
                    .background(.clear).clipShape(Capsule())
                }
                Text("Drag down or Minimize to browse comments — video keeps playing in the mini bar.")
                    .font(.caption).foregroundStyle(T.faint)
                    .multilineTextAlignment(.center)
                // Jump to this video's forum threads (auto-pulls latest).
                if player.currentVideo != nil {
                    Button { showComments() } label: {
                        Label("View comments", systemImage: "bubble.left.and.bubble.right.fill")
                            .font(.subheadline).bold().foregroundStyle(.white)
                            .frame(maxWidth: .infinity).padding(.vertical, 12)
                            .background(T.card2).clipShape(RoundedRectangle(cornerRadius: 12))
                    }
                    .accessibilityLabel("View comments for this video")
                }
                Spacer()
            }
            .padding(.horizontal, 20)
        }
        .preferredColorScheme(.dark)
        .onAppear { sync() }
        .onReceive(Timer.publish(every: 0.5, on: .main, in: .common).autoconnect()) { _ in sync() }
    }

    /// Drop the video id for the Forum tab, then get out of the way: the tab
    /// switch + thread push + YouTube refresh all cascade from the router.
    private func showComments() {
        guard let v = player.currentVideo else { return }
        H.tap()
        VideoCommentsRouter.shared.pendingVideoId = v.id
        dismiss()
    }

    private func sync() {
        guard let p = player.player, !scrubbing else { return }
        let c = p.currentTime().seconds
        let d = p.currentItem?.duration.seconds ?? player.currentVideo?.durationSeconds ?? 1
        if c.isFinite { pos = c }
        if d.isFinite, d > 0 { dur = d }
        upNext = PlayQueue.shared.upNextTitle(after: player.currentVideo?.id)
    }
}

// MARK: - Floating mini player

struct MiniPlayerBar: View {
    @EnvironmentObject var player: PlayerManager
    @EnvironmentObject var api: APIClient
    @State private var showPlayer = false

    var body: some View {
        if let v = player.currentVideo {
            Button { showPlayer = true } label: {
                VStack(spacing: 0) {
                    HStack(spacing: 12) {
                        Thumb(url: api.absoluteURL(v.thumbnailUrl),
                              fallback: api.ytThumbnail(v), aspect: 1, radius: 10)
                            .frame(width: 44, height: 44)
                        VStack(alignment: .leading, spacing: 2) {
                            Text(v.title).font(.subheadline).bold()
                                .foregroundStyle(.white).lineLimit(1)
                            Text(v.channelName).font(.caption).foregroundStyle(T.sub).lineLimit(1)
                        }
                        Spacer()
                        Button { player.toggle() } label: {
                            Image(systemName: player.isPlaying ? "pause.fill" : "play.fill")
                                .font(.headline).foregroundStyle(.white)
                                .frame(width: 40, height: 40)
                                .background(T.accent).clipShape(Circle())
                        }
                        .buttonStyle(.plain)
                    }
                    .padding(10)
                    WatchBar(pct: trackPct)
                        .padding(.horizontal, 12).padding(.bottom, 8)
                }
                .background(.ultraThinMaterial)
                .background(T.card.opacity(0.85))
                .clipShape(RoundedRectangle(cornerRadius: 18))
                .shadow(color: .black.opacity(0.4), radius: 12)
            }
            .buttonStyle(.plain)
            .transition(.move(edge: .bottom).combined(with: .opacity))
            // Collapsible player sheet (drag down to mini bar).
            .sheet(isPresented: $showPlayer) {
                PlayerView()
                    .presentationDetents([.medium, .large])
                    .presentationDragIndicator(.visible)
            }
        }
    }

    private var trackPct: Double {
        guard let p = player.player else { return 0 }
        let c = p.currentTime().seconds
        let d = p.currentItem?.duration.seconds ?? 0
        guard c.isFinite, d.isFinite, d > 0 else { return 0 }
        return c / d
    }
}
