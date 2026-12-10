import SwiftUI

/// Home feed: search + persisted collapsible filters + resume rail + cards.
/// Mirrors web /library (unwatched default, channel/dup/type/CC filters).
/// Every card offers the web VideoCard actions via long-press AND swipe.
struct LibraryView: View {
    @EnvironmentObject var api: APIClient
    @State private var videos: [VideoDto] = []
    @State private var channels: [ChannelDto] = []
    @State private var page = 1
    @State private var total = 0
    @State private var search = ""
    @State private var filter = UserDefaults.standard.string(forKey: "libFilter") ?? "unwatched"
    @State private var selectedChannels: Set<String> =
        Set(UserDefaults.standard.stringArray(forKey: "libChannels") ?? [])
    @State private var sortKey = UserDefaults.standard.string(forKey: "libSort") ?? "newest"
    @State private var lastLoad = Date.distantPast
    @ObservedObject private var queue = PlayQueue.shared
    @State private var dup = UserDefaults.standard.string(forKey: "libDup") ?? ""
    @State private var vtype = UserDefaults.standard.string(forKey: "libType") ?? ""
    @State private var cc = UserDefaults.standard.string(forKey: "libCC") ?? ""
    /// Progress tri-state: "" all, "unstarted" never played, "partial" started
    /// but unfinished. Composes with sort + channels for backlog clearing.
    @State private var progress = UserDefaults.standard.string(forKey: "libProgress") ?? ""
    @State private var filtersOpen = !UserDefaults.standard.bool(forKey: "libFiltersSeen")
    @State private var loading = false
    @State private var firstLoad = true
    @State private var error: String?
    @State private var quickPlay: VideoDto?
    @State private var playlistTarget: VideoDto?
    @State private var deleteTarget: VideoDto?
    @State private var session: SessionSnapshot?
    @State private var crashedLastTime = false
    @State private var sessionDismissed = false
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.scenePhase) private var scenePhase

    let filters = [("unwatched", "Fresh"), ("resume", "Resume"), ("watched", "History"), ("all", "Everything")]
    /// Backlog orderings (persisted). Newest = web default.
    let sorts = [("newest", "Newest"), ("oldest", "Oldest"), ("shortest", "Shortest"), ("longest", "Longest")]

    private var sortParams: (String, String) {
        switch sortKey {
        case "oldest": return ("publishedAt", "asc")
        case "shortest": return ("duration", "asc")
        case "longest": return ("duration", "desc")
        default: return ("publishedAt", "desc")
        }
    }

    /// Half-watched: server last-played first, then on-device recency, then feed order.
    var resumeItems: [VideoDto] {
        videos
            .filter { !$0.isCompleted && $0.watchPosition > 10 }
            .enumerated()
            .sorted {
                let (sa, sb) = (playedStamp($0.element), playedStamp($1.element))
                if sa != sb { return sa > sb }
                return $0.offset < $1.offset
            }
            .map(\.element)
    }

    private func playedStamp(_ v: VideoDto) -> Double {
        if let iso = v.lastPlayedAtUtc, let d = Self.date(iso) {
            return d.timeIntervalSince1970
        }
        return RecentsStore.shared.stamp(v.id)
    }

    private static func date(_ iso: String) -> Date? {
        ISO8601DateFormatter().date(from: iso)
    }

    /// Seed the up-next queue, confined to the selected channels when any
    /// are picked (falls back to just this video, after which the filtered
    /// server discover takes over — never out-of-filter autoplay).
    private func seedQueue(_ items: [VideoDto], startingAt id: String) {
        var seed = selectedChannels.isEmpty
            ? items
            : items.filter { selectedChannels.contains($0.channelId ?? "") }
        if !seed.contains(where: { $0.id == id }) {
            seed = items.filter { $0.id == id }
        }
        PlayQueue.shared.set(seed, startingAt: id, owner: "library", label: appliedSummary)
    }

    /// Shared per-video actions (web VideoCard parity).
    /// Playing seeds the up-next queue so backlog autoplay flows video after video.
    private var actions: VideoActions {
        VideoActions(
            play: { v in
                H.tap()
                seedQueue(filter == "resume" ? resumeItems : videos, startingAt: v.id)
                quickPlay = v
            },
            toggleWatched: { v in Task { await flipWatched(v) } },
            download: { v in Task { await download(v) } },
            saveToPlaylist: { v in playlistTarget = v },
            delete: { v in deleteTarget = v }
        )
    }

    var body: some View {
        GeometryReader { geo in
            ScrollViewReader { proxy in
                // Header (title, pills, filters) is PINNED above the list: tapping
                // a chip reloads the feed, which must never move the filters.
                // The expanded options scroll inside a capped area so Reset/Apply
                // can never slide under the tab bar, on any screen size.
                VStack(spacing: 0) {
                    header
                    chips
                    filterBar(panelMax: max(300, geo.size.height * 0.52))
                List {
                    // Scroll anchor for back-to-top (lives inside the List).
                    Color.clear
                        .frame(height: 1)
                        .id("top")
                        .listRowBackground(Color.clear)
                        .listRowInsets(EdgeInsets())
                        .listRowSeparator(.hidden)
                    // Crash/kill-proof resume: exact spot, one tap, no refetch wait.
                    if let s = session, !sessionDismissed {
                        Button { resumeSession(s) } label: {
                            HStack(spacing: 12) {
                                Thumb(url: api.absoluteURL(s.video.thumbnailUrl),
                                      fallback: api.ytThumbnail(s.video), radius: 10)
                                    .frame(width: 112, height: 63)
                                VStack(alignment: .leading, spacing: 3) {
                                    Text(crashedLastTime ? "Recovered session" : "Continue where you left off")
                                        .font(.caption2).bold().foregroundStyle(T.accent)
                                    Text(s.video.title).font(.subheadline).bold()
                                        .foregroundStyle(.white).lineLimit(2)
                                    Text("\(s.video.channelName)\(s.remaining > 0 ? " · \(formatDuration(s.remaining)) left" : "")")
                                        .font(.caption).foregroundStyle(T.sub).lineLimit(1)
                                }
                                Spacer()
                                Label("Resume", systemImage: "play.fill")
                                    .font(.caption).bold().foregroundStyle(.white)
                                    .padding(.horizontal, 14).padding(.vertical, 9)
                                    .background(
                                        LinearGradient(colors: [T.accent, T.accent2],
                                                       startPoint: .leading, endPoint: .trailing)
                                    )
                                    .clipShape(Capsule())
                            }
                            .padding(10)
                            .background(T.card)
                            .overlay(RoundedRectangle(cornerRadius: T.cardRadius).stroke(T.accent.opacity(0.7), lineWidth: 1))
                            .clipShape(RoundedRectangle(cornerRadius: T.cardRadius))
                        }
                        .buttonStyle(.plain)
                        .accessibilityLabel("Resume \(s.video.title)")
                        .listRowBackground(Color.clear)
                        .listRowInsets(EdgeInsets(top: 4, leading: 16, bottom: 4, trailing: 16))
                        .listRowSeparator(.hidden)
                    }
                    if firstLoad {
                    ForEach(0..<4, id: \.self) { _ in
                        VStack(alignment: .leading, spacing: 8) {
                            RoundedRectangle(cornerRadius: T.cardRadius).fill(T.card)
                                .aspectRatio(16/9, contentMode: .fit)
                            RoundedRectangle(cornerRadius: 6).fill(T.card).frame(height: 16)
                            RoundedRectangle(cornerRadius: 6).fill(T.card).frame(width: 140, height: 12)
                        }
                        .redacted(reason: .placeholder)
                        .listRowBackground(Color.clear)
                        .listRowSeparator(.hidden)
                    }
                } else if let error {
                    VStack(spacing: 10) {
                        Image(systemName: "wifi.exclamationmark").font(.largeTitle).foregroundStyle(T.accent)
                        Text("Couldn't reach your server").font(.headline).foregroundStyle(.white)
                        Text(error).font(.caption).foregroundStyle(T.sub).lineLimit(2)
                        Button("Try again") {
                            H.tap()
                            reload()
                        }
                        .font(.subheadline).bold().foregroundStyle(.white)
                        .padding(.horizontal, 20).padding(.vertical, 10)
                        .background(T.accent).clipShape(Capsule())
                    }
                    .frame(maxWidth: .infinity).padding(.top, 60)
                    .listRowBackground(Color.clear)
                    .listRowSeparator(.hidden)
                } else if filter != "resume" && videos.isEmpty {
                    VStack(spacing: 8) {
                        Image(systemName: "play.rectangle").font(.largeTitle).foregroundStyle(T.faint)
                        Text("Nothing here.").foregroundStyle(.white).bold()
                        Text("Try different filters or search.").font(.caption).foregroundStyle(T.sub)
                        Button("Reset filters") { resetFilters() }
                            .font(.subheadline).bold().foregroundStyle(T.accent)
                    }
                    .frame(maxWidth: .infinity).padding(.top, 60)
                    .listRowBackground(Color.clear)
                    .listRowSeparator(.hidden)
                } else {
                    if search.isEmpty && filter != "resume" && !resumeItems.isEmpty {
                        rail(title: "Pick up where you left off", items: resumeItems)
                            .listRowBackground(Color.clear)
                            .listRowInsets(EdgeInsets())
                            .listRowSeparator(.hidden)
                    }
                    feedRows
                }
                if loading && !firstLoad {
                    ProgressView().frame(maxWidth: .infinity)
                        .listRowBackground(Color.clear)
                        .listRowSeparator(.hidden)
                }
                Color.clear.frame(height: 120)
                    .listRowBackground(Color.clear)
                    .listRowSeparator(.hidden)
            }
            .listStyle(.plain)
            .scrollContentBackground(.hidden)
            .background(T.bg)
            .refreshable { reload() }
            .task { if videos.isEmpty { reload() } }
            .onAppear { Task { await loadChannels() } }
            } // VStack (pinned header)
            .background(T.bg)
            .searchable(text: $search, prompt: "Search library")
            .onSubmit(of: .search) { reload() }
            .navigationDestination(item: $quickPlay) { v in VideoDetailView(videoId: v.id) }
            .navigationDestination(for: VideoRef.self) { r in VideoDetailView(videoId: r.id) }
            .navigationDestination(for: AuthorRef.self) { a in
                AuthorActivityView(author: a.name)
            }
            // Live progress merge: pause/finish/detail edits update rows in
            // place (no refetch, no scroll jump) — the rail is never stale.
            .onReceive(NotificationCenter.default.publisher(for: .progressSaved)) { n in
                guard let id = n.userInfo?["id"] as? String,
                      let pos = n.userInfo?["position"] as? Double,
                      let dur = n.userInfo?["duration"] as? Double,
                      let done = n.userInfo?["completed"] as? Bool,
                      let i = videos.firstIndex(where: { $0.id == id }) else { return }
                videos[i].watchPosition = pos
                videos[i].watchPercentage = dur > 0 ? min(max(pos / dur, 0), 1) : 0
                videos[i].isCompleted = done
                videos[i].lastPlayedAtUtc = ISO8601DateFormatter().string(from: Date())
                RecentsStore.shared.touch(id)
            }
            .onReceive(NotificationCenter.default.publisher(for: .videoRemoved)) { n in
                guard let id = n.userInfo?["id"] as? String else { return }
                videos.removeAll(where: { $0.id == id })
                SessionRestore.shared.clear(videoId: id)
            }
            .onAppear {
                // Snapshot restore setup (once): skip when already playing it.
                if session == nil {
                    let s = SessionRestore.shared.load()
                    crashedLastTime = SessionRestore.shared.crashedLastTime
                    if let s, PlayerManager.shared.currentVideo?.id != s.video.id {
                        session = s
                    }
                }
            }
            .onAppear {
                // Fresh arrivals (new downloads) appear without manual refresh,
                // but never yank the scroll mid-session.
                if !videos.isEmpty, Date().timeIntervalSince(lastLoad) > 300 {
                    reload()
                }
            }
            .onChange(of: scenePhase) { _, phase in
                // Returning to the app after a NAS outage must refresh
                // availability (503 -> available) without a manual pull.
                if phase == .active, Date().timeIntervalSince(lastLoad) > 20 {
                    reload()
                }
            }
            .sheet(item: $playlistTarget) { v in
                AddToPlaylistSheet(videoId: v.id)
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
            .overlay(alignment: .bottomTrailing) {
                if videos.count > 20 {
                    Button {
                        H.select()
                        smartAnimate(reduceMotion) { proxy.scrollTo("top", anchor: .top) }
                    } label: {
                        Image(systemName: "arrow.up")
                            .font(.headline).foregroundStyle(.white)
                            .frame(width: 44, height: 44)
                            .background(T.card2).clipShape(Circle())
                            .shadow(radius: 6)
                    }
                    .accessibilityLabel("Back to top")
                    .padding(.trailing, 16).padding(.bottom, 100)
                }
            }
            } // GeometryReader
        }
    }

    // MARK: - Feed rows (tap opens, swipe + long-press act)

    private var feedRows: some View {
        let items = (filter == "resume") ? resumeItems : videos
        return Group {
            if filter == "resume" && items.isEmpty {
                VStack(spacing: 8) {
                    Image(systemName: "play.circle.fill").font(.largeTitle).foregroundStyle(T.faint)
                    Text("Nothing half-watched.").foregroundStyle(.white).bold()
                    Text("Start any video — it will wait for you here, most recent first.")
                        .font(.caption).foregroundStyle(T.sub)
                }
                .frame(maxWidth: .infinity).padding(.top, 60)
                .listRowBackground(Color.clear)
                .listRowSeparator(.hidden)
            } else {
                ForEach(items) { v in
                    Button { quickPlay = v } label: {
                        VideoCard(video: v)
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel("Open \(v.title)")
                    .listRowBackground(Color.clear)
                    .listRowInsets(EdgeInsets(top: 9, leading: 16, bottom: 9, trailing: 16))
                    .listRowSeparator(.hidden)
                    .contextMenu { VideoCardMenu(video: v, actions: actions) }
                    .swipeActions(edge: .leading, allowsFullSwipe: true) {
                        Button("Play") {
                            H.tap()
                            quickPlay = v
                        }
                        .tint(T.accent)
                    }
                    .swipeActions(edge: .trailing) {
                        Button(v.isCompleted ? "Unwatch" : "Watched") {
                            Task { await flipWatched(v) }
                        }
                        .tint(v.isCompleted ? .gray : T.ok)
                        Button("Save") {
                            playlistTarget = v
                        }
                        .tint(.blue)
                        Button("Delete", role: .destructive) {
                            deleteTarget = v
                        }
                    }
                    .onAppear {
                        if filter != "resume", v.id == videos.last?.id { loadMore() }
                    }
                }
            }
        }
    }

    // MARK: - Header / chips / filters (unchanged behavior)

    private var header: some View {
        HStack {
            VStack(alignment: .leading, spacing: 2) {
                Text("uWatchTube")
                    .font(.system(size: 28, weight: .black))
                    .foregroundStyle(
                        LinearGradient(colors: [.white, T.accent], startPoint: .leading, endPoint: .trailing)
                    )
                Text("Your personal YouTube")
                    .font(.caption).foregroundStyle(T.sub)
            }
            Spacer()
            Button {
                H.tap()
                reload()
            } label: {
                Image(systemName: "arrow.clockwise")
                    .font(.headline).foregroundStyle(.white)
                    .frame(width: 44, height: 44)
                    .background(T.card).clipShape(Circle())
            }
            .accessibilityLabel("Reload library")
        }
        .padding(.horizontal, 16).padding(.top, 8)
    }

    private var chips: some View {
        ScrollView(.horizontal, showsIndicators: false) {
            HStack(spacing: 8) {
                ForEach(filters, id: \.0) { key, label in
                    Chip(label: label, active: filter == key) {
                        H.select()
                        filter = key
                        UserDefaults.standard.set(key, forKey: "libFilter")
                        reload()
                    }
                }
                // The temp playlist, made tangible: plays the Apply list top to bottom.
                if filter != "resume" ? !videos.isEmpty : !resumeItems.isEmpty {
                    Button { playAll() } label: {
                        Label("Play all", systemImage: "play.fill")
                            .font(.subheadline).bold().foregroundStyle(.white)
                            .padding(.horizontal, 14).padding(.vertical, 8)
                            .background(
                                LinearGradient(colors: [T.accent, T.accent2],
                                               startPoint: .leading, endPoint: .trailing)
                            )
                            .clipShape(Capsule())
                    }
                    .accessibilityLabel("Play all videos in this list")
                }
            }
            .padding(.horizontal, 16).padding(.vertical, 8)
        }
    }

    /// Start the temp playlist from the top: freezes the current Apply list
    /// as the queue and starts playback immediately.
    private func playAll() {
        let feed = filter == "resume" ? resumeItems : videos
        guard let first = feed.first(where: isPlayableVideo) ?? feed.first else { return }
        H.tap()
        seedQueue(feed, startingAt: first.id)
        PlayerManager.shared.play(first, startAt: first.watchPosition)
        quickPlay = first
    }

    /// Number of non-default filters (badge on the Filters button).
    private var activeFilterCount: Int {
        var n = 0
        if sortKey != "newest" { n += 1 }
        n += selectedChannels.count
        if !dup.isEmpty { n += 1 }
        if !vtype.isEmpty { n += 1 }
        if !cc.isEmpty { n += 1 }
        if !progress.isEmpty { n += 1 }
        return n
    }

    /// - parameter panelMax: max height of the scrolling options area.
    ///   Reset/Apply stay pinned beneath it, always reachable.
    private func filterBar(panelMax: CGFloat) -> some View {
        DisclosureGroup(isExpanded: $filtersOpen) {
            VStack(alignment: .leading, spacing: 10) {
                ScrollView {
                    VStack(alignment: .leading, spacing: 10) {
                        Text("Progress").font(.caption2).bold().foregroundStyle(T.faint)
                        HStack(spacing: 8) {
                            Chip(label: "All", active: progress.isEmpty) { setProgress("") }
                            Chip(label: "Unstarted", active: progress == "unstarted") { setProgress("unstarted") }
                            Chip(label: "Partially played", active: progress == "partial") { setProgress("partial") }
                        }
                        Text("Order").font(.caption2).bold().foregroundStyle(T.faint)
                        ScrollView(.horizontal, showsIndicators: false) {
                            HStack(spacing: 8) {
                                ForEach(sorts, id: \.0) { key, label in
                                    Chip(label: label, active: sortKey == key) {
                                        H.select()
                                        sortKey = key
                                        UserDefaults.standard.set(key, forKey: "libSort")
                                        reload()
                                    }
                                }
                            }
                        }
                        Text("Channels (top channels first)").font(.caption2).bold().foregroundStyle(T.faint)
                        ScrollView(.horizontal, showsIndicators: false) {
                            HStack(spacing: 8) {
                                Chip(label: selectedChannels.isEmpty ? "All ✓" : "All",
                                     active: selectedChannels.isEmpty) {
                                    H.select()
                                    selectedChannels = []
                                    saveFilters()
                                    reload()
                                }
                                ForEach(channels.sorted(by: { $0.unwatchedCount > $1.unwatchedCount })) { c in
                                    let on = selectedChannels.contains(c.id)
                                    Chip(label: on ? "\(c.name) ✓" : "\(c.name) · \(c.unwatchedCount)",
                                         active: on) {
                                        H.select()
                                        if on { selectedChannels.remove(c.id) }
                                        else { selectedChannels.insert(c.id) }
                                        saveFilters()
                                        reload()
                                    }
                                }
                            }
                        }
                        Text("Duplicates").font(.caption2).bold().foregroundStyle(T.faint)
                        HStack(spacing: 8) {
                            Chip(label: "All", active: dup.isEmpty) { setDup("") }
                            Chip(label: "Unique", active: dup == "Unique") { setDup("Unique") }
                            Chip(label: "Possible", active: dup == "PossibleDuplicate") { setDup("PossibleDuplicate") }
                            Chip(label: "Dupes", active: dup == "Duplicate") { setDup("Duplicate") }
                        }
                        Text("Type").font(.caption2).bold().foregroundStyle(T.faint)
                        HStack(spacing: 8) {
                            Chip(label: "All", active: vtype.isEmpty) { setType("") }
                            Chip(label: "Regular", active: vtype == "Normal") { setType("Normal") }
                            Chip(label: "Live", active: vtype == "Live") { setType("Live") }
                            Chip(label: "Premiere", active: vtype == "Premiere") { setType("Premiere") }
                        }
                        Text("Captions").font(.caption2).bold().foregroundStyle(T.faint)
                        HStack(spacing: 8) {
                            Chip(label: "Any", active: cc.isEmpty) { setCC("") }
                            Chip(label: "With CC", active: cc == "yes") { setCC("yes") }
                            Chip(label: "No CC", active: cc == "no") { setCC("no") }
                        }
                        Toggle(isOn: $queue.autoplay) {
                            HStack(spacing: 6) {
                                Image(systemName: "play.fill").font(.caption2).foregroundStyle(T.accent)
                                Text("Autoplay next video").font(.subheadline).foregroundStyle(.white)
                            }
                        }
                        .tint(T.accent)
                        .accessibilityLabel("Autoplay next video")
                    }
                }
                .frame(maxHeight: panelMax)
                HStack {
                    Button("Reset") { resetFilters() }
                        .font(.subheadline).bold().foregroundStyle(.white)
                        .padding(.horizontal, 18).padding(.vertical, 10)
                        .background(T.card2).clipShape(Capsule())
                        .accessibilityLabel("Reset all filters")
                    Spacer()
                    Button("Apply") {
                        H.tap()
                        saveFilters()
                        UserDefaults.standard.set(true, forKey: "libFiltersSeen")
                        smartAnimate(reduceMotion) { filtersOpen = false }
                        reload()
                    }
                    .font(.subheadline).bold().foregroundStyle(.white)
                    .padding(.horizontal, 22).padding(.vertical, 10)
                    .background(T.accent).clipShape(Capsule())
                    .accessibilityLabel("Apply library filters")
                }
            }
            .padding(12)
            .background(T.card).clipShape(RoundedRectangle(cornerRadius: 12))
        } label: {
            HStack(spacing: 8) {
                Image(systemName: "line.3.horizontal.decrease.circle.fill")
                    .font(.headline)
                    .foregroundStyle(T.accent)
                Text("Filters").font(.subheadline).bold().foregroundStyle(.white)
                if activeFilterCount > 0 {
                    Text("\(activeFilterCount)")
                        .font(.caption2).bold().foregroundStyle(.white)
                        .frame(minWidth: 20, minHeight: 20)
                        .background(T.accent).clipShape(Capsule())
                }
                Text(appliedSummary).font(.caption).foregroundStyle(T.sub).lineLimit(1)
                Spacer()
                Image(systemName: filtersOpen ? "chevron.up" : "chevron.down")
                    .font(.caption).foregroundStyle(T.sub)
            }
            .padding(.horizontal, 14).padding(.vertical, 12)
            .background(T.card)
            .overlay(RoundedRectangle(cornerRadius: 12).stroke(T.accent.opacity(0.6), lineWidth: 1))
            .clipShape(RoundedRectangle(cornerRadius: 12))
            .accessibilityLabel("Library filters, \(appliedSummary)")
        }
        .disclosureGroupStyle(FilterDisclosureStyle())
        .padding(.horizontal, 16).padding(.bottom, 4)
        .onChange(of: filtersOpen) { _, open in
            if open { UserDefaults.standard.set(true, forKey: "libFiltersSeen") }
        }
    }

    // Every chip applies instantly (tap → filter now), so there is no
    // staged-vs-instant inconsistency and no reason to ever collapse mid-pick.
    private func setProgress(_ v: String) {
        H.select()
        progress = v
        saveFilters()
        reload()
    }

    private func setDup(_ v: String) {
        H.select()
        dup = v
        saveFilters()
        reload()
    }

    private func setType(_ v: String) {
        H.select()
        vtype = v
        saveFilters()
        reload()
    }

    private func setCC(_ v: String) {
        H.select()
        cc = v
        saveFilters()
        reload()
    }

    private var appliedSummary: String {
        var parts: [String] = []
        if progress == "partial" { parts.append("Partially played") }
        else if progress == "unstarted" { parts.append("Unstarted") }
        if sortKey != "newest",
           let s = sorts.first(where: { $0.0 == sortKey }) {
            parts.append(s.1 + " first")
        }
        switch selectedChannels.count {
        case 0:
            break
        case 1:
            if let c = channels.first(where: { selectedChannels.contains($0.id) }) {
                parts.append(c.name)
            }
        default:
            parts.append("\(selectedChannels.count) channels")
        }
        if !dup.isEmpty {
            parts.append(dup == "Unique" ? "Unique" : dup == "PossibleDuplicate" ? "Possible dupes" : "Dupes")
        }
        if !vtype.isEmpty { parts.append(vtype) }
        if cc == "yes" { parts.append("With CC") } else if cc == "no" { parts.append("No CC") }
        if !search.isEmpty { parts.append("“\(search)”") }
        return parts.isEmpty ? "All channels · all videos" : parts.joined(separator: " · ")
    }

    private func saveFilters() {
        UserDefaults.standard.set(Array(selectedChannels), forKey: "libChannels")
        UserDefaults.standard.set(dup, forKey: "libDup")
        UserDefaults.standard.set(vtype, forKey: "libType")
        UserDefaults.standard.set(cc, forKey: "libCC")
        UserDefaults.standard.set(progress, forKey: "libProgress")
    }

    private func resetFilters() {
        H.tap()
        selectedChannels = []
        sortKey = "newest"
        UserDefaults.standard.set("newest", forKey: "libSort")
        dup = ""; vtype = ""; cc = ""; search = ""; progress = ""
        saveFilters()
        ToastCenter.shared.show("Filters reset to defaults.")
        reload()
    }

    // MARK: - Continue watching rail (long-press actions; no swipe in a rail)

    private func rail(title: String, items: [VideoDto]) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            Text(title).font(.headline).bold().foregroundStyle(.white)
                .padding(.horizontal, 16)
            ScrollView(.horizontal, showsIndicators: false) {
                HStack(spacing: 12) {
                    ForEach(items) { v in
                        Button {
                            H.tap()
                            seedQueue(items, startingAt: v.id)
                            quickPlay = v
                        } label: {
                            VStack(alignment: .leading, spacing: 6) {
                                ZStack(alignment: .bottomTrailing) {
                                    Thumb(url: api.absoluteURL(v.thumbnailUrl),
                                          fallback: api.ytThumbnail(v), radius: 12)
                                        .frame(width: 220)
                                    DurationBadge(seconds: v.durationSeconds)
                                        .padding(6)
                                }
                                .overlay(alignment: .bottomLeading) {
                                    WatchBar(pct: v.watchPercentage)
                                        .padding(.horizontal, 8).padding(.bottom, 6)
                                }
                                Text(v.title).font(.subheadline).bold()
                                    .foregroundStyle(.white).lineLimit(2)
                                    .frame(width: 220, alignment: .leading)
                                HStack(spacing: 4) {
                                    Text(v.channelName).font(.caption).foregroundStyle(T.sub).lineLimit(1)
                                    if let dur = v.durationSeconds, dur > v.watchPosition {
                                        Text("· \(formatDuration(dur - v.watchPosition)) left")
                                            .font(.caption).bold().foregroundStyle(T.accent)
                                    }
                                }
                                .frame(width: 220, alignment: .leading)
                            }
                        }
                        .buttonStyle(.plain)
                        .accessibilityLabel("Open \(v.title)")
                        .contextMenu { VideoCardMenu(video: v, actions: actions) }
                    }
                }
                .padding(.horizontal, 16)
            }
        }
        .padding(.bottom, 8)
    }

    // MARK: - Mutations (optimistic + toast, item 12/14/15)

    private func flipWatched(_ v: VideoDto) async {
        H.tap()
        let was = v.isCompleted
        await MainActor.run {
            if let i = videos.firstIndex(where: { $0.id == v.id }) {
                videos[i].isCompleted = !was
            }
        }
        do {
            if was { try await api.markUnwatched(id: v.id) }
            else { try await api.markWatched(id: v.id) }
            // Queue + rail learn too (their copies would otherwise go stale).
            NotificationCenter.default.post(
                name: .progressSaved, object: nil,
                userInfo: ["id": v.id, "position": v.watchPosition,
                           "duration": v.durationSeconds ?? 0, "completed": !was])
            ToastCenter.shared.showOK(was ? "Marked unwatched." : "Marked watched.")
        } catch {
            await MainActor.run {
                if let i = videos.firstIndex(where: { $0.id == v.id }) {
                    videos[i].isCompleted = was
                }
            }
            ToastCenter.shared.showError("Couldn't update — \(error.localizedDescription)")
        }
    }

    private func download(_ v: VideoDto) async {
        H.tap()
        do {
            try await api.downloadVideo(id: v.id)
            ToastCenter.shared.showOK("Download queued.")
        } catch {
            ToastCenter.shared.showError("Couldn't queue — \(error.localizedDescription)")
        }
    }

    private func removeVideo(_ v: VideoDto, media: Bool) async {
        H.tap()
        await MainActor.run { deleteTarget = nil }
        do {
            try await api.deleteVideo(id: v.id, deleteMedia: media)
            SessionRestore.shared.clear(videoId: v.id)
            ToastCenter.shared.showOK("Video deleted.")
            await load(append: false)
        } catch {
            ToastCenter.shared.showError("Couldn't delete — \(error.localizedDescription)")
        }
    }

    /// One-tap session restore: plays instantly at the snapshotted spot
    /// (no fetch wait), opens the detail, and lets the live detail refresh
    /// converge afterwards. This is the no-hiccups path after a crash/kill.
    private func resumeSession(_ s: SessionSnapshot) {
        H.tap()
        sessionDismissed = true
        PlayQueue.shared.set([s.video], startingAt: s.video.id)
        PlayerManager.shared.play(s.video, startAt: s.position)
        quickPlay = s.video
    }

    // MARK: - Data

    private func reload() {
        page = 1
        Task { await load(append: false) }
    }

    private func loadMore() {
        guard !loading, filter != "resume", videos.count < total else { return }
        // Client-side modes filter from big pages (no paging).
        guard selectedChannels.count <= 1, progress.isEmpty else { return }
        page += 1
        Task { await load(append: true) }
    }

    private func load(append: Bool) async {
        await MainActor.run {
            loading = true
            if !append { error = nil }
        }
        do {
            let watched = (filter == "resume") ? "all" : filter
            // Multi-channel and progress modes filter client-side from big
            // pages (the backend only takes one channel and no progress flag).
            let multi = selectedChannels.count > 1
            let prog = !progress.isEmpty && (filter == "unwatched" || filter == "all")
            let size = (filter == "resume") ? 100 : ((multi || prog) ? 100 : 30)
            let (sort, direction) = sortParams
            let res = try await api.fetchVideos(
                page: page, pageSize: size, search: search, watched: watched,
                channelId: selectedChannels.count == 1 ? selectedChannels.first : nil,
                duplicateState: dup.isEmpty ? nil : dup,
                videoType: vtype.isEmpty ? nil : vtype,
                hasCaptions: cc.isEmpty ? nil : (cc == "yes"),
                sort: sort, direction: direction)
            await MainActor.run {
                var items = res.items
                if multi {
                    items = items.filter { selectedChannels.contains($0.channelId ?? "") }
                }
                if prog {
                    if progress == "partial" {
                        items = items.filter { !$0.isCompleted && $0.watchPosition > 0 }
                    } else if progress == "unstarted" {
                        items = items.filter { !$0.isCompleted && $0.watchPosition <= 0 }
                    }
                }
                total = (multi || prog) ? items.count : Int(res.total)
                if append { videos += items } else { videos = items }
                loading = false
                firstLoad = false
                lastLoad = Date()
                // The user's model: Apply/load freezes this list as the temp
                // playlist autoplay walks (replaced on every Apply/load).
                PlayQueue.shared.snapshotLibrary(videos, label: appliedSummary)
            }
        } catch {
            await MainActor.run {
                self.error = error.localizedDescription
                loading = false
                firstLoad = false
            }
        }
    }

    private func loadChannels() async {
        if let list = try? await api.fetchChannels() {
            await MainActor.run { channels = list }
        }
    }
}

/// Big YouTube-style card: thumbnail w/ badges + progress, avatar + meta.
struct VideoCard: View {
    @EnvironmentObject var api: APIClient
    let video: VideoDto

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            ZStack(alignment: .topLeading) {
                Thumb(url: api.absoluteURL(video.thumbnailUrl),
                      fallback: api.ytThumbnail(video))
                HStack {
                    if video.isCurrentlyLive { LiveBadge() }
                    Spacer()
                    DurationBadge(seconds: video.durationSeconds)
                }
                .padding(8)
            }
            .overlay(alignment: .bottomLeading) {
                WatchBar(pct: video.watchPercentage)
                    .padding(.horizontal, 10).padding(.bottom, 8)
            }
            HStack(alignment: .top, spacing: 10) {
                Avatar(url: api.absoluteURL(video.channelThumbnailUrl), name: video.channelName, size: 38)
                VStack(alignment: .leading, spacing: 3) {
                    Text(video.title).font(.subheadline).bold()
                        .foregroundStyle(.white).lineLimit(2)
                    Text("\(video.channelName) · \(formatViews(video.viewCount)) · \(timeAgo(video.publishedAtUtc))")
                        .font(.caption).foregroundStyle(T.sub).lineLimit(1)
                    if video.isCompleted {
                        Label("Watched", systemImage: "checkmark.circle.fill")
                            .font(.caption2).foregroundStyle(T.ok)
                    }
                }
                Spacer()
            }
        }
    }
}
