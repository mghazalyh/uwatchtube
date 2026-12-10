import Foundation
import Network
import SwiftUI
import UIKit

// MARK: - Toast + Undo (items 13/14/15/31)

/// Visible feedback for every mutation, with Undo where reversible.
final class ToastCenter: ObservableObject {
    static let shared = ToastCenter()

    struct Toast: Identifiable {
        let id = UUID()
        let message: String
        let undo: (() -> Void)?
    }

    @Published var current: Toast?

    private var work: DispatchWorkItem?

    /// Show a message; `tone` drives haptics. Never silent: errors included.
    func show(_ message: String, tone: UINotificationFeedbackGenerator.FeedbackType? = nil,
              undo: (() -> Void)? = nil) {
        if let tone { H.notify(tone) }
        work?.cancel()
        current = Toast(message: message, undo: undo)
        let w = DispatchWorkItem { [weak self] in
            Task { @MainActor in self?.current = nil }
        }
        work = w
        DispatchQueue.main.asyncAfter(deadline: .now() + 4, execute: w)
    }

    func showError(_ message: String) { show(message, tone: .error) }
    func showOK(_ message: String, undo: (() -> Void)? = nil) {
        show(message, tone: .success, undo: undo)
    }

    func dismiss() {
        work?.cancel()
        current = nil
    }
}

struct ToastHost: View {
    @StateObject private var toast = ToastCenter.shared

    var body: some View {
        if let t = toast.current {
            HStack(spacing: 10) {
                Text(t.message).font(.subheadline).foregroundStyle(.white).lineLimit(2)
                Spacer()
                if t.undo != nil {
                    Button("Undo") {
                        H.tap()
                        t.undo?()
                        toast.dismiss()
                    }
                    .font(.subheadline).bold().foregroundStyle(T.accent)
                }
            }
            .padding(.horizontal, 16).padding(.vertical, 12)
            .background(.ultraThinMaterial)
            .background(Color.black.opacity(0.85))
            .clipShape(RoundedRectangle(cornerRadius: 14))
            .shadow(radius: 10)
            .padding(.horizontal, 16)
            .transition(.move(edge: .bottom).combined(with: .opacity))
            .onTapGesture { toast.dismiss() }
        }
    }
}

// MARK: - Haptics (item 30)

enum H {
    static func tap(_ style: UIImpactFeedbackGenerator.FeedbackStyle = .medium) {
        UIImpactFeedbackGenerator(style: style).impactOccurred()
    }
    static func notify(_ type: UINotificationFeedbackGenerator.FeedbackType) {
        UINotificationFeedbackGenerator().notificationOccurred(type)
    }
    static func select() { UISelectionFeedbackGenerator().selectionChanged() }
}

// MARK: - Offline banner + mutation outbox (item 35)

/// Reachability. Banner reads this; mutations queue when offline.
final class OfflineMonitor: ObservableObject {
    static let shared = OfflineMonitor()
    @Published var online = true

    private let mon = NWPathMonitor()

    private init() {
        mon.pathUpdateHandler = { [weak self] path in
            Task { @MainActor in
                let was = self?.online ?? true
                self?.online = path.status == .satisfied
                if let self, !was, self.online {
                    await Outbox.shared.flush()
                }
            }
        }
        mon.start(queue: .global(qos: .background))
    }
}

struct OfflineBanner: View {
    @StateObject private var net = OfflineMonitor.shared

    var body: some View {
        if !net.online {
            HStack(spacing: 8) {
                Image(systemName: "wifi.slash").font(.caption).bold()
                Text("Offline — actions will queue and sync on reconnect.")
                    .font(.caption).bold()
            }
            .foregroundStyle(.white)
            .frame(maxWidth: .infinity)
            .padding(.vertical, 8)
            .background(Color.orange)
        }
    }
}

/// Deep-link router: player "View comments" drops a video id here;
/// ContentView switches to the Forum tab, ForumView pushes that video's
/// thread page (which auto-pulls the latest from YouTube). Shared published
/// state survives tab laziness (a Notification could be missed by a view
/// that doesn't exist yet).
final class VideoCommentsRouter: ObservableObject {
    static let shared = VideoCommentsRouter()
    @Published var pendingVideoId: String?
}

// MARK: - In-app diagnostics log (copy/share the crash)

/// Ring buffer + crash-surviving file for everything interesting the app
/// does (playback lifecycle, boost, network failovers, mutation errors).
/// Synchronous file write on every append, so a kill/crash keeps the tail
/// intact — open Settings → App debug log → Copy/Share it to me.
/// NEVER call from the audio tap (real-time thread); mirror there with plog.
final class DiagLog: ObservableObject {
    static let shared = DiagLog()
    static let maxEntries = 300

    @Published private(set) var entries: [String] = []

    private let fileURL: URL = {
        let dir = FileManager.default.urls(for: .applicationSupportDirectory,
                                            in: .userDomainMask).first!
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir.appendingPathComponent("diag.log")
    }()

    private init() {
        if let text = try? String(contentsOf: fileURL, encoding: .utf8) {
            let all: [String] = text.components(separatedBy: "\n").filter { !$0.isEmpty }
            entries = Array(all.suffix(max(0, Self.maxEntries)))
        }
        installExceptionHook()
        let v = Bundle.main.infoDictionary
        append("app", "launch v\(v?["CFBundleShortVersionString"] ?? "?")(\(v?["CFBundleVersion"] ?? "?")) iOS \(UIDevice.current.systemVersion) \(UIDevice.current.modelName)")
        append("app", SessionRestore.shared.crashedLastTime
               ? "last session was PLAYING when it ended (crash/kill likely)"
               : "last session ended cleanly")
    }

    /// Synchronous: safe to call from the uncaught-exception handler.
    func append(_ tag: String, _ message: String) {
        let ts = ISO8601DateFormatter().string(from: Date())
        let line = "\(ts) [\(tag)] \(message)"
        entries.append(line)
        if entries.count > Self.maxEntries {
            entries.removeFirst(entries.count - Self.maxEntries)
        }
        persist()
        Task { @MainActor in objectWillChange.send() }
    }

    private func persist() {
        try? entries.joined(separator: "\n").write(to: fileURL, atomically: true, encoding: .utf8)
    }

    var fullText: String { entries.joined(separator: "\n") }

    @MainActor
    func clear() {
        entries = []
        persist()
    }

    private func installExceptionHook() {
        NSSetUncaughtExceptionHandler { ex in
            let stack = ex.callStackSymbols.prefix(12).joined(separator: " | ")
            DiagLog.shared.append("CRASH", "NSException \(ex.name.rawValue): \(ex.reason ?? "?") :: \(stack)")
        }
    }
}

/// One-line app event → diagnostics file (+ os_log mirror happens at call sites via plog).
func DLog(_ tag: String, _ message: String) {
    DiagLog.shared.append(tag, message)
}

private extension UIDevice {
    var modelName: String {
        var s = utsname()
        uname(&s)
        return withUnsafePointer(to: &s.machine) {
            $0.withMemoryRebound(to: CChar.self, capacity: 1) { String(validatingUTF8: $0) } ?? "iOS"
        }
    }
}

/// Single source of truth for follows (item: one layout/behavior for every
/// comment + reply). Optimistic flip, rollback, toast + undo.
final class FriendsStore: ObservableObject {
    static let shared = FriendsStore()

    @Published private(set) var names: Set<String> = []

    func isFriend(_ name: String) -> Bool { names.contains(name) }

    @MainActor
    func refresh() async {
        if let list = try? await APIClient.shared.fetchFriends() {
            names = Set(list.map(\.authorName))
        }
    }

    func toggle(_ name: String) async {
        let was = await MainActor.run { () -> Bool in
            let w = names.contains(name)
            if w { names.remove(name) } else { names.insert(name) }
            return w
        }
        H.tap()
        do {
            if was {
                if let f = try await APIClient.shared.fetchFriends()
                    .first(where: { $0.authorName == name }) {
                    try await APIClient.shared.removeFriend(id: f.id)
                }
                ToastCenter.shared.show("Unfollowed \(name).", undo: {
                    Task { await self.toggle(name) }
                })
            } else {
                try await APIClient.shared.addFriend(authorName: name)
                ToastCenter.shared.showOK("Following \(name).")
            }
        } catch {
            await MainActor.run {
                if was { names.insert(name) } else { names.remove(name) }
            }
            ToastCenter.shared.showError("Couldn't update — \(error.localizedDescription)")
        }
    }
}

/// Durable outbox for mutations made offline (progress, read-state, watched).
/// Stringly-typed rows in UserDefaults; flushed FIFO on reconnect/launch.
final class Outbox {
    static let shared = Outbox()
    private let key = "outboxV1"
    private var rows: [[String]] = [] // [kind, a, b, c]

    private init() {
        rows = (UserDefaults.standard.array(forKey: key) as? [[String]]) ?? []
        Task { await flush() }
    }

    var pending: Int { rows.count }

    func enqueue(kind: String, a: String, b: String = "", c: String = "") {
        rows.append([kind, a, b, c])
        persist()
        ToastCenter.shared.show("Queued — will sync when online.")
    }

    func flush() async {
        guard OfflineMonitor.shared.online, !rows.isEmpty else { return }
        let api = APIClient.shared
        var kept: [[String]] = []
        var done = 0
        for r in rows {
            do {
                switch r[0] {
                case "progress":
                    await api.putProgressRaw(id: r[1], position: Double(r[2]) ?? 0,
                                             duration: Double(r[3]) ?? 0)
                    done += 1
                case "markRead":
                    try await api.markThreadRead(id: r[1]); done += 1
                case "markUnread":
                    try await api.markThreadUnread(id: r[1]); done += 1
                case "markWatched":
                    try await api.markWatched(id: r[1]); done += 1
                case "markUnwatched":
                    try await api.markUnwatched(id: r[1]); done += 1
                default:
                    break // unknown kinds are dropped
                }
            } catch {
                kept.append(r)
            }
        }
        rows = kept
        persist()
        if done > 0 {
            await MainActor.run {
                ToastCenter.shared.showOK("Synced \(done) queued action\(done == 1 ? "" : "s").")
            }
        }
    }

    private func persist() {
        UserDefaults.standard.set(rows, forKey: key)
    }
}
