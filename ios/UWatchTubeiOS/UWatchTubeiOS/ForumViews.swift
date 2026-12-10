import SwiftUI

// MARK: - Forum (threads feed + videos index, mirrors web ForumPage)

/// Value-link to a video (avoids nested NavigationLinks inside cards).
struct VideoRef: Hashable {
    let id: String
}

/// Value-link to an author (same nesting-safe pattern for author rows).
struct AuthorRef: Hashable {
    let name: String
}

/// Programmatic push to one video's thread page (player deep-link).
struct VideoPush: Identifiable, Hashable {
    let id = UUID()
    let videoId: String
}

/// One author row everywhere: name (→ activity) + FRIEND badge + Follow +
/// Block. Single layout/behavior for every comment and every reply.
/// Pass onBlockRequest for confirm-style flows (video comments section);
/// otherwise Block applies immediately with toast + undo.
struct AuthorRowActions: View {
    @StateObject private var friends = FriendsStore.shared
    @EnvironmentObject var api: APIClient
    let author: String
    var authorChannelId: String? = nil
    var youtubeCommentId: String? = nil
    var videoId: String? = nil
    var onBlockRequest: ((String, String?, String?) -> Void)? = nil
    var onChanged: () -> Void = {}

    var body: some View {
        HStack(spacing: 8) {
            NavigationLink(value: AuthorRef(name: author)) {
                HStack(spacing: 6) {
                    Text(author).font(.caption).bold().foregroundStyle(.white).lineLimit(1)
                    if friends.isFriend(author) {
                        Text("FRIEND").font(.caption2).bold()
                            .foregroundStyle(.white)
                            .padding(.horizontal, 5).padding(.vertical, 1)
                            .background(T.ok).clipShape(Capsule())
                    }
                }
            }
            .buttonStyle(.plain)
            Spacer()
            Button(friends.isFriend(author) ? "Unfollow" : "Follow") {
                Task {
                    await friends.toggle(author)
                    onChanged()
                }
            }
            .font(.caption2).bold()
            .foregroundStyle(friends.isFriend(author) ? T.ok : T.sub)
            .accessibilityLabel(friends.isFriend(author) ? "Unfollow \(author)" : "Follow \(author)")
            Button("Block") {
                H.tap()
                if let req = onBlockRequest {
                    req(author, youtubeCommentId, authorChannelId)
                } else {
                    Task { await blockNow() }
                }
            }
            .font(.caption2).bold().foregroundStyle(T.accent)
            .accessibilityLabel("Block \(author)")
        }
    }

    private func blockNow() async {
        do {
            try await api.blockAuthor(authorName: author, authorChannelId: authorChannelId,
                                      youtubeCommentId: youtubeCommentId, videoId: videoId)
            ToastCenter.shared.showOK("Author blocked.", undo: {
                Task { try? await APIClient.shared.unblockAuthorByName(author) }
            })
            onChanged()
        } catch {
            ToastCenter.shared.showError("Couldn't block — \(error.localizedDescription)")
        }
    }
}

/// Redacted placeholder for a blocked author's own text. The nested replies
/// of OTHER authors are always rendered alongside — blocking never nukes
/// the subtree (matches the server's stub rule).
struct BlockedStub: View {
    var body: some View {
        HStack(spacing: 6) {
            Image(systemName: "nosign").font(.caption2).foregroundStyle(T.faint)
            Text("Blocked author — hidden. Replies from others are still shown.")
                .font(.caption2).foregroundStyle(T.faint)
        }
        .padding(8)
        .background(T.card2.opacity(0.5))
        .clipShape(RoundedRectangle(cornerRadius: 8))
    }
}

struct ForumView: View {
    @EnvironmentObject var api: APIClient
    // Video-first: one row per video with its read state (like the web forum).
    // Thread soup lives one tap deeper, per video.
    @State private var mode = UserDefaults.standard.string(forKey: "forumModeV2") ?? "videos"
    @State private var threads: [ForumThreadDto] = []
    @State private var videos: [ForumVideoDto] = []
    @State private var channels: [ChannelDto] = []
    @State private var page = 1
    @State private var total = 0
    @State private var hideRead = UserDefaults.standard.object(forKey: "forumHideRead") as? Bool ?? true
    @State private var sort = UserDefaults.standard.string(forKey: "forumSort") ?? "active"
    @State private var channelId = UserDefaults.standard.string(forKey: "forumChannel") ?? ""
    @State private var filtersOpen = !UserDefaults.standard.bool(forKey: "forumFiltersSeen")
    @State private var search = ""
    @State private var loading = false
    @State private var firstLoad = true
    @State private var error: String?
    @State private var blockedInfo = ""
    @State private var hiddenTotal = 0
    @State private var pushedVideo: VideoPush?
    @StateObject private var router = VideoCommentsRouter.shared
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    let sorts = [("active", "Active"), ("new", "New"), ("top", "Top"), ("replies", "Most replies")]

    var body: some View {
        GeometryReader { geo in
            ScrollViewReader { proxy in
                // Pinned header (title, mode, filters, totals): chip taps reload
                // the list, which must never move the controls.
                VStack(spacing: 0) {
                    header
                    modeChips
                    filterBar(panelMax: max(280, geo.size.height * 0.5))
                // Totals like the web forum (item: count on every screen).
                if !firstLoad, error == nil {
                    Text(countSummary)
                        .font(.caption).foregroundStyle(T.sub)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .padding(.horizontal, 16).padding(.top, 2)
                }
                List {
                    Color.clear
                        .frame(height: 1)
                        .id("top")
                        .listRowBackground(Color.clear)
                        .listRowInsets(EdgeInsets())
                        .listRowSeparator(.hidden)
                if firstLoad {
                    ForEach(0..<5, id: \.self) { _ in
                        RoundedRectangle(cornerRadius: T.cardRadius).fill(T.card)
                            .frame(height: 120)
                            .listRowBackground(Color.clear)
                            .listRowSeparator(.hidden)
                    }
                    .redacted(reason: .placeholder)
                } else if let error {                    VStack(spacing: 10) {
                        Text("Couldn't load the forum.").foregroundStyle(.white).bold()
                        Text(error).font(.caption).foregroundStyle(T.sub)
                        Button("Retry") { reload() }
                            .font(.subheadline).bold().foregroundStyle(.white)
                            .padding(.horizontal, 20).padding(.vertical, 10)
                            .background(T.accent).clipShape(Capsule())
                    }
                    .frame(maxWidth: .infinity).padding(.top, 40)
                    .listRowBackground(Color.clear)
                    .listRowSeparator(.hidden)
                } else if mode == "threads" ? threads.isEmpty : videos.isEmpty {
                    emptyState
                        .listRowBackground(Color.clear)
                        .listRowSeparator(.hidden)
                } else if mode == "threads" {
                    ForEach(threads) { t in
                        NavigationLink(value: t) {
                            ThreadCard(thread: t,
                                       onToggleRead: { Task { await toggleRead(t) } },
                                       onChanged: { reload() })
                        }
                        .listRowBackground(Color.clear)
                        .listRowInsets(EdgeInsets(top: 5, leading: 16, bottom: 5, trailing: 16))
                        .listRowSeparator(.hidden)
                        .swipeActions(edge: .trailing, allowsFullSwipe: true) {
                            Button(t.isRead ? "Unread" : "Read") {
                                H.tap()
                                Task { await toggleRead(t) }
                            }
                            .tint(t.isRead ? .gray : T.accent)
                        }
                        .swipeActions(edge: .leading) {
                            Button("Hide") { Task { await hide(t) } }
                                .tint(.orange)
                        }
                        .onAppear {
                            if t.id == threads.last?.id { loadMore() }
                        }
                    }
                } else {
                    // One-tap: every loaded video marked, loudly confirmed.
                    Button("Mark all read ✓") { Task { await markAllRead() } }
                        .font(.subheadline).bold().foregroundStyle(.white)
                        .frame(maxWidth: .infinity).padding(.vertical, 11)
                        .background(T.accent).clipShape(RoundedRectangle(cornerRadius: 12))
                        .padding(.horizontal, 16)
                        .accessibilityLabel("Mark all videos read")
                    ForEach(videos) { v in
                        ForumVideoRow(video: v, onChanged: { reload() })
                            .listRowBackground(Color.clear)
                            .listRowInsets(EdgeInsets(top: 5, leading: 16, bottom: 5, trailing: 16))
                            .listRowSeparator(.hidden)
                            .onAppear {
                                if v.videoId == videos.last?.videoId { loadMore() }
                            }
                    }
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
            .task { if threads.isEmpty && videos.isEmpty { reload() } }
            .onAppear {
                Task {
                    await loadChannels()
                    await FriendsStore.shared.refresh()
                }
            }
            } // VStack (pinned header)
            .background(T.bg)
            .searchable(text: $search, prompt: mode == "threads" ? "Search comments" : "Search videos")
            .onSubmit(of: .search) { reload() }
            .navigationDestination(for: ForumThreadDto.self) { t in
                ThreadDetailView(threadId: t.id)
            }
            .navigationDestination(for: VideoRef.self) { r in
                VideoDetailView(videoId: r.id)
            }
            .navigationDestination(for: AuthorRef.self) { a in
                AuthorActivityView(author: a.name)
            }
            .navigationDestination(item: $pushedVideo) { p in
                ForumVideoThreadsView(videoId: p.videoId, autoRefresh: true)
            }
            .onReceive(router.$pendingVideoId) { id in
                if let id {
                    pushedVideo = VideoPush(videoId: id)
                    router.pendingVideoId = nil
                }
            }
            .onAppear {
                // Tab laziness: consume a pending deep-link missed while away.
                if pushedVideo == nil, let id = router.pendingVideoId {
                    pushedVideo = VideoPush(videoId: id)
                    router.pendingVideoId = nil
                }
            }
            .overlay(alignment: .bottomTrailing) {
                if (mode == "threads" ? threads.count : videos.count) > 20 {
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

    private var header: some View {
        HStack {
            Text("Forum")
                .font(.system(size: 28, weight: .black)).foregroundStyle(.white)
            Spacer()
            NavigationLink(destination: FriendsView()) {
                Image(systemName: "person.2.fill")
                    .foregroundStyle(.white)
                    .frame(width: 44, height: 44)
                    .background(T.card).clipShape(Circle())
            }
            .accessibilityLabel("Followed authors")
        }
        .padding(.horizontal, 16).padding(.top, 8)
    }

    private var modeChips: some View {
        HStack(spacing: 8) {
            Chip(label: "Videos", active: mode == "videos") { setMode("videos") }
            Chip(label: "Threads", active: mode == "threads") { setMode("threads") }
        }
        .padding(.horizontal, 16).padding(.vertical, 4)
    }

    private func setMode(_ m: String) {
        H.select()
        mode = m
        UserDefaults.standard.set(m, forKey: "forumModeV2")
        reload()
    }

    // Collapsible filter bar: one-line applied summary, expands on tap,
    // collapses on Apply (item 9). State persisted (item 11).
    private var forumFilterCount: Int {
        var n = 0
        if !hideRead { n += 1 }
        if sort != "active" { n += 1 }
        if !channelId.isEmpty { n += 1 }
        return n
    }

    private func filterBar(panelMax: CGFloat) -> some View {
        DisclosureGroup(isExpanded: $filtersOpen) {
            VStack(alignment: .leading, spacing: 10) {
                ScrollView {
                    VStack(alignment: .leading, spacing: 10) {
                    if mode == "threads" {
                        Text("Show").font(.caption2).bold().foregroundStyle(T.faint)
                        HStack(spacing: 8) {
                            Chip(label: "Unread", active: hideRead) {
                                hideRead = true; saveFilters()
                            }
                            Chip(label: "All", active: !hideRead) {
                                hideRead = false; saveFilters()
                            }
                        }
                        Text("Sort").font(.caption2).bold().foregroundStyle(T.faint)
                        ScrollView(.horizontal, showsIndicators: false) {
                            HStack(spacing: 8) {
                                ForEach(sorts, id: \.0) { key, label in
                                    Chip(label: label, active: sort == key) {
                                        sort = key; saveFilters()
                                    }
                                }
                            }
                        }
                    } else {
                        Text("Sort videos").font(.caption2).bold().foregroundStyle(T.faint)
                        HStack(spacing: 8) {
                            ForEach([("active", "Active"), ("new", "New"), ("threads", "Most threads")], id: \.0) { key, label in
                                Chip(label: label, active: sort == key || (sort == "top" && key == "active")) {
                                    sort = key; saveFilters()
                                }
                            }
                        }
                        HStack(spacing: 8) {
                            Chip(label: hideRead ? "Hiding read ✓" : "Hide read", active: hideRead) {
                                hideRead.toggle(); saveFilters()
                            }
                        }
                    }
                    Text("Channel").font(.caption2).bold().foregroundStyle(T.faint)
                    ScrollView(.horizontal, showsIndicators: false) {
                        HStack(spacing: 8) {
                            Chip(label: "All", active: channelId.isEmpty) {
                                channelId = ""; saveFilters()
                            }
                            ForEach(channels) { c in
                                Chip(label: c.name, active: channelId == c.id) {
                                    channelId = c.id; saveFilters()
                                }
                            }
                        }
                    }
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
                        UserDefaults.standard.set(true, forKey: "forumFiltersSeen")
                        smartAnimate(reduceMotion) { filtersOpen = false }
                        reload()
                    }
                    .font(.subheadline).bold().foregroundStyle(.white)
                    .padding(.horizontal, 22).padding(.vertical, 10)
                    .background(T.accent).clipShape(Capsule())
                    .accessibilityLabel("Apply filters")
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
                    if forumFilterCount > 0 {
                        Text("\(forumFilterCount)")
                            .font(.caption2).bold().foregroundStyle(.white)
                            .frame(minWidth: 20, minHeight: 20)
                            .background(T.accent).clipShape(Capsule())
                    }
                    Text(filterSummary).font(.caption).foregroundStyle(T.sub).lineLimit(1)
                    Spacer()
                    Image(systemName: filtersOpen ? "chevron.up" : "chevron.down")
                        .font(.caption).foregroundStyle(T.sub)
                }
                .padding(.horizontal, 14).padding(.vertical, 12)
                .background(T.card)
                .overlay(RoundedRectangle(cornerRadius: 12).stroke(T.accent.opacity(0.6), lineWidth: 1))
                .clipShape(RoundedRectangle(cornerRadius: 12))
                .accessibilityLabel("Forum filters, \(filterSummary)")
            }
            .disclosureGroupStyle(FilterDisclosureStyle())
            .padding(.horizontal, 16)
            .onChange(of: filtersOpen) { _, open in
                if open { UserDefaults.standard.set(true, forKey: "forumFiltersSeen") }
            }
    }

    /// Totals line mirroring the web forum counts.
    private var countSummary: String {
        if mode == "threads" {
            var s = "\(total) thread\(total == 1 ? "" : "s")"
            if !blockedInfo.isEmpty { s += " · \(blockedInfo)" }
            return s
        }
        return "\(total) video\(total == 1 ? "" : "s") with discussion"
    }

    private var filterSummary: String {        var parts: [String] = [mode == "threads" ? "Threads" : "Videos"]
        if mode == "threads" {
            parts.append(hideRead ? "Unread" : "All")
            parts.append(sorts.first(where: { $0.0 == sort })?.1 ?? sort)
        } else {
            parts.append(hideRead ? "Hiding read" : "All")
        }
        if let c = channels.first(where: { $0.id == channelId }) {
            parts.append(c.name)
        }
        if !search.isEmpty { parts.append("“\(search)”") }
        return parts.joined(separator: " · ")
    }

    private func saveFilters() {
        UserDefaults.standard.set(hideRead, forKey: "forumHideRead")
        UserDefaults.standard.set(sort, forKey: "forumSort")
        UserDefaults.standard.set(channelId, forKey: "forumChannel")
        reload()
    }

    private func resetFilters() {
        H.tap()
        hideRead = true
        sort = "active"
        channelId = ""
        search = ""
        saveFilters()
        ToastCenter.shared.show("Filters reset to defaults.")
    }

    private var emptyState: some View {
        VStack(spacing: 8) {
            Image(systemName: "bubble.left.and.bubble.right.fill")
                .font(.largeTitle).foregroundStyle(T.faint)
            if mode == "threads" && hiddenTotal > 0 {
                Text("Threads are filtered out").foregroundStyle(.white).bold()
                Text(blockedInfo).font(.caption).foregroundStyle(T.sub)
                    .multilineTextAlignment(.center)
                Button("Show everything") {
                    hideRead = false
                    UserDefaults.standard.set(false, forKey: "forumHideRead")
                    reload()
                }
                .font(.subheadline).bold().foregroundStyle(.white)
                .padding(.horizontal, 20).padding(.vertical, 10)
                .background(T.accent).clipShape(Capsule())
            } else {
                Text(mode == "threads"
                     ? (hideRead ? "All caught up." : "No threads yet.")
                     : (hideRead ? "No videos with unread discussion — try showing all." : "No videos yet."))
                    .foregroundStyle(T.sub).multilineTextAlignment(.center)
                Button("Reset filters") { resetFilters() }
                    .font(.subheadline).bold().foregroundStyle(T.accent)
            }
        }
        .frame(maxWidth: .infinity).padding(.top, 60)
    }

    // MARK: - Data (optimistic flips + rollback, items 12/14)

    private func reload() {
        page = 1
        Task { await load(append: false) }
    }

    private func loadMore() {
        guard !loading else { return }
        let count = mode == "threads" ? threads.count : videos.count
        guard count < total else { return }
        page += 1
        Task { await load(append: true) }
    }

    /// Mark every loaded video read, one loud confirmation at the end.
    private func markAllRead() async {
        H.tap()
        var done = 0
        var failed = 0
        for v in videos {
            do {
                try await api.markVideoThreadsRead(videoId: v.videoId)
                done += 1
            } catch {
                failed += 1
            }
        }
        if failed == 0 {
            ToastCenter.shared.showOK("All \(done) videos marked read.")
        } else {
            ToastCenter.shared.showError("Marked \(done), \(failed) failed.")
        }
        reload()
    }

    private func load(append: Bool) async {
        await MainActor.run {
            loading = true
            if !append { error = nil }
        }
        do {
            if mode == "threads" {
                let res = try await api.fetchForum(page: page, pageSize: 20,
                                                   hideRead: hideRead, sort: sort,
                                                   search: search,
                                                   channelId: channelId.isEmpty ? nil : channelId)
                await MainActor.run {
                    total = res.total
                    var hidden: [String] = []
                    if res.readHidden > 0 { hidden.append("\(res.readHidden) read hidden") }
                    if res.blockedHidden > 0 { hidden.append("\(res.blockedHidden) blocked hidden") }
                    if let h = res.hiddenHidden, h > 0 { hidden.append("\(h) hidden") }
                    blockedInfo = hidden.joined(separator: " · ")
                    hiddenTotal = res.readHidden + res.blockedHidden + (res.hiddenHidden ?? 0)
                    if append { threads += res.items } else { threads = res.items }
                    loading = false; firstLoad = false
                }
            } else {
                let res = try await api.fetchForumVideos(page: page, pageSize: 20,
                                                         search: search,
                                                         channelId: channelId.isEmpty ? nil : channelId,
                                                         sort: sort == "top" || sort == "replies" ? "active" : sort,
                                                         hideRead: hideRead)
                await MainActor.run {
                    total = res.total
                    if append { videos += res.items } else { videos = res.items }
                    loading = false; firstLoad = false
                }
            }
        } catch {
            await MainActor.run {
                self.error = error.localizedDescription
                loading = false; firstLoad = false
            }
        }
    }

    private func loadChannels() async {
        if let list = try? await api.fetchChannels() {
            await MainActor.run { channels = list }
        }
    }

    /// Optimistic read/unread flip with rollback + toast (items 12/14/15).
    private func toggleRead(_ t: ForumThreadDto) async {
        let wantRead = !t.isRead
        H.tap()
        await MainActor.run {
            if let i = threads.firstIndex(where: { $0.id == t.id }) {
                threads[i].isRead = wantRead
            }
        }
        do {
            if wantRead { try await api.markThreadRead(id: t.id) }
            else { try await api.markThreadUnread(id: t.id) }
            await MainActor.run {
                if wantRead {
                    ToastCenter.shared.showOK("Marked read.", undo: {
                        Task { await untoggle(t, to: false) }
                    })
                }
            }
        } catch {
            await MainActor.run {
                if let i = threads.firstIndex(where: { $0.id == t.id }) {
                    threads[i].isRead = t.isRead // rollback
                }
            }
            ToastCenter.shared.showError("Couldn't update — \(error.localizedDescription)")
        }
    }

    private func untoggle(_ t: ForumThreadDto, to read: Bool) async {
        do {
            if read { try await api.markThreadRead(id: t.id) }
            else { try await api.markThreadUnread(id: t.id) }
            await reload()
        } catch {
            ToastCenter.shared.showError("Undo failed — \(error.localizedDescription)")
        }
    }

    private func hide(_ t: ForumThreadDto) async {
        H.tap()
        await MainActor.run { threads.removeAll(where: { $0.id == t.id }) }
        do {
            try await api.hideThread(id: t.id)
            ToastCenter.shared.showOK("Thread hidden.", undo: {
                Task {
                    try? await APIClient.shared.unhideThread(id: t.id)
                    await MainActor.run { self.reload() }
                }
            })
        } catch {
            ToastCenter.shared.showError("Couldn't hide — \(error.localizedDescription)")
            await reload()
        }
    }
}

// MARK: - Forum video row (web ForumPage parity: counts + refresh + mark read)

struct ForumVideoRow: View {
    @EnvironmentObject var api: APIClient
    let video: ForumVideoDto
    var onChanged: () -> Void = {}

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .top, spacing: 12) {
                Thumb(url: api.absoluteURL("/api/v1/videos/\(video.videoId)/thumbnail"),
                      fallback: api.ytThumbnail(youtubeId: video.youtubeVideoId, live: false),
                      radius: 10)
                    .frame(width: 104, height: 59)
                VStack(alignment: .leading, spacing: 6) {
                    HStack(spacing: 6) {
                        // Read state first: the whole point of this row.
                        if video.unreadCount > 0 {
                            Text("\(video.unreadCount) unread")
                                .font(.caption2).bold().foregroundStyle(.white)
                                .padding(.horizontal, 8).padding(.vertical, 3)
                                .background(T.accent).clipShape(Capsule())
                        } else {
                            Text("All read ✓")
                                .font(.caption2).bold().foregroundStyle(T.ok)
                        }
                        Spacer()
                        Text(timeAgo(video.lastActivityAtUtc)).font(.caption2).foregroundStyle(T.faint)
                    }
                    NavigationLink(value: VideoRef(id: video.videoId)) {
                        Text(video.videoTitle).font(.subheadline).bold()
                            .foregroundStyle(.white).lineLimit(2)
                    }
                    .buttonStyle(.plain)
                    Text("\(video.channelName) · \(video.threadCount) threads · \(video.replyCount) replies\(video.isWatched ? " · watched" : "")")
                        .font(.caption).foregroundStyle(T.sub).lineLimit(1)
                }
            }
            HStack(spacing: 10) {
                NavigationLink(value: VideoRef(id: video.videoId)) {
                    Label("Threads", systemImage: "bubble.right.fill")
                        .font(.caption).bold().foregroundStyle(.white)
                        .padding(.horizontal, 14).padding(.vertical, 8)
                        .background(T.card2).clipShape(Capsule())
                }
                .buttonStyle(.plain)
                Button("Refresh") {
                    H.tap()
                    Task {
                        do {
                            _ = try await api.refreshVideoComments(id: video.videoId)
                            ToastCenter.shared.showOK("Comments refreshed.")
                            onChanged()
                        } catch {
                            ToastCenter.shared.showError("Refresh failed — \(error.localizedDescription)")
                        }
                    }
                }
                .font(.caption).bold().foregroundStyle(.white)
                .padding(.horizontal, 14).padding(.vertical, 8)
                .background(T.card2).clipShape(Capsule())
                Spacer()
                Button(video.unreadCount > 0 ? "Mark read" : "Read ✓") {
                    H.tap()
                    Task {
                        do {
                            try await api.markVideoThreadsRead(videoId: video.videoId)
                            ToastCenter.shared.showOK("Video marked read.")
                            onChanged()
                        } catch {
                            ToastCenter.shared.showError("Couldn't update — \(error.localizedDescription)")
                        }
                    }
                }
                .font(.caption).bold().foregroundStyle(.white)
                .padding(.horizontal, 14).padding(.vertical, 8)
                .background(video.unreadCount > 0 ? T.accent : T.card2).clipShape(Capsule())
                .disabled(video.unreadCount == 0)
            }
        }
        .padding(12)
        .background(T.card)
        .clipShape(RoundedRectangle(cornerRadius: T.cardRadius))
    }
}

// MARK: - Thread card (feed rows: full text + author actions)

struct ThreadCard: View {
    let thread: ForumThreadDto
    var onToggleRead: () -> Void = {}
    var onChanged: () -> Void = {}

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 8) {
                if !thread.isRead {
                    Circle().fill(T.accent).frame(width: 8, height: 8)
                }
                Text(timeAgo(thread.publishedAtUtc)).font(.caption2).foregroundStyle(T.faint)
                Spacer()
            }
            AuthorRowActions(author: thread.author,
                             authorChannelId: thread.authorChannelId,
                             youtubeCommentId: thread.youtubeCommentId,
                             videoId: thread.videoId,
                             onChanged: onChanged)
            if thread.isHidden ?? false {
                BlockedStub()
            } else {
                Text(thread.text).font(.subheadline).foregroundStyle(.white.opacity(0.9))
            }
            NavigationLink(value: VideoRef(id: thread.videoId)) {
                Label(thread.videoTitle, systemImage: "play.rectangle.fill")
                    .font(.caption).foregroundStyle(T.sub).lineLimit(1)
            }
            .buttonStyle(.plain)
            HStack(spacing: 12) {
                Label("\(thread.likeCount)", systemImage: "hand.thumbsup.fill")
                    .font(.caption).foregroundStyle(T.sub)
                Label("\(thread.replyCount)", systemImage: "bubble.right.fill")
                    .font(.caption).foregroundStyle(T.sub)
                Spacer()
                // One-tap mark while listening — mini player keeps audio going.
                Button(thread.isRead ? "Unread" : "Got it ✓", action: onToggleRead)
                    .font(.caption).bold()
                    .foregroundStyle(thread.isRead ? T.sub : .white)
                    .padding(.horizontal, 14).padding(.vertical, 8)
                    .background(thread.isRead ? T.card2 : T.accent)
                    .clipShape(Capsule())
                    .buttonStyle(.plain)
                    .accessibilityLabel(thread.isRead ? "Mark thread unread" : "Mark thread read")
            }
        }
        .padding(14)
        .background(T.card)
        .clipShape(RoundedRectangle(cornerRadius: T.cardRadius))
        .opacity(thread.isRead ? 0.75 : 1)
    }
}

// MARK: - Expandable thread (video threads page: thread + nested replies inline)

/// The thread-page layout, inline: author actions, complete text, the same
/// nested ReplyRows as the full thread page (server-sent previews, zero extra
/// fetches), and a link into the full thread for the rest.
struct ExpandableThreadCard: View {
    let thread: ForumThreadDto
    var onChanged: () -> Void = {}

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 8) {
                if !thread.isRead {
                    Circle().fill(T.accent).frame(width: 8, height: 8)
                }
                Text(timeAgo(thread.publishedAtUtc)).font(.caption2).foregroundStyle(T.faint)
                Spacer()
                Label("\(thread.likeCount)", systemImage: "hand.thumbsup.fill")
                    .font(.caption).foregroundStyle(T.sub)
            }
            AuthorRowActions(author: thread.author,
                             authorChannelId: thread.authorChannelId,
                             youtubeCommentId: thread.youtubeCommentId,
                             videoId: thread.videoId,
                             onChanged: onChanged)
            if thread.isHidden ?? false {
                BlockedStub()
            } else {
                Text(thread.text).font(.subheadline).foregroundStyle(.white.opacity(0.92))
            }
            HStack(spacing: 10) {
                Button(thread.isRead ? "Unread" : "Got it ✓") {
                    H.tap()
                    Task { await flipRead() }
                }
                .font(.caption).bold()
                .foregroundStyle(thread.isRead ? T.sub : .white)
                .padding(.horizontal, 14).padding(.vertical, 8)
                .background(thread.isRead ? T.card2 : T.accent)
                .clipShape(Capsule())
                .buttonStyle(.plain)
                Button((thread.isHidden ?? false) ? "Unhide" : "Hide") {
                    H.tap()
                    Task { await flipHidden() }
                }
                .font(.caption).bold().foregroundStyle(.white)
                .padding(.horizontal, 14).padding(.vertical, 8)
                .background(T.card2).clipShape(Capsule())
                .buttonStyle(.plain)
                Spacer()
                NavigationLink(value: thread) {
                    Label(
                        thread.replyCount > thread.previewReplies.count
                            ? "All \(thread.replyCount) replies →"
                            : "Full thread →",
                        systemImage: "arrow.up.right.circle.fill")
                        .font(.caption).bold().foregroundStyle(T.accent)
                }
                .buttonStyle(.plain)
            }
            // Same nested rows as the thread page — no tap-to-expand needed.
            ForEach(thread.previewReplies) { r in
                ReplyRow(reply: r, depth: 1, videoId: thread.videoId,
                         onChanged: onChanged)
            }
        }
        .padding(14)
        .background(T.card)
        .clipShape(RoundedRectangle(cornerRadius: T.cardRadius))
        .opacity(thread.isRead ? 0.85 : 1)
    }

    @EnvironmentObject private var api: APIClient

    private func flipRead() async {
        do {
            if thread.isRead { try await api.markThreadUnread(id: thread.id) }
            else { try await api.markThreadRead(id: thread.id) }
            onChanged()
        } catch {
            ToastCenter.shared.showError("Couldn't update — \(error.localizedDescription)")
        }
    }

    private func flipHidden() async {
        do {
            if thread.isHidden ?? false { try await api.unhideThread(id: thread.id) }
            else { try await api.hideThread(id: thread.id) }
            onChanged()
        } catch {
            ToastCenter.shared.showError("Couldn't update — \(error.localizedDescription)")
        }
    }
}

// MARK: - Thread detail (mirrors VideoThreadPage)

struct ThreadDetailView: View {
    @EnvironmentObject var api: APIClient
    let threadId: String

    @State private var detail: ForumThreadDetailDto?
    @StateObject private var friends = FriendsStore.shared
    @State private var error: String?
    @State private var confirmBlock = false

    var body: some View {
        ScrollView {
            if let d = detail {
                VStack(alignment: .leading, spacing: 14) {
                    // Original comment
                    VStack(alignment: .leading, spacing: 8) {
                        NavigationLink(destination: AuthorActivityView(author: d.thread.author)) {
                            HStack {
                                Text(d.thread.author).font(.headline).foregroundStyle(.white)
                                if friends.isFriend(d.thread.author) {
                                    Text("FRIEND").font(.caption2).bold()
                                        .foregroundStyle(.white)
                                        .padding(.horizontal, 6).padding(.vertical, 2)
                                        .background(T.ok).clipShape(Capsule())
                                }
                                Spacer()
                                Image(systemName: "chevron.right").font(.caption).foregroundStyle(T.faint)
                            }
                        }
                        .buttonStyle(.plain)
                        if d.thread.isHidden ?? false {
                            BlockedStub()
                        } else {
                            Text(d.thread.text).font(.body).foregroundStyle(.white.opacity(0.92))
                        }
                        HStack(spacing: 14) {
                            Label("\(d.thread.likeCount)", systemImage: "hand.thumbsup.fill")
                            Text(timeAgo(d.thread.publishedAtUtc))
                        }
                        .font(.caption).foregroundStyle(T.sub)
                        NavigationLink(destination: VideoDetailView(videoId: d.thread.videoId)) {
                            Label("Open video: \(d.thread.videoTitle)", systemImage: "play.circle.fill")
                                .font(.caption).foregroundStyle(T.accent).lineLimit(2)
                        }
                    }
                    .padding(16)
                    .background(T.card)
                    .clipShape(RoundedRectangle(cornerRadius: T.cardRadius))

                    // Actions (big, tappable while listening)
                    actionGrid(d.thread)

                    // Replies — always fully expanded, like the thread itself.
                    Text("Replies (\(d.replies.count))")
                        .font(.headline).foregroundStyle(.white)
                    ForEach(d.replies) { r in
                        ReplyRow(reply: r, depth: 0, videoId: d.thread.videoId,
                                 onChanged: { Task { await load() } })
                    }
                    Color.clear.frame(height: 100)
                }
                .padding(16)
            } else if let error {
                VStack(spacing: 10) {
                    Text("Couldn't load this thread.").foregroundStyle(.white).bold()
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
        .navigationTitle("Thread")
        .navigationBarTitleDisplayMode(.inline)
        .task { await load() }
        .refreshable { await load() }
        .confirmationDialog("Block this author?", isPresented: $confirmBlock, titleVisibility: .visible) {
            if let d = detail {
                Button("Block \(d.thread.author)", role: .destructive) {
                    Task { await block(d.thread.author, ytId: d.thread.youtubeCommentId, channelId: d.thread.authorChannelId, videoId: d.thread.videoId) }
                }
            }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text("You won't see their comments anymore. You can unblock in Settings → Blocked authors.")
        }
    }

    private func actionGrid(_ t: ForumThreadDto) -> some View {
        VStack(spacing: 10) {
            HStack(spacing: 10) {
                bigBtn(t.isRead ? "Mark unread" : "Mark read ✓",
                       icon: t.isRead ? "envelope.open" : "envelope.badge.fill",
                       primary: !t.isRead) {
                    Task { await flipRead(t) }
                }
                bigBtn((t.isHidden ?? false) ? "Unhide" : "Hide",
                       icon: "eye.slash.fill", primary: false) {
                    Task { await flipHidden(t) }
                }
            }
            HStack(spacing: 10) {
                bigBtn(friends.isFriend(t.author) ? "Unfollow" : "Follow",
                       icon: "person.badge.plus", primary: false) {
                    Task { await friends.toggle(t.author) }
                }
                bigBtn("Block", icon: "nosign", primary: false, danger: true) {
                    H.tap()
                    confirmBlock = true
                }
            }
        }
    }

    private func bigBtn(_ label: String, icon: String, primary: Bool,
                       danger: Bool = false, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Label(label, systemImage: icon)
                .font(.subheadline).bold()
                .foregroundStyle(danger ? T.accent : .white)
                .frame(maxWidth: .infinity).padding(.vertical, 12)
                .background(primary ? T.accent : T.card)
                .clipShape(RoundedRectangle(cornerRadius: 12))
        }
    }

    /// Optimistic read flip + toast; hide flip with undo (items 12/14/15/31).
    private func flipRead(_ t: ForumThreadDto) async {
        H.tap()
        let wantRead = !t.isRead
        await MainActor.run { detail?.thread.isRead = wantRead }
        do {
            if wantRead { try await api.markThreadRead(id: t.id) }
            else { try await api.markThreadUnread(id: t.id) }
            if wantRead {
                ToastCenter.shared.showOK("Marked read.", undo: {
                    Task { [t] in await self.flipReadSilent(t, to: false) }
                })
            }
        } catch {
            await MainActor.run { detail?.thread.isRead = t.isRead }
            ToastCenter.shared.showError("Couldn't update — \(error.localizedDescription)")
        }
    }

    private func flipReadSilent(_ t: ForumThreadDto, to read: Bool) async {
        do {
            if read { try await api.markThreadRead(id: t.id) }
            else { try await api.markThreadUnread(id: t.id) }
            await load()
        } catch {
            ToastCenter.shared.showError("Undo failed — \(error.localizedDescription)")
        }
    }

    private func flipHidden(_ t: ForumThreadDto) async {
        H.tap()
        let hiding = !(t.isHidden ?? false)
        await MainActor.run { detail?.thread.isHidden = hiding }
        do {
            if hiding { try await api.hideThread(id: t.id) }
            else { try await api.unhideThread(id: t.id) }
            if hiding {
                ToastCenter.shared.showOK("Thread hidden.", undo: {
                    Task { [t] in await self.flipHiddenSilent(t, to: false) }
                })
            }
        } catch {
            await MainActor.run { detail?.thread.isHidden = t.isHidden }
            ToastCenter.shared.showError("Couldn't update — \(error.localizedDescription)")
        }
    }

    private func flipHiddenSilent(_ t: ForumThreadDto, to hidden: Bool) async {
        do {
            if hidden { try await api.hideThread(id: t.id) }
            else { try await api.unhideThread(id: t.id) }
            await load()
        } catch {
            ToastCenter.shared.showError("Undo failed — \(error.localizedDescription)")
        }
    }

    private func block(_ name: String, ytId: String?, channelId: String? = nil, videoId: String) async {
        do {
            try await api.blockAuthor(authorName: name, authorChannelId: channelId,
                                      youtubeCommentId: ytId, videoId: videoId)
            ToastCenter.shared.showOK("Author blocked.", undo: {
                Task {
                    try? await APIClient.shared.unblockAuthorByName(name)
                }
            })
            await load()
        } catch {
            ToastCenter.shared.showError("Couldn't block — \(error.localizedDescription)")
        }
    }

    private func load() async {
        do {
            let d = try await api.fetchThread(id: threadId)
            await MainActor.run {
                detail = d
                error = nil
            }
            await friends.refresh()
        } catch {
            await MainActor.run { self.error = error.localizedDescription }
        }
    }
}

/// One thread reply + its nested children, fully expanded. Same single
/// author row everywhere; blocked stubs keep other authors' children.
struct ReplyRow: View {
    let reply: ForumReplyDto
    var depth: Int
    var videoId: String = ""
    var onChanged: () -> Void = {}

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            if reply.isHidden ?? false {
                BlockedStub()
            } else {
                AuthorRowActions(author: reply.author,
                                 authorChannelId: reply.authorChannelId,
                                 youtubeCommentId: reply.youtubeCommentId,
                                 videoId: videoId,
                                 onChanged: onChanged)
                Text(reply.text).font(.subheadline).foregroundStyle(.white.opacity(0.88))
                HStack(spacing: 12) {
                    Text(timeAgo(reply.publishedAtUtc)).font(.caption2).foregroundStyle(T.faint)
                    Label("\(reply.likeCount)", systemImage: "hand.thumbsup")
                        .font(.caption2).foregroundStyle(T.sub)
                }
            }
            if let kids = reply.replies {
                ForEach(kids) { k in
                    ReplyRow(reply: k, depth: depth + 1, videoId: videoId,
                             onChanged: onChanged)
                        .padding(.leading, 12)
                        .overlay(alignment: .leading) {
                            T.card2.frame(width: 2).padding(.vertical, 4)
                        }
                }
            }
        }
        .padding(12)
        .background(T.card.opacity(0.7))
        .clipShape(RoundedRectangle(cornerRadius: 12))
    }
}

// MARK: - Author activity (mirrors UserActivityPage)

struct AuthorActivityView: View {
    @EnvironmentObject var api: APIClient
    let author: String

    @State private var act: AuthorActivityDto?
    @StateObject private var friends = FriendsStore.shared
    @State private var error: String?

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 14) {
                HStack {
                    VStack(alignment: .leading, spacing: 4) {
                        Text(author).font(.title2).bold().foregroundStyle(.white)
                        if let a = act {
                            Text("\(a.threadCount) threads · \(a.replyCount) replies · \(a.totalLikes) likes")
                                .font(.caption).foregroundStyle(T.sub)
                        }
                    }
                    Spacer()
                    Button(friends.isFriend(author) ? "Following ✓" : "Follow") {
                        Task { await friends.toggle(author) }
                    }
                    .font(.caption).bold().foregroundStyle(.white)
                    .padding(.horizontal, 16).padding(.vertical, 10)
                    .background(friends.isFriend(author) ? T.ok : T.accent)
                    .clipShape(Capsule())
                }
                if let a = act {
                    LazyVStack(spacing: 10) {
                        ForEach(a.items) { item in
                            NavigationLink(destination: VideoDetailView(videoId: item.videoId)) {
                                VStack(alignment: .leading, spacing: 6) {
                                    HStack {
                                        Text(item.isThread ? "Started a thread" : "Replied")
                                            .font(.caption2).bold()
                                            .foregroundStyle(item.isThread ? T.accent : T.sub)
                                        Spacer()
                                        Text(timeAgo(item.publishedAtUtc))
                                            .font(.caption2).foregroundStyle(T.faint)
                                    }
                                    Text(item.text).font(.subheadline)
                                        .foregroundStyle(.white.opacity(0.9)).lineLimit(5)
                                    Label(item.videoTitle, systemImage: "play.rectangle.fill")
                                        .font(.caption).foregroundStyle(T.sub).lineLimit(1)
                                }
                                .padding(12)
                                .background(T.card)
                                .clipShape(RoundedRectangle(cornerRadius: 12))
                            }
                            .buttonStyle(.plain)
                        }
                    }
                } else if let error {
                    VStack(spacing: 10) {
                        Text("Couldn't load this author.").foregroundStyle(.white).bold()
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
            .padding(16)
        }
        .background(T.bg)
        .navigationTitle("Author")
        .navigationBarTitleDisplayMode(.inline)
        .task { await load() }
    }

    private func load() async {
        do {
            let a = try await api.fetchAuthorActivity(author: author)
            await MainActor.run { act = a; error = nil }
            // Store is the single source of truth for follow badges.
            await friends.refresh()
        } catch {
            await MainActor.run { self.error = error.localizedDescription }
        }
    }
}

// MARK: - Friends list

struct FriendsView: View {
    @EnvironmentObject var api: APIClient
    @StateObject private var store = FriendsStore.shared
    @State private var friends: [CommentFriendDto] = []
    @State private var error: String?

    var body: some View {
        List {
            if let error {
                Section {
                    Text(error).font(.caption).foregroundStyle(T.accent)
                    Button("Retry") { Task { await load() } }
                }
            }
            ForEach(friends) { f in
                NavigationLink(destination: AuthorActivityView(author: f.authorName)) {
                    HStack {
                        Avatar(url: nil, name: f.authorName, size: 36)
                        Text(f.authorName).foregroundStyle(.white)
                    }
                }
                .listRowBackground(T.card)
            }
            .onDelete { idx in
                for i in idx {
                    let f = friends[i]
                    Task {
                        await store.toggle(f.authorName)
                        await load()
                    }
                }
            }
        }
        .scrollContentBackground(.hidden)
        .background(T.bg)
        .navigationTitle("Followed authors")
        .navigationBarTitleDisplayMode(.inline)
        .task { await load() }
        .refreshable { await load() }
    }

    private func load() async {
        do {
            let list = try await api.fetchFriends()
            await MainActor.run { friends = list; error = nil }
            await store.refresh()
        } catch {
            await MainActor.run { self.error = error.localizedDescription }
        }
    }
}

// MARK: - Video comments section (used inside VideoDetailView)

struct CommentsSection: View {
    @EnvironmentObject var api: APIClient
    let videoId: String
    /// Total comment count from the video record (YouTube-side), like the web.
    var total: Int?

    struct BlockingTarget: Identifiable {
        let id = UUID()
        let name: String
        let ytId: String?
        let channelId: String?
    }

    @State private var comments: [VideoCommentDto]?
    @State private var refreshing = false
    @State private var blocking: BlockingTarget?

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                VStack(alignment: .leading, spacing: 2) {
                    Text("Comments").font(.headline).foregroundStyle(.white)
                    // Totals like the web: YouTube total + stored count.
                    Text(commentCountLine)
                        .font(.caption).foregroundStyle(T.sub)
                }
                Spacer()
                Button(refreshing ? "Refreshing…" : "Refresh") {
                    Task { await refresh() }
                }
                .font(.caption).bold().foregroundStyle(T.accent)
                .disabled(refreshing)
            }
            HStack(spacing: 10) {
                NavigationLink(destination: ForumVideoThreadsView(videoId: videoId)) {
                    Label("Forum threads", systemImage: "bubble.left.and.bubble.right.fill")
                        .font(.caption).bold().foregroundStyle(.white)
                        .padding(.horizontal, 14).padding(.vertical, 9)
                        .background(T.card2).clipShape(Capsule())
                }
                .buttonStyle(.plain)
                Button("Mark all read ✓") {
                    Task { try? await api.markVideoThreadsRead(videoId: videoId) }
                }
                .font(.caption).bold().foregroundStyle(.white)
                .padding(.horizontal, 14).padding(.vertical, 9)
                .background(T.accent).clipShape(Capsule())
            }
            if let comments {
                if comments.isEmpty {
                    Text("No comments stored yet — hit Refresh to pull from YouTube.")
                        .font(.caption).foregroundStyle(T.sub)
                }
                // Fully expanded: every thread and every reply, no truncation.
                // Blocked authors render as stubs; other authors' nested
                // replies underneath are always kept.
                ForEach(comments) { c in
                    VideoCommentRow(comment: c, videoId: videoId,
                                     onBlock: { blocking = BlockingTarget(name: $0, ytId: $1, channelId: $2) },
                                     onChanged: { Task { await initial() } })
                }
            } else {
                ProgressView().frame(maxWidth: .infinity)
                    .task { await initial() }
            }
        }
        .alert("Block author?", isPresented: Binding(
            get: { blocking != nil },
            set: { if !$0 { blocking = nil } }
        )) {
            Button("Block", role: .destructive) {
                if let b = blocking {
                    Task {
                        do {
                            try await api.blockAuthor(authorName: b.name,
                                                      authorChannelId: b.channelId,
                                                      youtubeCommentId: b.ytId,
                                                      videoId: videoId)
                            await MainActor.run { blocking = nil }
                            ToastCenter.shared.showOK("Author blocked.", undo: {
                                Task { try? await APIClient.shared.unblockAuthorByName(b.name) }
                            })
                            await initial()
                        } catch {
                            ToastCenter.shared.showError("Couldn't block — \(error.localizedDescription)")
                        }
                    }
                }
            }
            Button("Cancel", role: .cancel) { blocking = nil }
        } message: {
            Text("You won't see comments from \(blocking?.name ?? "") anymore.")
        }
    }

    private var commentCountLine: String {
        let stored = comments?.count ?? 0
        if let total, total > 0 {
            return "\(total) on YouTube · \(stored) stored"
        }
        return stored > 0 ? "\(stored) stored" : " "
    }

    private func initial() async {
        do {
            let list = try await api.fetchVideoComments(id: videoId)
            await MainActor.run { comments = list }
        } catch {
            await MainActor.run { comments = [] }
            ToastCenter.shared.showError("Couldn't load comments — \(error.localizedDescription)")
        }
    }

    private func refresh() async {
        await MainActor.run { refreshing = true }
        do {
            let list = try await api.refreshVideoComments(id: videoId)
            await MainActor.run { comments = list }
            ToastCenter.shared.showOK("Comments refreshed.")
        } catch {
            ToastCenter.shared.showError("Refresh failed — \(error.localizedDescription)")
        }
        await MainActor.run { refreshing = false }
    }
}

/// One video comment + its nested replies, fully expanded. A blocked
/// author's own text renders as a stub, but the replies of other authors
/// underneath are always kept (server stub rule, mirrored here).
struct VideoCommentRow: View {
    let comment: VideoCommentDto
    let videoId: String
    var depth = 0
    /// Confirm-style block flow (video comments section). Nil = immediate.
    var onBlock: ((String, String?, String?) -> Void)?
    var onChanged: () -> Void = {}

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            if comment.isHidden {
                // Blocked author: stub only, children (other authors) kept.
                BlockedStub()
            } else {
                AuthorRowActions(author: comment.author,
                                 authorChannelId: comment.authorChannelId,
                                 youtubeCommentId: comment.youtubeCommentId,
                                 videoId: videoId,
                                 onBlockRequest: onBlock,
                                 onChanged: onChanged)
                Text(comment.text).font(.subheadline).foregroundStyle(.white.opacity(0.88))
                HStack(spacing: 12) {
                    Text(timeAgo(comment.publishedAtUtc)).font(.caption2).foregroundStyle(T.faint)
                    Label("\(comment.likeCount)", systemImage: "hand.thumbsup")
                        .font(.caption2).foregroundStyle(T.sub)
                }
            }
            // Every reply, fully expanded, each with its own actions.
            // (Children render even under a blocked stub — never nuke subtrees.)
            ForEach(comment.replies) { r in
                VideoCommentRow(comment: r, videoId: videoId, depth: depth + 1,
                                 onBlock: onBlock, onChanged: onChanged)
                    .padding(.leading, 12)
                    .overlay(alignment: .leading) {
                        T.card2.frame(width: 2).padding(.vertical, 4)
                    }
            }
        }
        .padding(12)
        .background(depth == 0 ? T.card : T.card2.opacity(0.6))
        .clipShape(RoundedRectangle(cornerRadius: 12))
    }
}

/// Threads for one video (mirrors forum/video/:videoId route).
struct ForumVideoThreadsView: View {
    @EnvironmentObject var api: APIClient
    let videoId: String
    /// When true (player deep-link), pull the latest from YouTube on open —
    /// the Refresh button, automatically clicked.
    var autoRefresh = false

    @State private var feed: ForumFeedDto?
    @State private var videoTitle = ""
    @State private var refreshing = false
    /// Per-video view defaults to showing EVERYTHING (read included) — hiding
    /// read here is what made full threads lists vanish after "mark all read".
    @State private var unreadOnly = false
    @State private var sort = UserDefaults.standard.string(forKey: "forumVideoSort") ?? "active"

    let sorts = [("active", "Active"), ("new", "New"), ("top", "Top"), ("replies", "Most replies")]

    var body: some View {
        ScrollView {
            LazyVStack(spacing: 10) {
                if let f = feed {
                    HStack {
                        Text("\(f.items.count) thread\(f.items.count == 1 ? "" : "s") · \(f.videoTotalComments ?? f.items.count) comments total")
                            .font(.caption).foregroundStyle(T.sub)
                        Spacer()
                        Button(unreadOnly ? "Unread only ✓" : "Show all") {
                            H.select()
                            unreadOnly.toggle()
                            Task { await load() }
                        }
                        .font(.caption2).bold().foregroundStyle(T.accent)
                    }
                    .frame(maxWidth: .infinity, alignment: .leading)
                }
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 8) {
                        ForEach(sorts, id: \.0) { key, label in
                            Chip(label: label, active: sort == key) {
                                H.select()
                                sort = key
                                UserDefaults.standard.set(key, forKey: "forumVideoSort")
                                Task { await load() }
                            }
                        }
                    }
                }
                if let items = feed?.items, !items.isEmpty {
                    ForEach(items) { t in
                        ExpandableThreadCard(thread: t,
                                             onChanged: { Task { await load() } })
                    }
                } else if let f = feed {
                    // Truthful empty state: say WHY, with a way back.
                    VStack(spacing: 8) {
                        Image(systemName: "bubble.left.and.bubble.right")
                            .font(.largeTitle).foregroundStyle(T.faint)
                        Text(emptyTitle(f)).foregroundStyle(.white).bold()
                        Text(emptyDetail(f)).font(.caption).foregroundStyle(T.sub)
                            .multilineTextAlignment(.center)
                        if f.readHidden > 0, unreadOnly {
                            Button("Show read threads") {
                                unreadOnly = false
                                Task { await load() }
                            }
                            .font(.subheadline).bold().foregroundStyle(.white)
                            .padding(.horizontal, 20).padding(.vertical, 10)
                            .background(T.accent).clipShape(Capsule())
                        }
                    }
                    .frame(maxWidth: .infinity).padding(.top, 40)
                } else {
                    ProgressView().padding(.top, 40)
                }
                Color.clear.frame(height: 100)
            }
            .padding(16)
        }
        .background(T.bg)
        .navigationTitle("Video threads")
        .navigationBarTitleDisplayMode(.inline)
        .task {
            await load()
            if autoRefresh { await refreshComments() }
        }
        .navigationDestination(for: ForumThreadDto.self) { t in
            ThreadDetailView(threadId: t.id)
        }
        .navigationDestination(for: VideoRef.self) { r in
            VideoDetailView(videoId: r.id)
        }
        .navigationDestination(for: AuthorRef.self) { a in
            AuthorActivityView(author: a.name)
        }
        .toolbar {
            Button(refreshing ? "Refreshing…" : "Refresh") {
                Task { await refreshComments() }
            }
            .font(.caption).bold().foregroundStyle(T.accent)
            .disabled(refreshing)
            Button("Mark all read ✓") {
                H.tap()
                Task {
                    do {
                        try await api.markVideoThreadsRead(videoId: videoId)
                        ToastCenter.shared.showOK("All threads marked read.")
                        await load()
                    } catch {
                        ToastCenter.shared.showError("Couldn't update — \(error.localizedDescription)")
                    }
                }
            }
            .font(.caption).bold().foregroundStyle(T.accent)
        }
    }

    /// The auto-clicked Refresh: pulls the latest comments from YouTube,
    /// then reloads the thread list so new stuff shows immediately.
    private func refreshComments() async {
        await MainActor.run { refreshing = true }
        do {
            _ = try await api.refreshVideoComments(id: videoId)
            await load()
            ToastCenter.shared.showOK("Comments refreshed — latest from YouTube.")
        } catch {
            ToastCenter.shared.showError("Refresh failed — \(error.localizedDescription)")
        }
        await MainActor.run { refreshing = false }
    }

    private func load() async {
        do {
            let f = try await api.fetchForum(page: 1, pageSize: 50,
                                             hideRead: unreadOnly, sort: sort,
                                             videoId: videoId)
            await MainActor.run { feed = f }
        } catch {
            ToastCenter.shared.showError("Couldn't load threads — \(error.localizedDescription)")
        }
    }

    private func emptyTitle(_ f: ForumFeedDto) -> String {
        if f.videoTotalComments ?? 0 > 0, f.items.isEmpty {
            return "Threads are filtered out"
        }
        return "No threads for this video yet."
    }

    private func emptyDetail(_ f: ForumFeedDto) -> String {
        var parts: [String] = []
        if f.readHidden > 0 { parts.append("\(f.readHidden) marked read") }
        if f.blockedHidden > 0 { parts.append("\(f.blockedHidden) from blocked authors") }
        if let h = f.hiddenHidden, h > 0 { parts.append("\(h) hidden by you") }
        if parts.isEmpty {
            return "This video truly has no stored threads — hit Refresh to pull from YouTube."
        }
        return "This video has \(f.videoTotalComments ?? 0) comments, but: " + parts.joined(separator: " · ") + "."
    }
}
