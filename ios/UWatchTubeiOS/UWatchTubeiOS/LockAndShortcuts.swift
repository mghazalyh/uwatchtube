import Foundation
import LocalAuthentication
import SwiftUI

// MARK: - App lock: Face ID + PIN (item 39)

/// Optional privacy lock. Toggle in Settings; locks on launch and after
/// 60s in background. PIN lives in UserDefaults (personal device scope).
final class AppLock: ObservableObject {
    static let shared = AppLock()

    @Published var locked = false
    @Published var enabled: Bool {
        didSet { UserDefaults.standard.set(enabled, forKey: "lockEnabled") }
    }

    var pin: String {
        get { UserDefaults.standard.string(forKey: "lockPIN") ?? "" }
        set { UserDefaults.standard.set(newValue, forKey: "lockPIN") }
    }

    var hasPIN: Bool { pin.count >= 4 }
    private var backgroundedAt: Date?

    private init() {
        self.enabled = UserDefaults.standard.bool(forKey: "lockEnabled")
        self.locked = enabled // locked on launch when enabled
    }

    func wentBackground() {
        backgroundedAt = Date()
    }

    func cameForeground() {
        guard enabled else { return }
        if let at = backgroundedAt, Date().timeIntervalSince(at) > 60 {
            locked = true
        }
        backgroundedAt = nil
    }

    func unlock(with attempt: String) -> Bool {
        guard attempt == pin, hasPIN else {
            H.notify(.error)
            return false
        }
        H.notify(.success)
        locked = false
        return true
    }

    func unlockBiometric() {
        let ctx = LAContext()
        var err: NSError?
        guard ctx.canEvaluatePolicy(.deviceOwnerAuthenticationWithBiometrics, error: &err) else {
            ToastCenter.shared.showError("Biometrics unavailable — enter PIN.")
            return
        }
        ctx.evaluatePolicy(.deviceOwnerAuthenticationWithBiometrics,
                           localizedReason: "Unlock uWatchTube") { [weak self] ok, _ in
            Task { @MainActor in
                if ok {
                    H.notify(.success)
                    self?.locked = false
                } else {
                    H.notify(.error)
                }
            }
        }
    }
}

struct LockScreenView: View {
    @StateObject private var lock = AppLock.shared
    @State private var attempt = ""
    @State private var failed = false

    var body: some View {
        ZStack {
            T.bg.ignoresSafeArea()
            VStack(spacing: 24) {
                Image(systemName: "lock.fill")
                    .font(.system(size: 44)).foregroundStyle(T.accent)
                Text("uWatchTube is locked")
                    .font(.headline).foregroundStyle(.white)
                // PIN dots
                HStack(spacing: 12) {
                    ForEach(0..<6, id: \.self) { i in
                        Circle()
                            .fill(i < attempt.count ? T.accent : T.card2)
                            .frame(width: 14, height: 14)
                    }
                }
                // PIN pad (44px+ targets, item 10/42)
                VStack(spacing: 12) {
                    ForEach([["1", "2", "3"], ["4", "5", "6"], ["7", "8", "9"], ["", "0", "⌫"]], id: \.self) { row in
                        HStack(spacing: 16) {
                            ForEach(row, id: \.self) { key in
                                if key.isEmpty {
                                    Color.clear.frame(width: 72, height: 72)
                                } else {
                                    Button { press(key) } label: {
                                        Text(key).font(.title).foregroundStyle(.white)
                                            .frame(width: 72, height: 72)
                                            .background(T.card).clipShape(Circle())
                                    }
                                    .accessibilityLabel(key == "⌫" ? "Delete digit" : "Digit \(key)")
                                }
                            }
                        }
                    }
                }
                Button {
                    lock.unlockBiometric()
                } label: {
                    Label("Face ID", systemImage: "faceid")
                        .font(.headline).foregroundStyle(.white)
                        .padding(.horizontal, 28).padding(.vertical, 12)
                        .background(T.card2).clipShape(Capsule())
                }
                .accessibilityLabel("Unlock with Face ID")
            }
            .padding()
        }
        .preferredColorScheme(.dark)
    }

    private func press(_ key: String) {
        H.select()
        if key == "⌫" {
            if !attempt.isEmpty { attempt.removeLast() }
            return
        }
        guard attempt.count < 6 else { return }
        attempt += key
        if attempt.count >= 4, lock.hasPIN {
            if lock.unlock(with: attempt) {
                attempt = ""
            } else {
                failed = true
                attempt = ""
                ToastCenter.shared.showError("Wrong PIN — try again.")
            }
        }
    }
}

// MARK: - Quick actions (item 40, app-side only; widgets N/A — see report)

/// Static home-screen quick actions (defined in Info.plist). Delivered here.
final class QuickActions: ObservableObject {
    static let shared = QuickActions()
    @Published var pending: String?
}
