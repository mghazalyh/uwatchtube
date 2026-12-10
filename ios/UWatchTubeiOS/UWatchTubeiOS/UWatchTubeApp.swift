import AVFoundation
import SwiftUI
import UIKit

final class AppDelegate: NSObject, UIApplicationDelegate {
    func application(_ application: UIApplication,
                     didFinishLaunchingWithOptions launchOptions: [UIApplication.LaunchOptionsKey: Any]? = nil) -> Bool {
        if let item = launchOptions?[.shortcutItem] as? UIApplicationShortcutItem {
            QuickActions.shared.pending = item.type
        }
        return true
    }

    func application(_ application: UIApplication,
                     performActionFor shortcutItem: UIApplicationShortcutItem,
                     completionHandler: @escaping (Bool) -> Void) {
        QuickActions.shared.pending = shortcutItem.type
        completionHandler(true)
    }
}

@main
struct UWatchTubeApp: App {
    @UIApplicationDelegateAdaptor(AppDelegate.self) var delegate
    @StateObject private var api = APIClient.shared
    @StateObject private var player = PlayerManager.shared
    @StateObject private var lock = AppLock.shared
    @StateObject private var qa = QuickActions.shared
    @Environment(\.scenePhase) private var phase

    init() {
        // Background audio must be configured at launch, before any playback.
        PlayerManager.shared.configureAudioSession()
        // Start the diagnostics log (installs the crash hook, records launch).
        _ = DiagLog.shared
        // Bounded shared URL cache (thumbnails/artwork): never balloon mid-video.
        URLCache.shared = URLCache(memoryCapacity: 20 * 1024 * 1024,
                                    diskCapacity: 100 * 1024 * 1024,
                                    diskPath: "uwatchtube")
        let tab = UITabBar.appearance()
        tab.barTintColor = UIColor(red: 0.06, green: 0.06, blue: 0.09, alpha: 1)
        tab.isTranslucent = false
        let nav = UINavigationBar.appearance()
        nav.barTintColor = UIColor(red: 0.043, green: 0.043, blue: 0.063, alpha: 1)
        nav.titleTextAttributes = [.foregroundColor: UIColor.white]
        nav.largeTitleTextAttributes = [.foregroundColor: UIColor.white]
    }

    var body: some Scene {
        WindowGroup {
            ContentView()
                .environmentObject(api)
                .environmentObject(player)
                .preferredColorScheme(.dark)
                .tint(T.accent)
                .onChange(of: phase) { _, newPhase in
                    switch newPhase {
                    case .background: lock.wentBackground()
                    case .active: lock.cameForeground()
                    default: break
                    }
                }
        }
    }
}

struct ContentView: View {
    @EnvironmentObject var api: APIClient
    @EnvironmentObject var player: PlayerManager
    @Environment(\.scenePhase) private var scenePhase
    @StateObject private var lock = AppLock.shared
    @StateObject private var qa = QuickActions.shared
    @StateObject private var router = VideoCommentsRouter.shared
    @State private var tab = 0
    /// Settings navigation path, used by the Playlists quick action so it can
    /// push the same PlaylistsView that now lives inside Settings.
    @State private var settingsPath = NavigationPath()
    /// Reco visibility: hidden ONLY when the server explicitly reports
    /// enabled=false; a status fetch failure keeps the existing state.
    @State private var recoEnabled = true

    var body: some View {
        ZStack(alignment: .bottom) {
            TabView(selection: $tab) {
                NavigationStack { LibraryView() }
                    .tabItem { Label("Library", systemImage: "play.rectangle.fill") }
                    .tag(0)
                if recoEnabled {
                    NavigationStack { RecoView() }
                        .tabItem { Label("Reco", systemImage: "sparkles") }
                        .tag(1)
                }
                NavigationStack { ForumView() }
                    .tabItem { Label("Forum", systemImage: "bubble.left.and.bubble.right.fill") }
                    .tag(2)
                NavigationStack { JobsView() }
                    .tabItem { Label("Jobs", systemImage: "checklist") }
                    .tag(3)
                NavigationStack(path: $settingsPath) { SettingsView() }
                    .tabItem { Label("Settings", systemImage: "gearshape.fill") }
                    .tag(4)
            }
            .task {
                await api.ensureResolved()
                await refreshRecoVisibility()
                // Diagnostic hook: `-diagPlay <videoGuid>` plays one video
                // headlessly so playback failures can be reproduced from the
                // command line (devicectl process launch ... -diagPlay <id>).
                let args = ProcessInfo.processInfo.arguments
                if let i = args.firstIndex(of: "-diagSpeed"), i + 1 < args.count,
                   let v = Double(args[i + 1]) {
                    player.setSpeed(v)
                }
                if let i = args.firstIndex(of: "-diagPlay"), i + 1 < args.count {
                    if let d = try? await api.fetchVideo(id: args[i + 1]) {
                        player.play(d.video, startAt: d.progress?.positionSeconds ?? d.video.watchPosition, segments: d.segments)
                    }
                }
            }
            .onChange(of: scenePhase) { _, newPhase in
                if newPhase == .active { Task { await refreshRecoVisibility() } }
            }
            // Player "View comments": jump to the Forum tab; ForumView itself
            // consumes the pending id and pushes the video's thread page.
            .onReceive(router.$pendingVideoId) { id in
                if id != nil { tab = recoEnabled ? 2 : 1 }
            }
            .onReceive(qa.$pending) { pending in
                guard let pending else { return }
                H.tap()
                switch pending {
                case "resume":
                    tab = 0
                    NotificationCenter.default.post(name: .showResume, object: nil)
                case "unread":
                    tab = recoEnabled ? 2 : 1
                case "playlists":
                    // Playlists moved into Settings; open Settings and push the
                    // real Playlists screen so the shortcut keeps its meaning.
                    tab = 4
                    settingsPath = NavigationPath()
                    settingsPath.append(SettingsRoute.playlists)
                default:
                    break
                }
                qa.pending = nil
            }
            if player.currentVideo != nil {
                MiniPlayerBar()
                    .padding(.horizontal, 12)
                    .padding(.bottom, 86)
            }
            VStack {
                ToastHost()
                Spacer()
            }
            .padding(.top, 8)
            if lock.locked {
                LockScreenView()
                    .ignoresSafeArea()
                    .transition(.opacity)
            }
        }
        .safeAreaInset(edge: .top) { OfflineBanner() }
        .background(T.bg.ignoresSafeArea())
    }

    /// Fetch Reco status; hide the tab only on an explicit enabled=false.
    /// If the tile is hidden while selected, fall back to Library.
    private func refreshRecoVisibility() async {
        guard let status = try? await APIClient.shared.fetchRecoStatus() else { return }
        await MainActor.run {
            recoEnabled = status.enabled
            if !status.enabled && tab == 1 { tab = 0 }
        }
    }
}

extension Notification.Name {
    static let showResume = Notification.Name("ShowResume")
}
