import SwiftUI

// MARK: - Channels manager (mirrors ChannelsPage)

struct ChannelsManagerView: View {
    @EnvironmentObject var api: APIClient
    @State private var channels: [ChannelDto] = []
    @State private var firstLoad = true
    @State private var error: String?
    @State private var newInput = ""
    @State private var downloadLatest = false
    @State private var showAdd = false
    @State private var busy: String?
    @State private var leaveTarget: ChannelDto?
    @State private var backfillTarget: ChannelDto?
    @State private var backfillCount = 5

    var body: some View {
        ScrollView {
            VStack(spacing: 10) {
                if firstLoad {
                    ForEach(0..<5, id: \.self) { _ in
                        RoundedRectangle(cornerRadius: T.cardRadius).fill(T.card)
                            .frame(height: 120).padding(.horizontal, 16)
                    }
                    .redacted(reason: .placeholder)
                } else if let error, channels.isEmpty {
                    VStack(spacing: 10) {
                        Text("Couldn't load channels.").foregroundStyle(.white).bold()
                        Text(error).font(.caption).foregroundStyle(T.sub)
                        Button("Retry") { Task { await load() } }
                            .font(.subheadline).bold().foregroundStyle(.white)
                            .padding(.horizontal, 20).padding(.vertical, 10)
                            .background(T.accent).clipShape(Capsule())
                    }
                    .frame(maxWidth: .infinity).padding(.top, 60)
                } else {
                    LazyVStack(spacing: 10) {
                        ForEach(channels) { c in
                            ChannelManageCard(channel: c, busy: busy == c.id,
                                              backfillCount: backfillTarget?.id == c.id ? backfillCount : nil,
                                              action: { handle($0, c) })
                        }
                    }
                    .padding(.horizontal, 16)
                }
                Color.clear.frame(height: 100)
            }
            .padding(.top, 8)
        }
        .background(T.bg)
        .navigationTitle("Channels")
        .navigationBarTitleDisplayMode(.inline)
        .toolbar {
            Button { showAdd = true } label: { Image(systemName: "plus") }
                .foregroundStyle(T.accent)
                .accessibilityLabel("Add channel")
        }
        .task { await load() }
        .refreshable { await load() }
        .alert("Add channel", isPresented: $showAdd) {
            TextField("Channel ID, @handle or URL", text: $newInput)
            Button("Add") { Task { await add() } }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text("Monitor uploads + live by default.")
        }
        .confirmationDialog("Leave this channel?", isPresented: Binding(
            get: { leaveTarget != nil },
            set: { if !$0 { leaveTarget = nil } }
        ), titleVisibility: .visible) {
            Button("Leave (keep media + videos)", role: .destructive) {
                if let c = leaveTarget { Task { await leave(c, media: false) } }
            }
            Button("Leave + delete media", role: .destructive) {
                if let c = leaveTarget { Task { await leave(c, media: true) } }
            }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text(leaveTarget.map { "Stop monitoring “\($0.name)”?" } ?? "")
        }
        .alert("Backfill how many?", isPresented: Binding(
            get: { backfillTarget != nil },
            set: { if !$0 { backfillTarget = nil } }
        )) {
            Button("-5") { backfillCount = max(1, backfillCount - 5) }
            Button("+5") { backfillCount = min(100, backfillCount + 5) }
            Button("Queue \(backfillCount)") {
                if let c = backfillTarget { Task { await backfill(c, count: backfillCount) } }
            }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text("Currently: \(backfillCount) latest videos.")
        }
    }

    enum Act { case toggle, uploads, live, scan, backfill, unsubscribe }

    private func add() async {
        let input = newInput.trimmingCharacters(in: .whitespaces)
        guard !input.isEmpty else { return }
        H.tap()
        do {
            try await api.createChannel(input: input, downloadLatest: downloadLatest)
            await MainActor.run { newInput = "" }
            ToastCenter.shared.showOK("Channel added — first scan queued.")
            await load()
        } catch {
            ToastCenter.shared.showError("Couldn't add — \(error.localizedDescription)")
        }
    }

    private func handle(_ act: Act, _ c: ChannelDto) {
        H.tap()
        switch act {
        case .backfill:
            backfillCount = 5
            backfillTarget = c
        case .unsubscribe:
            leaveTarget = c
        case .toggle:
            Task { await patch(c, ["isEnabled": !c.isEnabled], "Channel \(c.isEnabled ? "paused." : "resumed.")") }
        case .uploads:
            Task { await patch(c, ["monitorUploads": !c.monitorUploads], "Upload monitoring \(c.monitorUploads ? "off." : "on.")") }
        case .live:
            Task { await patch(c, ["monitorLive": !c.monitorLive], "Live monitoring \(c.monitorLive ? "off." : "on.")") }
        case .scan:
            Task {
                await MainActor.run { busy = c.id }
                do {
                    try await api.scanChannel(id: c.id)
                    ToastCenter.shared.showOK("Scan queued for \(c.name).")
                } catch {
                    ToastCenter.shared.showError("Couldn't queue — \(error.localizedDescription)")
                }
                await load()
                await MainActor.run { busy = nil }
            }
        }
    }

    /// Optimistic toggle flip with rollback (item 12/14).
    private func patch(_ c: ChannelDto, _ p: [String: Any], _ msg: String) async {
        await MainActor.run {
            if let i = channels.firstIndex(where: { $0.id == c.id }) {
                var m = channels[i]
                for (k, v) in p {
                    if let b = v as? Bool {
                        switch k {
                        case "isEnabled": m.isEnabled = b
                        case "monitorUploads": m.monitorUploads = b
                        case "monitorLive": m.monitorLive = b
                        default: break
                        }
                    }
                }
                channels[i] = m
            }
        }
        do {
            try await api.updateChannel(id: c.id, patch: p)
            ToastCenter.shared.show(msg)
        } catch {
            await load() // rollback via refetch
            ToastCenter.shared.showError("Couldn't update — \(error.localizedDescription)")
        }
    }

    private func backfill(_ c: ChannelDto, count: Int) async {
        await MainActor.run { busy = c.id; backfillTarget = nil }
        do {
            try await api.backfillChannel(id: c.id, count: count)
            ToastCenter.shared.showOK("Backfilling \(count) for \(c.name).")
        } catch {
            ToastCenter.shared.showError("Couldn't queue — \(error.localizedDescription)")
        }
        await load()
        await MainActor.run { busy = nil }
    }

    private func leave(_ c: ChannelDto, media: Bool) async {
        await MainActor.run { leaveTarget = nil; busy = c.id }
        do {
            try await api.deleteChannel(id: c.id, deleteMedia: media)
            ToastCenter.shared.showOK("Left \(c.name).")
        } catch {
            ToastCenter.shared.showError("Couldn't leave — \(error.localizedDescription)")
        }
        await load()
        await MainActor.run { busy = nil }
    }

    private func load() async {
        do {
            let list = try await api.fetchChannels()
            await MainActor.run { channels = list; firstLoad = false; error = nil }
        } catch {
            await MainActor.run {
                self.error = error.localizedDescription
                firstLoad = false
            }
        }
    }
}

struct ChannelManageCard: View {
    let channel: ChannelDto
    var busy = false
    var backfillCount: Int?
    var action: (ChannelsManagerView.Act) -> Void = { _ in }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 12) {
                Avatar(url: nil, name: channel.name, size: 46)
                VStack(alignment: .leading, spacing: 2) {
                    Text(channel.name).font(.subheadline).bold()
                        .foregroundStyle(.white).lineLimit(1)
                    Text("\(channel.downloadedCount) videos · \(channel.unwatchedCount) new")
                        .font(.caption).foregroundStyle(T.sub)
                }
                Spacer()
                if channel.isCurrentlyLive { LiveBadge() }
                else {
                    Circle()
                        .fill(channel.isEnabled ? T.ok : T.faint)
                        .frame(width: 9, height: 9)
                        .accessibilityLabel(channel.isEnabled ? "Enabled" : "Paused")
                }
            }
            // Monitor toggles mirror the channel state from the API (item 12).
            HStack(spacing: 8) {
                toggleChip("Uploads", on: channel.monitorUploads) { action(.uploads) }
                toggleChip("Live", on: channel.monitorLive) { action(.live) }
                toggleChip(channel.isEnabled ? "On" : "Paused", on: channel.isEnabled) { action(.toggle) }
            }
            HStack(spacing: 8) {
                miniBtn("Scan", icon: "arrow.clockwise") { action(.scan) }
                miniBtn(backfillCount.map { "+\($0)" } ?? "Backfill", icon: "arrow.down.circle") {
                    action(.backfill)
                }
                Spacer()
                Button("Leave") { action(.unsubscribe) }
                    .font(.caption).foregroundStyle(T.accent)
                    .accessibilityLabel("Leave \(channel.name)")
            }
            .opacity(busy ? 0.5 : 1)
            .disabled(busy)
        }
        .padding(14)
        .background(T.card)
        .clipShape(RoundedRectangle(cornerRadius: T.cardRadius))
    }

    private func toggleChip(_ label: String, on: Bool, _ act: @escaping () -> Void) -> some View {
        Button(action: act) {
            HStack(spacing: 4) {
                Circle().fill(on ? T.ok : T.faint).frame(width: 7, height: 7)
                Text(label).font(.caption).bold()
                    .foregroundStyle(on ? .white : T.sub)
            }
            .padding(.horizontal, 10).padding(.vertical, 7)
            .background(on ? T.card2 : Color.clear)
            .overlay(Capsule().stroke(on ? Color.clear : T.faint.opacity(0.5)))
            .clipShape(Capsule())
        }
        .buttonStyle(.plain)
        .accessibilityLabel("\(label) monitoring \(on ? "on" : "off")")
    }

    private func miniBtn(_ label: String, icon: String, _ act: @escaping () -> Void) -> some View {
        Button(action: act) {
            Label(label, systemImage: icon)
                .font(.caption).bold().foregroundStyle(.white)
                .padding(.horizontal, 12).padding(.vertical, 8)
                .background(T.card2).clipShape(Capsule())
        }
        .buttonStyle(.plain)
    }
}

// MARK: - Diagnostics (mirrors DiagnosticsPage)

// MARK: - Duplicates (mirrors DuplicatesPage)

struct DuplicatesView: View {
    @EnvironmentObject var api: APIClient
    @State private var audit: DuplicatesAuditDto?
    @State private var channels: [ChannelDto] = []
    @State private var channelId = ""
    @State private var minScore = 0.5
    /// Both copies watched = resolved; hidden until you ask for them.
    @State private var showWatched = false
    @State private var error: String?

    var body: some View {
        ScrollView {
            VStack(spacing: 10) {
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 8) {
                        Chip(label: "All channels", active: channelId.isEmpty) {
                            channelId = ""
                            Task { await load() }
                        }
                        ForEach(channels) { c in
                            Chip(label: c.name, active: channelId == c.id) {
                                channelId = c.id
                                Task { await load() }
                            }
                        }
                    }
                }
                HStack {
                    Text("Min score \(Int(minScore * 100))%").font(.caption).foregroundStyle(T.sub)
                    Spacer()
                    Stepper("", value: $minScore, in: 0.5...0.95, step: 0.05)
                        .labelsHidden()
                        .accessibilityLabel("Minimum similarity score")
                        .onChange(of: minScore) { Task { await load() } }
                }
                .padding(.horizontal, 4)
                Chip(label: showWatched ? "Showing watched ✓" : "Hide watched",
                     active: showWatched) {
                    H.select()
                    showWatched.toggle()
                    Task { await load() }
                }
                if let a = audit {
                    Text("Scanned \(a.scannedVideos) videos · threshold \(Int(a.duplicateThreshold * 100))%")
                        .font(.caption).foregroundStyle(T.sub)
                    if a.pairs.isEmpty {
                        Text("No duplicates found.").foregroundStyle(T.sub).padding(.top, 40)
                    }
                    ForEach(a.pairs) { p in
                        VStack(alignment: .leading, spacing: 6) {
                            HStack(spacing: 8) {
                                Text(p.state == "PossibleDuplicate" ? "POSSIBLE" : "DUPLICATE")
                                    .font(.caption2).bold().foregroundStyle(.white)
                                    .padding(.horizontal, 8).padding(.vertical, 4)
                                    .background(p.state == "PossibleDuplicate" ? Color.orange : T.accent)
                                    .clipShape(Capsule())
                                Text("\(Int(p.score * 100))% match")
                                    .font(.caption).bold().foregroundStyle(.white)
                                Spacer()
                            }
                            NavigationLink(destination: VideoDetailView(videoId: p.a.videoId)) {
                                HStack(spacing: 6) {
                                    Text(p.a.title).font(.subheadline).foregroundStyle(.white).lineLimit(2)
                                    if p.a.isCompleted {
                                        Text("Watched").font(.caption2).bold().foregroundStyle(T.ok)
                                    }
                                }
                            }
                            .buttonStyle(.plain)
                            NavigationLink(destination: VideoDetailView(videoId: p.b.videoId)) {
                                HStack(spacing: 6) {
                                    Text(p.b.title).font(.caption).foregroundStyle(T.sub).lineLimit(2)
                                    if p.b.isCompleted {
                                        Text("Watched").font(.caption2).bold().foregroundStyle(T.ok)
                                    }
                                }
                            }
                            .buttonStyle(.plain)
                        }
                        .padding(12)
                        .background(T.card)
                        .clipShape(RoundedRectangle(cornerRadius: 12))
                    }
                } else if let error {
                    VStack(spacing: 10) {
                        Text("Couldn't scan duplicates.").foregroundStyle(.white).bold()
                        Text(error).font(.caption).foregroundStyle(T.sub)
                        Button("Retry") { Task { await load() } }
                            .font(.subheadline).bold().foregroundStyle(.white)
                            .padding(.horizontal, 20).padding(.vertical, 10)
                            .background(T.accent).clipShape(Capsule())
                    }
                    .frame(maxWidth: .infinity).padding(.top, 40)
                } else {
                    ProgressView().padding(.top, 60)
                }
                Color.clear.frame(height: 100)
            }
            .padding(16)
        }
        .background(T.bg)
        .navigationTitle("Duplicates")
        .navigationBarTitleDisplayMode(.inline)
        .task {
            await load()
            if let list = try? await api.fetchChannels() {
                await MainActor.run { channels = list }
            }
        }
    }

    private func load() async {
        do {
            let res = try await api.fetchDuplicates(minScore: minScore,
                                                    channelId: channelId.isEmpty ? nil : channelId,
                                                    includeWatched: showWatched)
            await MainActor.run { audit = res; error = nil }
        } catch {
            await MainActor.run { self.error = error.localizedDescription }
        }
    }
}

// MARK: - Blocked authors (mirrors blocked-authors management)

struct BlockedAuthorsView: View {
    @EnvironmentObject var api: APIClient
    @State private var authors: [BlockedAuthorDto] = []
    @State private var name = ""
    @State private var error: String?
    @FocusState private var focused: Bool

    var body: some View {
        List {
            Section {
                HStack {
                    TextField("Author name to unblock", text: $name)
                        .focused($focused)
                        .submitLabel(.go)
                        .onSubmit { Task { await unblockByName() } }
                    Button("Unblock") { Task { await unblockByName() } }
                        .disabled(name.isEmpty)
                }
                // Inline Done: guaranteed dismissal path (item 2).
                if focused {
                    Button("Done") { focused = false }
                        .font(.caption).bold().foregroundStyle(T.accent)
                }
            }
            if let error {
                Section {
                    Text(error).font(.caption).foregroundStyle(T.accent)
                    Button("Retry") { Task { await load() } }
                }
            }
            Section("Blocked (\(authors.count))") {
                ForEach(authors) { a in
                    VStack(alignment: .leading, spacing: 2) {
                        Text(a.authorName).foregroundStyle(.white)
                        if let r = a.reason {
                            Text(r).font(.caption).foregroundStyle(T.sub)
                        }
                    }
                    .swipeActions {
                        Button("Unblock") {
                            H.tap()
                            Task { await unblock(a) }
                        }
                        .tint(T.accent)
                    }
                }
            }
        }
        .scrollContentBackground(.hidden)
        .background(T.bg)
        .navigationTitle("Blocked authors")
        .navigationBarTitleDisplayMode(.inline)
        .task { await load() }
        .refreshable { await load() }
        .toolbar {
            ToolbarItemGroup(placement: .keyboard) {
                Spacer()
                Button("Done") { focused = false }
            }
        }
    }

    private func unblockByName() async {
        let n = name.trimmingCharacters(in: .whitespaces)
        guard !n.isEmpty else { return }
        focused = false // Apply always blurs the keyboard (item 4).
        H.tap()
        do {
            try await api.unblockAuthorByName(n)
            await MainActor.run { name = "" }
            ToastCenter.shared.showOK("Unblocked \(n).")
            await load()
        } catch {
            ToastCenter.shared.showError("Couldn't unblock — \(error.localizedDescription)")
        }
    }

    private func unblock(_ a: BlockedAuthorDto) async {
        do {
            try await api.unblockAuthor(id: a.id)
            ToastCenter.shared.showOK("Unblocked \(a.authorName).", undo: {
                // Best-effort undo: re-block by name.
                Task { try? await APIClient.shared.blockAuthor(authorName: a.authorName) }
            })
            await load()
        } catch {
            ToastCenter.shared.showError("Couldn't unblock — \(error.localizedDescription)")
        }
    }

    private func load() async {
        do {
            let list = try await api.fetchBlockedAuthors()
            await MainActor.run { authors = list; error = nil }
        } catch {
            await MainActor.run { self.error = error.localizedDescription }
        }
    }
}

// MARK: - App debug log (copy/share the crash)

/// On-device diagnostics: what the app was doing before it died, with
/// Copy + Share so it can be sent for diagnosis. Survives kills/crashes
/// (synchronous file write on every event).
struct DebugLogView: View {
    @StateObject private var log = DiagLog.shared
    @State private var copied = false

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            VStack(alignment: .leading, spacing: 6) {
                Label("How to send a crash", systemImage: "bandage.fill")
                    .font(.headline).foregroundStyle(.white)
                Text("Use the app until it crashes, reopen it, come here, then Copy or Share the log below. The last lines show exactly what it was doing when it died.")
                    .font(.caption).foregroundStyle(T.sub)
            }
            .padding(14)
            .background(T.card)
            .clipShape(RoundedRectangle(cornerRadius: T.cardRadius))

            HStack(spacing: 10) {
                Button(copied ? "Copied ✓" : "Copy log") {
                    H.tap()
                    UIPasteboard.general.string = log.fullText
                    copied = true
                    ToastCenter.shared.showOK("Log copied — paste it to me.")
                }
                .font(.subheadline).bold().foregroundStyle(.white)
                .padding(.horizontal, 18).padding(.vertical, 10)
                .background(T.accent).clipShape(Capsule())
                ShareLink(item: log.fullText) {
                    Label("Share", systemImage: "square.and.arrow.up")
                        .font(.subheadline).bold().foregroundStyle(.white)
                        .padding(.horizontal, 18).padding(.vertical, 10)
                        .background(T.card2).clipShape(Capsule())
                }
                .accessibilityLabel("Share debug log")
                Spacer()
                Button("Clear") {
                    Task { @MainActor in log.clear() }
                }
                .font(.caption).foregroundStyle(T.sub)
            }

            ScrollView {
                Text(log.entries.joined(separator: "\n"))
                    .font(.system(.caption2, design: .monospaced))
                    .foregroundStyle(.white.opacity(0.85))
                    .textSelection(.enabled)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(10)
                    .background(Color.black.opacity(0.5))
                    .clipShape(RoundedRectangle(cornerRadius: 10))
            }
            Color.clear.frame(height: 90)
        }
        .padding(16)
        .background(T.bg)
        .navigationTitle("App debug log")
        .navigationBarTitleDisplayMode(.inline)
    }
}

// MARK: - Server settings editor (mirrors SettingsPage key/values)

struct ServerSettingsEditorView: View {
    @EnvironmentObject var api: APIClient
    @State private var values: [String: String] = [:]
    @State private var loaded = false
    @State private var error: String?
    @State private var saving = false
    @FocusState private var focused: Bool

    var body: some View {
        Form {
            if loaded {
                ForEach(values.keys.sorted(), id: \.self) { k in
                    HStack {
                        Text(k).font(.caption).foregroundStyle(T.sub)
                            .frame(width: 150, alignment: .leading)
                        TextField("value", text: Binding(
                            get: { values[k] ?? "" },
                            set: { values[k] = $0 }
                        ))
                        .focused($focused)
                        .multilineTextAlignment(.trailing)
                        .submitLabel(.done)
                        .onSubmit { focused = false }
                    }
                }
                Section {
                    Button(saving ? "Saving…" : "Save settings") {
                        Task { await save() }
                    }
                    .disabled(saving)
                    // Inline Done: guaranteed dismissal path (item 2).
                    if focused {
                        Button("Done editing") { focused = false }
                    }
                }
            } else if let error {
                Section {
                    Text(error).font(.caption).foregroundStyle(T.accent)
                    Button("Retry") { Task { await load() } }
                }
            } else {
                ProgressView()
                    .task { await load() }
            }
        }
        .scrollContentBackground(.hidden)
        .background(T.bg)
        .navigationTitle("Server settings")
        .navigationBarTitleDisplayMode(.inline)
        .toolbar {
            ToolbarItemGroup(placement: .keyboard) {
                Spacer()
                Button("Done") { focused = false }
            }
        }
    }

    private func save() async {
        focused = false // Save always blurs the keyboard (item 4).
        H.tap()
        await MainActor.run { saving = true }
        do {
            try await api.updateServerSettings(values)
            ToastCenter.shared.showOK("Server settings saved.")
        } catch {
            ToastCenter.shared.showError("Couldn't save — \(error.localizedDescription)")
        }
        await MainActor.run { saving = false }
    }

    private func load() async {
        do {
            let v = try await api.fetchServerSettings()
            await MainActor.run { values = v; loaded = true; error = nil }
        } catch {
            await MainActor.run { self.error = error.localizedDescription }
        }
    }
}

// MARK: - Diagnostics control center (fast/self-heal)
/// Version shown by the running app, read from the installed bundle. Never
/// hardcoded: Xcode's MARKETING_VERSION / CURRENT_PROJECT_VERSION land here.
enum AppInfo {
    static var versionDisplay: String {
        let short = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String
        let build = Bundle.main.object(forInfoDictionaryKey: "CFBundleVersion") as? String
        switch (short, build) {
        case let (s?, b?) where !s.isEmpty && !b.isEmpty: return "\(s) (\(b))"
        case let (s?, _) where !s.isEmpty: return s
        case let (_, b?) where !b.isEmpty: return "build \(b)"
        default: return "Unknown"
        }
    }
}

/// Diagnostics control center: independent, cached, observable sections.
/// Reads the backend's authoritative self-heal state; never mounts SMB.
@MainActor
final class DiagnosticsModel: ObservableObject {
    @Published var fast: FastDiagnosticsDto?
    @Published var storage: StorageDiagnosticsDto?
    @Published var alerts: DiagnosticsAlertsDto?
    @Published var recovery: RecoveryPageDto?
    @Published var jobs: DiagnosticsJobsSummaryDto?
    @Published var errors: [String: String] = [:]
    @Published var loading: Set<String> = []
    @Published var lastUpdated: Date?
    @Published var actionMessage: String?
    @Published var actionError: String?
    @Published var actionBusy = false
    @Published var audit: AuditStatusDto?
    @Published var auditJobId: String?
    @Published var verifyJob: JobLiteDto?
    @Published var verifyJobId: String?

    private var generation = 0
    private var pollTask: Task<Void, Never>?
    private var jobPollTask: Task<Void, Never>?
    private var started = false

    var storageState: String { storage?.storageState ?? fast?.storage?.state ?? "Unknown" }
    var isHealthy: Bool { storageState == "Healthy" }
    var isDegraded: Bool { storageState == "Degraded" }
    var isRecovering: Bool { ["Connecting", "Mounting", "Recovering", "MountMissing", "Unavailable"].contains(storageState) }
    var isVerified: Bool { storage?.storageVerified ?? fast?.storage?.verified ?? false }
    var backendOnline: Bool { fast?.backend?.databaseAvailable ?? (fast != nil) }
    var shouldPoll: Bool {
        !isHealthy || isDegraded || audit?.status == "Running" || audit?.status == "Queued"
            || verifyJob?.status == "Running" || verifyJob?.status == "Queued" || actionBusy
    }

    func start() {
        guard !started else { return }
        started = true
        Task { await refreshAll() }
        pollTask?.cancel()
        pollTask = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 5_000_000_000)
                guard let self, !Task.isCancelled else { return }
                if self.shouldPoll {
                    await self.refreshLight()
                } else {
                    try? await Task.sleep(nanoseconds: 20_000_000_000)
                }
            }
        }
    }

    func stop() {
        pollTask?.cancel(); pollTask = nil
        jobPollTask?.cancel(); jobPollTask = nil
        started = false
    }

    func refreshAll() async {
        generation += 1
        let g = generation
        async let a: Void = loadFast(g)
        async let b: Void = loadStorage(g)
        async let c: Void = loadAlerts(g)
        async let d: Void = loadRecovery(g)
        async let e: Void = loadJobs(g)
        _ = await (a, b, c, d, e)
    }

    func refreshLight() async {
        generation += 1
        let g = generation
        async let a: Void = loadFast(g)
        async let b: Void = loadStorage(g)
        async let c: Void = loadJobs(g)
        _ = await (a, b, c)
    }

    private static func message(_ error: Error) -> String {
        if let u = error as? URLError {
            switch u.code {
            case .timedOut: return "Request timed out"
            case .notConnectedToInternet, .networkConnectionLost: return "No network connection"
            case .cannotConnectToHost, .cannotFindHost, .dnsLookupFailed: return "Backend unreachable"
            default: break
            }
        }
        if error is DecodingError {
            return "Backend returned an unexpected response"
        }
        return error.localizedDescription
    }

    private func finish(_ key: String, _ g: Int, _ error: Error?) {
        guard g == generation else { return }
        if let error { errors[key] = Self.message(error) } else { errors[key] = nil; lastUpdated = Date() }
        loading.remove(key)
    }

    private func loadFast(_ g: Int) async {
        loading.insert("fast")
        do { let v = try await APIClient.shared.fetchFastDiagnostics(); guard g == generation else { return }; fast = v }
        catch { finish("fast", g, error); return }
        finish("fast", g, nil)
    }

    private func loadStorage(_ g: Int) async {
        loading.insert("storage")
        do { let v = try await APIClient.shared.fetchStorageDiagnostics(); guard g == generation else { return }; storage = v }
        catch { finish("storage", g, error); return }
        finish("storage", g, nil)
    }

    private func loadAlerts(_ g: Int) async {
        loading.insert("alerts")
        do { let v = try await APIClient.shared.fetchDiagnosticsAlerts(); guard g == generation else { return }; alerts = v }
        catch { finish("alerts", g, error); return }
        finish("alerts", g, nil)
    }

    private func loadRecovery(_ g: Int) async {
        loading.insert("recovery")
        do { let v = try await APIClient.shared.fetchRecoveryEvents(); guard g == generation else { return }; recovery = v }
        catch { finish("recovery", g, error); return }
        finish("recovery", g, nil)
    }

    private func loadJobs(_ g: Int) async {
        loading.insert("jobs")
        do { let v = try await APIClient.shared.fetchDiagnosticsJobs(); guard g == generation else { return }; jobs = v }
        catch { finish("jobs", g, error); return }
        finish("jobs", g, nil)
    }

    func recoverNow() async {
        await run("Recovery") {
            let r = try await APIClient.shared.recoverStorage()
            if r.alreadyHealthy == true { return "Storage is already healthy and verified." }
            if r.alreadyInProgress == true { return "Recovery is already in progress (state: \(r.state ?? "?"))" }
            if r.debounced == true { return "Recovery was requested moments ago; waiting for the supervisor." }
            return "Recovery requested. Watching supervisor state…"
        }
    }

    func runProbe() async {
        await run("Verification") {
            let r = try await APIClient.shared.probeStorage()
            if r.storageVerified == true {
                return "Verification passed · HTTP \(r.syntheticStreamStatus ?? 206) · \(r.syntheticStreamLatencyMs ?? 0) ms"
            }
            return "Verification failed: \(r.failureReason ?? r.detail ?? "unknown reason")"
        }
    }

    func verifyLibraryNow() async {
        await run("Verify library") {
            let r = try await APIClient.shared.enqueueVerifyLibrary()
            if let id = r.jobId {
                self.verifyJobId = id
                self.startJobPolling(id: id)
            }
            return r.jobId == nil ? "Verification already running." : "Library verification queued."
        }
    }

    func startAudit() async {
        await run("Storage audit") {
            let r = try await APIClient.shared.startStorageAudit()
            if let id = r.jobId {
                self.auditJobId = id
                if r.alreadyRunning != true { self.audit = nil }
                self.startAuditPolling(id: id)
            }
            return r.alreadyRunning == true ? "A storage audit is already running." : "Storage audit started."
        }
    }

    func testAlert() async {
        await run("Test alert") {
            let r = try await APIClient.shared.sendTestAlert()
            return r.delivered == true ? "Test alert delivered." : "Test alert failed: \(r.reason ?? "unknown")"
        }
    }

    private func run(_ label: String, _ body: @escaping () async throws -> String) async {
        await MainActor.run { self.actionBusy = true; self.actionMessage = nil; self.actionError = nil }
        do {
            let message = try await body()
            await MainActor.run { self.actionBusy = false; self.actionMessage = message }
            await refreshLight()
        } catch {
            await MainActor.run { self.actionBusy = false; self.actionError = "\(label): \(Self.message(error))" }
        }
    }

    private func startJobPolling(id: String) {
        jobPollTask?.cancel()
        jobPollTask = Task { [weak self] in
            for _ in 0..<90 {
                guard let self, !Task.isCancelled else { return }
                if let job = try? await APIClient.shared.fetchJob(id: id) {
                    await MainActor.run { self.verifyJob = job }
                    let s = job.status ?? ""
                    if ["Succeeded", "Failed", "Canceled", "Cancelled"].contains(s) { break }
                }
                try? await Task.sleep(nanoseconds: 2_000_000_000)
            }
            await self?.refreshLight()
        }
    }

    private func startAuditPolling(id: String) {
        jobPollTask?.cancel()
        jobPollTask = Task { [weak self] in
            for _ in 0..<300 {
                guard let self, !Task.isCancelled else { return }
                if let a = try? await APIClient.shared.fetchAuditStatus(jobId: id) {
                    await MainActor.run { self.audit = a }
                    let s = a.status ?? ""
                    if ["Succeeded", "Failed", "Canceled", "Cancelled"].contains(s) { break }
                }
                try? await Task.sleep(nanoseconds: 2_000_000_000)
            }
            await self?.refreshLight()
        }
    }
}

// MARK: - View

struct DiagnosticsView: View {
    @EnvironmentObject var api: APIClient
    @Environment(\.scenePhase) private var scenePhase
    @StateObject private var model = DiagnosticsModel()

    var body: some View {
        ScrollView {
            VStack(spacing: 12) {
                overview
                storageCard
                verificationCard
                libraryCard
                auditCard
                alertsCard
                recoveryCard
                jobsCard
                Color.clear.frame(height: 90)
            }
            .padding(16)
        }
        .background(T.bg)
        .navigationTitle("Diagnostics")
        .navigationBarTitleDisplayMode(.inline)
        .refreshable { await model.refreshAll() }
        .task { model.start() }
        .onDisappear { model.stop() }
        .onChange(of: scenePhase) { _, phase in
            if phase == .active { Task { await model.refreshAll() } }
            else if phase == .background { model.stop() }
        }
    }

    private var overview: some View {
        card("System overview", "waveform.path.ecg") {
            kv("Backend", model.backendOnline ? "Online" : "Unreachable", ok: model.backendOnline)
            kv("App version", AppInfo.versionDisplay, ok: true)
            if let backendVersion = model.fast?.backend?.version, !backendVersion.isEmpty {
                kv("Backend version", backendVersion, ok: true)
            }
            kv("Storage", display(model.storageState), ok: model.isHealthy)
            kv("Verification", model.isVerified ? "Verified" : (model.isDegraded ? "Failed" : "Pending"), ok: model.isVerified)
            kv("Downloads", (model.storage?.pausedStorageJobs ?? 0) > 0 ? "Paused (\(model.storage?.pausedStorageJobs ?? 0))" : "Running", ok: (model.storage?.pausedStorageJobs ?? 0) == 0)
            if let a = model.alerts {
                if a.alertChannelConfigured == false {
                    kv("Alerts", "Not configured", ok: false)
                } else if (a.activeIncidentCount ?? a.activeIncidents.count) > 0 {
                    kv("Alerts", "Active incident", ok: false)
                } else {
                    kv("Alerts", "Normal", ok: true)
                }
            }
            HStack {
                Text(model.lastUpdated.map { "Updated \($0.formatted(date: .omitted, time: .standard))" } ?? "Loading…")
                    .font(.caption2).foregroundStyle(T.faint)
                Spacer()
                if model.storage?.isStale == true || model.fast?.storage?.isStale == true {
                    Text("STALE").font(.caption2).bold().foregroundStyle(.orange)
                }
                if !model.loading.isEmpty {
                    ProgressView().controlSize(.mini)
                }
            }
        }
    }


    private var storageCard: some View {
        card("NAS & storage", "externaldrive.connected.to.line.below", errorKey: "storage") {
            kv("State", display(model.storageState), ok: model.isHealthy)
            if let reason = model.storage?.storageReason, reason != "available" {
                kv("Reason", reason, ok: false)
            }
            if let d = model.storage {
                kv("SMB mount", d.nasMountHealthy == true ? "Healthy" : "Not mounted", ok: d.nasMountHealthy == true)
                kv("Identity", d.nasIdentityVerified == true ? "Verified" : "Unverified", ok: d.nasIdentityVerified == true)
                kv("Sentinel", d.mediaRootSentinelOk == true ? "OK" : "Missing/mismatch", ok: d.mediaRootSentinelOk == true)
                if let src = d.mountSource { kv("Source", src, ok: true) }
                if let free = d.nasFreeDiskBytes { kv("NAS free", bytes(free), ok: true) }
                if let at = d.lastSuccessfulMountAt { kv("Last mount", pretty(at), ok: true) }
                if let next = d.nextMountRetryAt { kv("Next retry", pretty(next), ok: false) }
                if let err = d.lastMountError, !err.isEmpty { kv("Last error", err, ok: false) }
            }
            HStack(spacing: 10) {
                actionButton("Attempt recovery now", busy: model.actionBusy) { Task { await model.recoverNow() } }
                if !model.isHealthy {
                    actionButton("Run verification", busy: model.actionBusy) { Task { await model.runProbe() } }
                }
            }
        }
    }

    private var verificationCard: some View {
        card("Playback verification", "checkmark.seal") {
            if let d = model.storage {
                kv("Storage verified", d.storageVerified == true ? "Yes" : "No", ok: d.storageVerified == true)
                if let at = d.storageVerifiedAt { kv("Verified at", pretty(at), ok: true) }
                if let ok = d.lastSyntheticStreamOk {
                    kv("Synthetic stream", ok ? "Passed" : "Failed", ok: ok)
                }
                if let at = d.lastSyntheticStreamVerifiedAt { kv("Last test", pretty(at), ok: true) }
                if let err = d.lastSyntheticStreamError, !err.isEmpty { kv("Failure", err, ok: false) }
            } else {
                Text("No verification data yet.").font(.caption).foregroundStyle(T.sub)
            }
            actionButton("Run verification", busy: model.actionBusy) { Task { await model.runProbe() } }
        }
    }

    private var libraryCard: some View {
        card("Media library", "film.stack") {
            if let d = model.storage {
                kv("Downloaded records", "\(d.videosMarkedDownloaded ?? 0)", ok: true)
                kv("Available", "\(d.videosAvailable ?? 0)", ok: true)
                kv("Unavailable (storage)", "\(d.videosUnavailableDueToStorage ?? 0)", ok: (d.videosUnavailableDueToStorage ?? 0) == 0)
                if let m = d.videosWithMediaMissing {
                    kv("Genuinely missing", "\(m)", ok: m == 0)
                }
                kv("Stray local files", "\(d.strayLocalMediaFiles ?? 0)", ok: (d.strayLocalMediaFiles ?? 0) == 0)
            }
            if let j = model.verifyJob {
                jobRow(j, label: "Verify library")
            }
            actionButton("Verify library now", busy: model.actionBusy) { Task { await model.verifyLibraryNow() } }
        }
    }

    private var auditCard: some View {
        card("Full storage audit", "magnifyingglass.circle") {
            if let a = model.audit {
                kv("State", a.status ?? "?", ok: a.status == "Succeeded")
                if let p = a.progressText { kv("Progress", p, ok: true) }
                if let s = a.summary {
                    kv("Files scanned", "\(s.filesScanned ?? 0)", ok: true)
                    kv("Orphans", "\(s.orphanedMediaFiles ?? 0)", ok: (s.orphanedMediaFiles ?? 0) == 0)
                    kv("Missing", "\(s.missingReferencedMedia ?? 0)", ok: (s.missingReferencedMedia ?? 0) == 0)
                    kv("Invalid", "\(s.invalidOrIncompleteFiles ?? 0)", ok: (s.invalidOrIncompleteFiles ?? 0) == 0)
                }
                if let e = a.errorMessage, !e.isEmpty { kv("Error", e, ok: false) }
            } else if let j = model.jobs?.latestStorageAuditJob {
                jobRow(j, label: "Last audit")
            } else {
                Text("No audit has run yet. It scans the NAS in the background and never blocks this screen.")
                    .font(.caption).foregroundStyle(T.sub)
            }
            actionButton("Run full storage audit", busy: model.actionBusy) { Task { await model.startAudit() } }
        }
    }

    private var alertsCard: some View {
        card("Alerts & incidents", "bell.badge", errorKey: "alerts") {
            if let a = model.alerts {
                kv("Channel", a.alertChannelConfigured == true ? "Configured" : "Not configured", ok: a.alertChannelConfigured == true)
                kv("Active incidents", "\(a.activeIncidentCount ?? a.activeIncidents.count)", ok: (a.activeIncidentCount ?? a.activeIncidents.count) == 0)
                if let at = a.lastDeliveryAttemptAt {
                    kv("Last delivery", "\(pretty(at)) · \(a.lastDeliverySucceeded == true ? "ok" : "failed")", ok: a.lastDeliverySucceeded == true)
                }
                if let reason = a.lastDeliveryFailureReason, !reason.isEmpty { kv("Failure", reason, ok: false) }
                ForEach(a.activeIncidents) { inc in
                    kv("Incident", "\(inc.incidentId ?? "?") · \(inc.severity ?? "")", ok: false)
                }
            }
            actionButton("Send test alert", busy: model.actionBusy) { Task { await model.testAlert() } }
        }
    }

    private var recoveryCard: some View {
        card("Recovery history", "clock.arrow.circlepath", errorKey: "recovery") {
            if let items = model.recovery?.items, !items.isEmpty {
                ForEach(Array(items.prefix(12))) { e in
                    VStack(alignment: .leading, spacing: 2) {
                        HStack {
                            Text(pretty(e.timestamp ?? "")).font(.caption2).foregroundStyle(T.faint)
                            Spacer()
                            Text((e.severity ?? "").uppercased()).font(.caption2).bold()
                                .foregroundStyle(e.severity == "error" ? T.accent : T.sub)
                        }
                        Text(e.summary ?? e.category ?? "").font(.caption).foregroundStyle(.white).lineLimit(3)
                    }
                    .padding(.vertical, 4)
                }
            } else {
                Text("No recovery events recorded.").font(.caption).foregroundStyle(T.sub)
            }
        }
    }

    private var jobsCard: some View {
        card("Background jobs", "gearshape.2", errorKey: "jobs") {
            if let j = model.jobs {
                kv("Queued · Running", "\(j.queuedJobs) · \(j.runningJobs)", ok: true)
                kv("Waiting for storage", "\(j.pausedStorageJobs)", ok: j.pausedStorageJobs == 0)
                kv("Failed · Completed", "\(j.failedJobs) · \(j.completedJobs)", ok: j.failedJobs == 0)
                if let v = j.latestVerifyLibraryJob { jobRow(v, label: "Verify library") }
                if let a = j.latestStorageAuditJob { jobRow(a, label: "Storage audit") }
            }
            NavigationLink(destination: JobsView()) {
                Label("Open full Jobs", systemImage: "chevron.right")
                    .font(.caption).foregroundStyle(T.accent)
            }
        }
    }

    // MARK: components

    private func card<C: View>(_ title: String, _ icon: String, errorKey: String? = nil, @ViewBuilder content: () -> C) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            Label(title, systemImage: icon).font(.subheadline).bold().foregroundStyle(.white)
            content()
            if let key = errorKey, let err = model.errors[key] {
                HStack {
                    Text(err).font(.caption).foregroundStyle(T.accent)
                    Spacer()
                    Button("Retry") { Task { await model.refreshAll() } }.font(.caption).bold()
                }
            }
            if let msg = model.actionMessage {
                Text(msg).font(.caption2).foregroundStyle(T.sub)
            }
            if let err = model.actionError {
                Text(err).font(.caption2).foregroundStyle(T.accent)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(14)
        .background(T.card)
        .clipShape(RoundedRectangle(cornerRadius: T.cardRadius))
    }

    private func kv(_ label: String, _ value: String, ok: Bool) -> some View {
        HStack(alignment: .top, spacing: 8) {
            Circle().fill(ok ? T.ok : T.accent).frame(width: 8, height: 8).padding(.top, 5)
            Text(label).font(.caption).foregroundStyle(T.sub).frame(width: 130, alignment: .leading)
            Text(value).font(.caption).foregroundStyle(.white).frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    private func actionButton(_ title: String, busy: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(title).font(.caption).bold().foregroundStyle(.white)
                .frame(maxWidth: .infinity).padding(.vertical, 10)
                .background(busy ? T.card2 : T.accent)
                .clipShape(RoundedRectangle(cornerRadius: 10))
        }
        .disabled(busy)
    }

    private func jobRow(_ j: JobLiteDto, label: String) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            Text("\(label): \(j.status ?? "?")").font(.caption).foregroundStyle(.white)
            if let t = j.progressText, !t.isEmpty { Text(t).font(.caption2).foregroundStyle(T.sub) }
            if let e = j.errorMessage, !e.isEmpty { Text(e).font(.caption2).foregroundStyle(T.accent) }
        }
    }

    private func display(_ state: String) -> String {
        switch state {
        case "Healthy": return "Healthy"
        case "Degraded": return "Degraded — verification failed"
        case "MountMissing": return "NAS disconnected"
        case "Connecting", "Mounting", "Recovering": return "Reconnecting…"
        case "IdentityMismatch": return "Wrong storage mounted"
        case "InsufficientSpace": return "NAS space insufficient"
        case "Unknown": return "Unknown"
        default: return state
        }
    }

    private func pretty(_ iso: String) -> String {
        guard !iso.isEmpty else { return "—" }
        let f = ISO8601DateFormatter()
        guard let d = f.date(from: iso) ?? {
            let f2 = ISO8601DateFormatter(); f2.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
            return f2.date(from: iso)
        }() else { return iso }
        return d.formatted(date: .abbreviated, time: .shortened)
    }

    private func bytes(_ n: Int64) -> String {
        ByteCountFormatter.string(fromByteCount: n, countStyle: .file)
    }
}
