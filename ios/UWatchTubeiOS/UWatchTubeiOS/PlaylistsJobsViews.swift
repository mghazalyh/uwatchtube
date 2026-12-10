import SwiftUI

// MARK: - Playlists (mirrors PlaylistsPage)

struct PlaylistsView: View {
    @EnvironmentObject var api: APIClient
    @State private var lists: [PlaylistDto] = []
    @State private var firstLoad = true
    @State private var error: String?
    @State private var showCreate = false
    @State private var newName = ""

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 12) {
                HStack {
                    Text("Playlists")
                        .font(.system(size: 28, weight: .black)).foregroundStyle(.white)
                    Spacer()
                    Button { showCreate = true } label: {
                        Image(systemName: "plus")
                            .font(.headline).foregroundStyle(.white)
                            .frame(width: 44, height: 44)
                            .background(T.accent).clipShape(Circle())
                    }
                    .accessibilityLabel("New playlist")
                }
                .padding(.horizontal, 16).padding(.top, 8)

                if firstLoad {
                    ForEach(0..<4, id: \.self) { _ in
                        RoundedRectangle(cornerRadius: T.cardRadius).fill(T.card)
                            .frame(height: 84).padding(.horizontal, 16)
                    }
                    .redacted(reason: .placeholder)
                } else if let error {
                    VStack(spacing: 10) {
                        Text("Couldn't load playlists.").foregroundStyle(.white).bold()
                        Text(error).font(.caption).foregroundStyle(T.sub)
                        Button("Retry") { Task { await load() } }
                            .font(.subheadline).bold().foregroundStyle(.white)
                            .padding(.horizontal, 20).padding(.vertical, 10)
                            .background(T.accent).clipShape(Capsule())
                    }
                    .frame(maxWidth: .infinity).padding(.top, 60)
                } else if lists.isEmpty {
                    VStack(spacing: 8) {
                        Image(systemName: "music.note.list").font(.largeTitle).foregroundStyle(T.faint)
                        Text("No playlists yet.").foregroundStyle(T.sub)
                    }
                    .frame(maxWidth: .infinity).padding(.top, 60)
                } else {
                    LazyVStack(spacing: 10) {
                        ForEach(lists) { p in
                            NavigationLink(destination: PlaylistDetailView(playlistId: p.id)) {
                                HStack(spacing: 12) {
                                    ZStack {
                                        LinearGradient(colors: [T.accent, T.accent2],
                                                       startPoint: .topLeading, endPoint: .bottomTrailing)
                                        Image(systemName: "music.note.list")
                                            .font(.title2).foregroundStyle(.white)
                                    }
                                    .frame(width: 56, height: 56)
                                    .clipShape(RoundedRectangle(cornerRadius: 12))
                                    VStack(alignment: .leading, spacing: 3) {
                                        Text(p.name).font(.subheadline).bold()
                                            .foregroundStyle(.white).lineLimit(1)
                                        Text("\(p.videoCount) videos · \(formatDuration(p.totalDurationSeconds))")
                                            .font(.caption).foregroundStyle(T.sub)
                                        if p.watchedCount > 0 {
                                            ProgressView(value: Double(p.watchedCount) / Double(max(p.videoCount, 1)))
                                                .frame(height: 3).tint(T.accent)
                                        }
                                    }
                                    Spacer()
                                    Image(systemName: "chevron.right").font(.caption).foregroundStyle(T.faint)
                                }
                                .padding(12)
                                .background(T.card)
                                .clipShape(RoundedRectangle(cornerRadius: T.cardRadius))
                            }
                            .buttonStyle(.plain)
                        }
                    }
                    .padding(.horizontal, 16)
                }
                Color.clear.frame(height: 100)
            }
        }
        .background(T.bg)
        .refreshable { await load() }
        .task { await load() }
        .alert("New playlist", isPresented: $showCreate) {
            TextField("Name", text: $newName)
            Button("Create") { Task { await create() } }
            Button("Cancel", role: .cancel) {}
        }
    }

    private func create() async {
        let name = newName.trimmingCharacters(in: .whitespaces)
        guard !name.isEmpty else { return }
        H.tap()
        do {
            try await api.createPlaylist(name: name)
            await MainActor.run { newName = "" }
            ToastCenter.shared.showOK("Playlist “\(name)” created.")
            await load()
        } catch {
            ToastCenter.shared.showError("Couldn't create — \(error.localizedDescription)")
        }
    }

    private func load() async {
        do {
            let list = try await api.fetchPlaylists()
            await MainActor.run { lists = list; firstLoad = false; error = nil }
        } catch {
            await MainActor.run {
                self.error = error.localizedDescription
                firstLoad = false
            }
        }
    }
}

// MARK: - Playlist detail (mirrors PlaylistDetailPage)

struct PlaylistDetailView: View {
    @EnvironmentObject var api: APIClient
    @EnvironmentObject var player: PlayerManager
    let playlistId: String

    @State private var detail: PlaylistDetailDto?
    @State private var confirmDelete = false
    @State private var showRename = false
    @State private var renameTo = ""
    @State private var error: String?
    @State private var quickPlay: VideoDto?
    @State private var playlistTarget: VideoDto?
    @State private var deleteTarget: VideoDto?

    /// Web VideoCard actions, playlist-flavored (adds remove-from-playlist).
    private var actions: VideoActions {
        VideoActions(
            play: { v in
                H.tap()
                quickPlay = v
            },
            toggleWatched: { v in Task { await flipWatched(v) } },
            download: { v in
                H.tap()
                Task {
                    do {
                        try await api.downloadVideo(id: v.id)
                        ToastCenter.shared.showOK("Download queued.")
                    } catch {
                        ToastCenter.shared.showError("Couldn't queue — \(error.localizedDescription)")
                    }
                }
            },
            saveToPlaylist: { v in playlistTarget = v },
            removeFromPlaylist: { v in
                H.tap()
                Task {
                    if let p = detail?.playlist { await removeVideo(v, from: p) }
                }
            },
            delete: { v in deleteTarget = v }
        )
    }

    var body: some View {
        ScrollView {
            if let d = detail {
                VStack(alignment: .leading, spacing: 12) {
                    VStack(alignment: .leading, spacing: 4) {
                        HStack {
                            Text(d.playlist.name).font(.title2).bold().foregroundStyle(.white)
                            Spacer()
                            Button("Rename") {
                                renameTo = d.playlist.name
                                showRename = true
                            }
                            .font(.caption).bold().foregroundStyle(T.accent)
                        }
                        Text("\(d.playlist.videoCount) videos · \(formatDuration(d.playlist.totalDurationSeconds))")
                            .font(.caption).foregroundStyle(T.sub)
                    }
                    .padding(.horizontal, 16).padding(.top, 8)

                    if !d.items.isEmpty {
                        Button {
                            let first = d.items[0]
                            player.play(first, startAt: first.watchPosition,
                                        queue: d.items, queueOwner: "playlist",
                                        queueLabel: d.playlist.name)
                        } label: {
                            Label("Play all", systemImage: "play.fill")
                                .font(.headline).foregroundStyle(.white)
                                .frame(maxWidth: .infinity).padding(.vertical, 13)
                                .background(
                                    LinearGradient(colors: [T.accent, T.accent2],
                                                   startPoint: .leading, endPoint: .trailing)
                                )
                                .clipShape(RoundedRectangle(cornerRadius: 14))
                        }
                        .padding(.horizontal, 16)
                    }

                    LazyVStack(spacing: 14) {
                        ForEach(d.items) { v in
                            HStack(alignment: .top, spacing: 0) {
                                NavigationLink(destination: VideoDetailView(videoId: v.id)) {
                                    VideoCard(video: v)
                                }
                                .buttonStyle(.plain)
                                // Seed the up-next queue so autoplay flows on.
                                .simultaneousGesture(TapGesture().onEnded {
                                    PlayQueue.shared.set(d.items, startingAt: v.id,
                                                         owner: "playlist", label: d.playlist.name)
                                })
                            }
                            .contextMenu { VideoCardMenu(video: v, actions: actions) }
                            .overlay(alignment: .topTrailing) {
                                Button {
                                    H.tap()
                                    Task { await removeVideo(v, from: d.playlist) }
                                } label: {
                                    Image(systemName: "minus.circle.fill")
                                        .foregroundStyle(.white, T.accent)
                                        .background(Circle().fill(.black.opacity(0.6)))
                                }
                                .padding(12)
                                .accessibilityLabel("Remove \(v.title) from playlist")
                            }
                        }
                    }
                    .padding(.horizontal, 16)

                    Button("Delete playlist", role: .destructive) { confirmDelete = true }
                        .font(.caption).foregroundStyle(T.accent)
                        .frame(maxWidth: .infinity).padding(.top, 8)
                    Color.clear.frame(height: 100)
                }
            } else if let error {
                VStack(spacing: 10) {
                    Text("Couldn't load playlist.").foregroundStyle(.white).bold()
                    Text(error).font(.caption).foregroundStyle(T.sub)
                    Button("Retry") { Task { await load() } }
                        .font(.subheadline).bold().foregroundStyle(.white)
                        .padding(.horizontal, 20).padding(.vertical, 10)
                        .background(T.accent).clipShape(Capsule())
                }
                .frame(maxWidth: .infinity).padding(.top, 80)
            } else {
                ProgressView().padding(.top, 80)
            }
        }
        .background(T.bg)
        .navigationTitle("Playlist")
        .navigationBarTitleDisplayMode(.inline)
        .task { await load() }
        .refreshable { await load() }
        .navigationDestination(for: VideoRef.self) { r in
            VideoDetailView(videoId: r.id)
        }
        .navigationDestination(for: AuthorRef.self) { a in
            AuthorActivityView(author: a.name)
        }
        .navigationDestination(item: $quickPlay) { v in VideoDetailView(videoId: v.id) }
        .sheet(item: $playlistTarget) { v in
            AddToPlaylistSheet(videoId: v.id)
        }
        .confirmationDialog("Delete this video?", isPresented: Binding(
            get: { deleteTarget != nil },
            set: { if !$0 { deleteTarget = nil } }
        ), titleVisibility: .visible) {
            Button("Delete record only", role: .destructive) {
                if let v = deleteTarget { Task { await deleteVideo(v, media: false) } }
            }
            Button("Delete record + files", role: .destructive) {
                if let v = deleteTarget { Task { await deleteVideo(v, media: true) } }
            }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text(deleteTarget.map { "“\($0.title)” will be removed from your library." } ?? "")
        }
        .alert("Rename playlist", isPresented: $showRename) {
            TextField("Name", text: $renameTo)
            Button("Save") {
                Task { await rename() }
            }
            Button("Cancel", role: .cancel) {}
        }
        .confirmationDialog("Delete this playlist?", isPresented: $confirmDelete, titleVisibility: .visible) {
            Button("Delete", role: .destructive) {
                Task {
                    do {
                        try await api.deletePlaylist(id: playlistId)
                        ToastCenter.shared.showOK("Playlist deleted.")
                    } catch {
                        ToastCenter.shared.showError("Couldn't delete — \(error.localizedDescription)")
                    }
                }
            }
        }
    }

    private func rename() async {
        let name = renameTo.trimmingCharacters(in: .whitespaces)
        guard !name.isEmpty else { return }
        H.tap()
        do {
            try await api.renamePlaylist(id: playlistId, name: name)
            ToastCenter.shared.showOK("Playlist renamed.")
            await load()
        } catch {
            ToastCenter.shared.showError("Couldn't rename — \(error.localizedDescription)")
        }
    }

    /// Remove with Undo (item 31).
    private func removeVideo(_ v: VideoDto, from p: PlaylistDto) async {
        await MainActor.run {
            detail?.items.removeAll(where: { $0.id == v.id })
        }
        do {
            try await api.removePlaylistVideo(playlistId: playlistId, videoId: v.id)
            ToastCenter.shared.showOK("Removed from \(p.name).", undo: {
                Task {
                    try? await APIClient.shared.addPlaylistVideo(playlistId: p.id, videoId: v.id)
                }
            })
            await load()
        } catch {
            ToastCenter.shared.showError("Couldn't remove — \(error.localizedDescription)")
            await load()
        }
    }

    private func load() async {
        do {
            let d = try await api.fetchPlaylist(id: playlistId)
            await MainActor.run { detail = d; error = nil }
        } catch {
            await MainActor.run { self.error = error.localizedDescription }
        }
    }

    private func flipWatched(_ v: VideoDto) async {
        H.tap()
        let was = v.isCompleted
        await MainActor.run {
            if let i = detail?.items.firstIndex(where: { $0.id == v.id }) {
                detail?.items[i].isCompleted = !was
            }
        }
        do {
            if was { try await api.markUnwatched(id: v.id) }
            else { try await api.markWatched(id: v.id) }
            NotificationCenter.default.post(
                name: .progressSaved, object: nil,
                userInfo: ["id": v.id, "position": v.watchPosition,
                           "duration": v.durationSeconds ?? 0, "completed": !was])
            ToastCenter.shared.showOK(was ? "Marked unwatched." : "Marked watched.")
        } catch {
            await MainActor.run {
                if let i = detail?.items.firstIndex(where: { $0.id == v.id }) {
                    detail?.items[i].isCompleted = was
                }
            }
            ToastCenter.shared.showError("Couldn't update — \(error.localizedDescription)")
        }
    }

    private func deleteVideo(_ v: VideoDto, media: Bool) async {
        H.tap()
        await MainActor.run { deleteTarget = nil }
        do {
            try await api.deleteVideo(id: v.id, deleteMedia: media)
            ToastCenter.shared.showOK("Video deleted.")
            await load()
        } catch {
            ToastCenter.shared.showError("Couldn't delete — \(error.localizedDescription)")
        }
    }
}

// MARK: - Add to playlist sheet (used from video detail)

struct AddToPlaylistSheet: View {
    @EnvironmentObject var api: APIClient
    let videoId: String
    var onDone: () -> Void = {}

    @State private var lists: [PlaylistDto] = []
    @State private var newName = ""
    @State private var added: String?
    @FocusState private var focused: Bool

    var body: some View {
        NavigationStack {
            List {
                Section {
                    HStack {
                        TextField("New playlist name", text: $newName)
                            .focused($focused)
                            .submitLabel(.done)
                            .onSubmit { Task { await create() } }
                        Button("Create") { Task { await create() } }
                            .disabled(newName.trimmingCharacters(in: .whitespaces).isEmpty)
                    }
                    // Inline Done: guaranteed dismissal path (item 2).
                    if focused {
                        Button("Done") { focused = false }
                            .font(.caption).bold().foregroundStyle(T.accent)
                    }
                }
                Section("Save to…") {
                    ForEach(lists) { p in
                        Button {
                            Task { await save(to: p) }
                        } label: {
                            HStack {
                                Text(p.name)
                                Spacer()
                                if added == p.name {
                                    Image(systemName: "checkmark.circle.fill").foregroundStyle(T.ok)
                                }
                            }
                        }
                    }
                }
            }
            .navigationTitle("Add to playlist")
            .navigationBarTitleDisplayMode(.inline)
            .task { await load() }
            .toolbar {
                ToolbarItemGroup(placement: .keyboard) {
                    Spacer()
                    Button("Done") { focused = false }
                }
                ToolbarItem(placement: .cancellationAction) {
                    Button("Close") { onDone() }
                }
            }
        }
        .preferredColorScheme(.dark)
    }

    private func create() async {
        let name = newName.trimmingCharacters(in: .whitespaces)
        guard !name.isEmpty else { return }
        focused = false
        H.tap()
        do {
            try await api.createPlaylist(name: name)
            await MainActor.run { newName = "" }
            ToastCenter.shared.showOK("Playlist “\(name)” created.")
            await load()
        } catch {
            ToastCenter.shared.showError("Couldn't create — \(error.localizedDescription)")
        }
    }

    private func save(to p: PlaylistDto) async {
        H.tap()
        do {
            try await api.addPlaylistVideo(playlistId: p.id, videoId: videoId)
            await MainActor.run { added = p.name }
            ToastCenter.shared.showOK("Saved to \(p.name).")
            onDone()
        } catch {
            ToastCenter.shared.showError("Couldn't save — \(error.localizedDescription)")
        }
    }

    private func load() async {
        if let list = try? await api.fetchPlaylists() {
            await MainActor.run { lists = list }
        }
    }
}

// MARK: - Jobs (mirrors JobsPage: live refresh + cancel/retry + logs)

struct JobsView: View {
    @EnvironmentObject var api: APIClient
    @State private var jobs: [JobDto] = []
    @State private var total = 0
    @State private var status = "all"
    @State private var firstLoad = true
    @State private var error: String?
    @State private var confirmClear = false
    /// What this tab proves: fresh downloads landing (default), or raw job activity.
    @State private var mode = UserDefaults.standard.string(forKey: "jobsMode") ?? "downloads"
    @State private var downloads: [VideoDto] = []
    @State private var dlPage = 1
    @State private var dlTotal = 0
    @State private var dlLoading = false
    @State private var quickPlay: VideoDto?
    @State private var playlistTarget: VideoDto?
    @State private var deleteTarget: VideoDto?

    let filters = ["all", "Running", "Failed", "Completed"]

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                Text(mode == "downloads" ? "Downloaded" : "Jobs")
                    .font(.system(size: 28, weight: .black)).foregroundStyle(.white)
                Spacer()
                if mode == "jobs" {
                    Button("Clear") { confirmClear = true }
                        .font(.caption).bold().foregroundStyle(T.accent)
                        .accessibilityLabel("Clear finished jobs")
                }
            }
            .padding(.horizontal, 16).padding(.top, 8)
            HStack(spacing: 8) {
                Chip(label: "Downloaded", active: mode == "downloads") { setMode("downloads") }
                Chip(label: "Jobs", active: mode == "jobs") { setMode("jobs") }
            }
            .padding(.horizontal, 16).padding(.vertical, 8)
            if mode == "jobs" {
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 8) {
                        ForEach(filters, id: \.self) { f in
                            Chip(label: f == "all" ? "All" : f, active: status == f) {
                                H.select()
                                status = f
                                Task { await load() }
                            }
                        }
                    }
                    .padding(.horizontal, 16)
                }
            } else if let latest = downloads.first?.downloadedAtUtc, !latest.isEmpty {
                Text("Latest grab \(timeAgo(latest)) — new videos landing")
                    .font(.caption).foregroundStyle(T.ok)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(.horizontal, 16).padding(.bottom, 4)
            }
            List {
            if mode == "jobs" {
                jobsContent
            } else {
                downloadsContent
            }
            Color.clear.frame(height: 120)
                .listRowBackground(Color.clear)
                .listRowSeparator(.hidden)
        }
        .listStyle(.plain)
        .scrollContentBackground(.hidden)
        .background(T.bg)
        .refreshable { await reload() }
        .task { await reload() }
        // Live refresh like the web Jobs page (jobs mode only; downloads
        // refresh on open/pull, never yanking scroll mid-read).
        .onReceive(Timer.publish(every: 5, on: .main, in: .common).autoconnect()) { _ in
            if mode == "jobs" { Task { await load() } }
        }
        .navigationDestination(item: $quickPlay) { v in VideoDetailView(videoId: v.id) }
        .navigationDestination(for: VideoRef.self) { r in VideoDetailView(videoId: r.id) }
        .sheet(item: $playlistTarget) { v in
            AddToPlaylistSheet(videoId: v.id)
        }
        .confirmationDialog("Clear jobs?", isPresented: $confirmClear, titleVisibility: .visible) {
            Button("Clear finished + failed", role: .destructive) {
                Task { await clear(nil) }
            }
            Button("Clear failed only", role: .destructive) {
                Task { await clear("Failed") }
            }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text("Removes job history from the server. Running jobs are kept.")
        }
        .confirmationDialog("Delete this video?", isPresented: Binding(
            get: { deleteTarget != nil },
            set: { if !$0 { deleteTarget = nil } }
        ), titleVisibility: .visible) {
            Button("Delete record only", role: .destructive) {
                if let v = deleteTarget { Task { await removeVideo(v, media: false) } }
            }
            Button("Delete record + files", role: .destructive) {
                if let v = deleteTarget { Task { await removeVideo(v, media: true) } }
            }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text(deleteTarget.map { "“\($0.title)” will be removed from your library." } ?? "")
        }
        } // VStack (pinned header)
    }

    private func setMode(_ m: String) {
        H.select()
        mode = m
        UserDefaults.standard.set(m, forKey: "jobsMode")
        ToastCenter.shared.show(mode == "downloads" ? "Showing downloads." : "Showing jobs.")
        Task { await reload() }
    }

    private func reload() async {
        if mode == "jobs" { await load() } else { await loadDownloads(append: false) }
    }
    // MARK: - Jobs mode rows (raw activity + logs)

    private var jobsContent: some View {
        Group {
            if firstLoad {
                ForEach(0..<5, id: \.self) { _ in
                    RoundedRectangle(cornerRadius: T.cardRadius).fill(T.card)
                        .frame(height: 90)
                        .listRowBackground(Color.clear)
                        .listRowSeparator(.hidden)
                }
                .redacted(reason: .placeholder)
            } else if let error {
                VStack(spacing: 10) {
                    Text("Couldn't load jobs.").foregroundStyle(.white).bold()
                    Text(error).font(.caption).foregroundStyle(T.sub)
                    Button("Retry") { Task { await load() } }
                        .font(.subheadline).bold().foregroundStyle(.white)
                        .padding(.horizontal, 20).padding(.vertical, 10)
                        .background(T.accent).clipShape(Capsule())
                }
                .frame(maxWidth: .infinity).padding(.top, 40)
                .listRowBackground(Color.clear)
                .listRowSeparator(.hidden)
            } else if jobs.isEmpty {
                VStack(spacing: 8) {
                    Image(systemName: "checkmark.seal.fill").font(.largeTitle).foregroundStyle(T.ok)
                    Text("No jobs here.").foregroundStyle(T.sub)
                }
                .frame(maxWidth: .infinity).padding(.top, 60)
                .listRowBackground(Color.clear)
                .listRowSeparator(.hidden)
            } else {
                ForEach(jobs) { j in
                    NavigationLink(destination: JobLogsView(job: j)) {
                        JobCard(job: j, onChanged: { Task { await load() } })
                    }
                    .listRowBackground(Color.clear)
                    .listRowInsets(EdgeInsets(top: 5, leading: 16, bottom: 5, trailing: 16))
                    .listRowSeparator(.hidden)
                    .swipeActions(edge: .trailing, allowsFullSwipe: true) {
                        if j.status.lowercased() == "failed" {
                            Button("Retry") {
                                H.tap()
                                Task {
                                    do {
                                        try await api.retryJob(id: j.id)
                                        ToastCenter.shared.showOK("Job requeued.")
                                        await load()
                                    } catch {
                                        ToastCenter.shared.showError("Couldn't retry — \(error.localizedDescription)")
                                    }
                                }
                            }
                            .tint(T.accent)
                        }
                        if ["running", "queued", "pending"].contains(j.status.lowercased()) {
                            Button("Cancel") {
                                H.tap()
                                Task {
                                    do {
                                        try await api.cancelJob(id: j.id)
                                        ToastCenter.shared.showOK("Cancel requested.")
                                        await load()
                                    } catch {
                                        ToastCenter.shared.showError("Couldn't cancel — \(error.localizedDescription)")
                                    }
                                }
                            }
                            .tint(.orange)
                        }
                    }
                }
            }
        }
    }

    // MARK: - Downloaded mode rows (proof new videos are landing)

    private var downloadsContent: some View {
        Group {
            if firstLoad {
                ForEach(0..<4, id: \.self) { _ in
                    VStack(alignment: .leading, spacing: 8) {
                        RoundedRectangle(cornerRadius: T.cardRadius).fill(T.card)
                            .aspectRatio(16/9, contentMode: .fit)
                        RoundedRectangle(cornerRadius: 6).fill(T.card).frame(height: 16)
                    }
                    .redacted(reason: .placeholder)
                    .listRowBackground(Color.clear)
                    .listRowSeparator(.hidden)
                }
            } else if let error {
                VStack(spacing: 10) {
                    Text("Couldn't load downloads.").foregroundStyle(.white).bold()
                    Text(error).font(.caption).foregroundStyle(T.sub)
                    Button("Retry") { Task { await loadDownloads(append: false) } }
                        .font(.subheadline).bold().foregroundStyle(.white)
                        .padding(.horizontal, 20).padding(.vertical, 10)
                        .background(T.accent).clipShape(Capsule())
                }
                .frame(maxWidth: .infinity).padding(.top, 40)
                .listRowBackground(Color.clear)
                .listRowSeparator(.hidden)
            } else if downloads.isEmpty {
                VStack(spacing: 8) {
                    Image(systemName: "arrow.down.circle").font(.largeTitle).foregroundStyle(T.faint)
                    Text("Nothing downloaded yet.").foregroundStyle(.white).bold()
                    Text("New grabs land here, newest first — check back after a scan.")
                        .font(.caption).foregroundStyle(T.sub)
                }
                .frame(maxWidth: .infinity).padding(.top, 60)
                .listRowBackground(Color.clear)
                .listRowSeparator(.hidden)
            } else {
                ForEach(downloads) { v in
                    VStack(alignment: .leading, spacing: 6) {
                        Button { quickPlay = v } label: {
                            VideoCard(video: v)
                        }
                        .buttonStyle(.plain)
                        .accessibilityLabel("Open \(v.title)")
                        HStack(spacing: 6) {
                            Image(systemName: "arrow.down.circle.fill")
                                .font(.caption2).foregroundStyle(T.ok)
                            Text("Downloaded \(timeAgo(v.downloadedAtUtc))")
                                .font(.caption).bold().foregroundStyle(T.ok)
                            Spacer()
                            if let bytes = v.fileSizeBytes {
                                Text(formatBytes(bytes)).font(.caption2).foregroundStyle(T.faint)
                            }
                        }
                    }
                    .listRowBackground(Color.clear)
                    .listRowInsets(EdgeInsets(top: 9, leading: 16, bottom: 9, trailing: 16))
                    .listRowSeparator(.hidden)
                    .contextMenu { VideoCardMenu(video: v, actions: downloadActions) }
                    .swipeActions(edge: .trailing) {
                        Button(v.isCompleted ? "Unwatch" : "Watched") {
                            Task { await flipWatched(v) }
                        }
                        .tint(v.isCompleted ? .gray : T.ok)
                        Button("Save") { playlistTarget = v }
                            .tint(.blue)
                        Button("Delete", role: .destructive) { deleteTarget = v }
                    }
                    .onAppear {
                        if v.id == downloads.last?.id { loadMoreDownloads() }
                    }
                }
            }
            if dlLoading {
                ProgressView().frame(maxWidth: .infinity)
                    .listRowBackground(Color.clear)
                    .listRowSeparator(.hidden)
            }
        }
    }

    private var downloadActions: VideoActions {
        VideoActions(
            play: { v in
                H.tap()
                quickPlay = v
            },
            toggleWatched: { v in Task { await flipWatched(v) } },
            download: { _ in },
            saveToPlaylist: { v in playlistTarget = v },
            delete: { v in deleteTarget = v }
        )
    }

    private func clear(_ status: String?) async {
        H.tap()
        do {
            try await api.clearJobs(status: status)
            ToastCenter.shared.showOK("Jobs cleared.")
            await load()
        } catch {
            ToastCenter.shared.showError("Couldn't clear — \(error.localizedDescription)")
        }
    }

    private func load() async {
        do {
            let res = try await api.fetchJobs(page: 1, pageSize: 30,
                                              status: status == "all" ? nil : status)
            await MainActor.run {
                jobs = res.items
                total = res.total
                firstLoad = false
                error = nil
            }
        } catch {
            await MainActor.run {
                self.error = error.localizedDescription
                firstLoad = false
            }
        }
    }

    // MARK: - Downloaded mode data (newest grabs first)

    private func loadMoreDownloads() {
        guard !dlLoading, downloads.count < dlTotal else { return }
        dlPage += 1
        Task { await loadDownloads(append: true) }
    }

    private func loadDownloads(append: Bool) async {
        if !append {
            await MainActor.run {
                dlPage = 1
                error = nil
            }
        }
        await MainActor.run { dlLoading = true }
        do {
            let res = try await api.fetchVideos(
                page: dlPage, pageSize: 30, watched: "all",
                sort: "downloadedAt", direction: "desc")
            // Only rows that actually landed on disk (pending/queued have no file yet).
            let landed = res.items.filter { $0.downloadState == "Downloaded" }
            await MainActor.run {
                dlTotal = res.total
                if append { downloads += landed } else { downloads = landed }
                dlLoading = false
                firstLoad = false
                error = nil
            }
        } catch {
            await MainActor.run {
                self.error = error.localizedDescription
                dlLoading = false
                firstLoad = false
            }
        }
    }

    private func flipWatched(_ v: VideoDto) async {
        H.tap()
        let was = v.isCompleted
        await MainActor.run {
            if let i = downloads.firstIndex(where: { $0.id == v.id }) {
                downloads[i].isCompleted = !was
            }
        }
        do {
            if was { try await api.markUnwatched(id: v.id) }
            else { try await api.markWatched(id: v.id) }
            NotificationCenter.default.post(
                name: .progressSaved, object: nil,
                userInfo: ["id": v.id, "position": v.watchPosition,
                           "duration": v.durationSeconds ?? 0, "completed": !was])
            ToastCenter.shared.showOK(was ? "Marked unwatched." : "Marked watched.")
        } catch {
            await MainActor.run {
                if let i = downloads.firstIndex(where: { $0.id == v.id }) {
                    downloads[i].isCompleted = was
                }
            }
            ToastCenter.shared.showError("Couldn't update — \(error.localizedDescription)")
        }
    }

    private func removeVideo(_ v: VideoDto, media: Bool) async {
        H.tap()
        await MainActor.run { deleteTarget = nil }
        do {
            try await api.deleteVideo(id: v.id, deleteMedia: media)
            SessionRestore.shared.clear(videoId: v.id)
            NotificationCenter.default.post(
                name: .videoRemoved, object: nil, userInfo: ["id": v.id])
            await MainActor.run { downloads.removeAll(where: { $0.id == v.id }) }
            ToastCenter.shared.showOK(media ? "Video + files deleted." : "Video deleted.")
        } catch {
            ToastCenter.shared.showError("Couldn't delete — \(error.localizedDescription)")
        }
    }
}

struct JobCard: View {
    @EnvironmentObject var api: APIClient
    let job: JobDto
    var onChanged: () -> Void = {}

    var dot: Color {
        switch job.status.lowercased() {
        case "completed": return T.ok
        case "failed": return T.accent
        case "running": return .orange
        default: return T.sub
        }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 8) {
                Circle().fill(dot).frame(width: 9, height: 9)
                Text(job.title).font(.subheadline).bold()
                    .foregroundStyle(.white).lineLimit(1)
                Spacer()
                Text(job.status).font(.caption2).bold().foregroundStyle(dot)
            }
            Text("\(job.type)\(job.channelName.map { " · \($0)" } ?? "")")
                .font(.caption).foregroundStyle(T.sub).lineLimit(1)
            if job.status.lowercased() == "running" {
                ProgressView(value: job.progressPercent / 100)
                    .tint(.orange)
                if let t = job.progressText {
                    Text(t).font(.caption2).foregroundStyle(T.sub).lineLimit(1)
                }
            }
            if let err = job.lastError, !err.isEmpty {
                Text(err).font(.caption2).foregroundStyle(T.accent).lineLimit(2)
            }
            HStack(spacing: 10) {
                Spacer()
                if job.status.lowercased() == "running" || job.cancellationRequested == false
                    && (job.status.lowercased() == "queued" || job.status.lowercased() == "pending") {
                    Button("Cancel") {
                        H.tap()
                        Task {
                            do {
                                try await api.cancelJob(id: job.id)
                                ToastCenter.shared.showOK("Cancel requested.")
                                onChanged()
                            } catch {
                                ToastCenter.shared.showError("Couldn't cancel — \(error.localizedDescription)")
                            }
                        }
                    }
                    .font(.caption).bold().foregroundStyle(.white)
                    .padding(.horizontal, 14).padding(.vertical, 8)
                    .background(T.card2).clipShape(Capsule())
                    .buttonStyle(.plain)
                }
                if job.status.lowercased() == "failed" {
                    Button("Retry") {
                        H.tap()
                        Task {
                            do {
                                try await api.retryJob(id: job.id)
                                ToastCenter.shared.showOK("Job requeued.")
                                onChanged()
                            } catch {
                                ToastCenter.shared.showError("Couldn't retry — \(error.localizedDescription)")
                            }
                        }
                    }
                    .font(.caption).bold().foregroundStyle(.white)
                    .padding(.horizontal, 14).padding(.vertical, 8)
                    .background(T.accent).clipShape(Capsule())
                    .buttonStyle(.plain)
                }
            }
        }
        .padding(14)
        .background(T.card)
        .clipShape(RoundedRectangle(cornerRadius: T.cardRadius))
    }
}

struct JobLogsView: View {
    @EnvironmentObject var api: APIClient
    let job: JobDto

    @State private var logs: [JobLogDto]?
    @State private var error: String?

    var body: some View {
        ScrollView {
            LazyVStack(alignment: .leading, spacing: 8) {
                VStack(alignment: .leading, spacing: 4) {
                    Text(job.title).font(.headline).foregroundStyle(.white)
                    Text("\(job.type) · \(job.status) · attempt \(job.attemptCount)/\(job.maxAttempts)")
                        .font(.caption).foregroundStyle(T.sub)
                }
                .padding(.horizontal, 16).padding(.top, 8)
                if let logs {
                    ForEach(logs) { l in
                        VStack(alignment: .leading, spacing: 2) {
                            HStack {
                                Text(l.level).font(.caption2).bold()
                                    .foregroundStyle(l.level.lowercased().contains("error") ? T.accent : T.sub)
                                Spacer()
                                Text(timeAgo(l.timestampUtc)).font(.caption2).foregroundStyle(T.faint)
                            }
                            Text(l.message).font(.caption)
                                .foregroundStyle(.white.opacity(0.85))
                                .textSelection(.enabled)
                        }
                        .padding(10)
                        .background(T.card)
                        .clipShape(RoundedRectangle(cornerRadius: 10))
                    }
                } else if let error {
                    VStack(spacing: 10) {
                        Text("Couldn't load logs.").foregroundStyle(.white).bold()
                        Text(error).font(.caption).foregroundStyle(T.sub)
                        Button("Retry") { Task { await load() } }
                            .font(.subheadline).bold().foregroundStyle(.white)
                            .padding(.horizontal, 20).padding(.vertical, 10)
                            .background(T.accent).clipShape(Capsule())
                    }
                    .frame(maxWidth: .infinity).padding(.top, 40)
                } else {
                    ProgressView().frame(maxWidth: .infinity).padding(.top, 40)
                }
                Color.clear.frame(height: 100)
            }
            .padding(.horizontal, 16)
        }
        .background(T.bg)
        .navigationTitle("Job logs")
        .navigationBarTitleDisplayMode(.inline)
        .task { await load() }
        .refreshable { await load() }
    }

    private func load() async {
        do {
            let list = try await api.fetchJobLogs(id: job.id)
            await MainActor.run { logs = list; error = nil }
        } catch {
            await MainActor.run { self.error = error.localizedDescription }
        }
    }
}
