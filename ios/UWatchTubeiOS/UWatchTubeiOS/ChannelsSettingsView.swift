import SwiftUI

enum SettingsRoute: Hashable {
    case playlists
}

struct SettingsView: View {
    @EnvironmentObject var api: APIClient
    @StateObject private var lock = AppLock.shared
    @State private var primary = ""
    @State private var fallback = ""
    @State private var status = ""
    @State private var ok: Bool?
    @State private var dash: DashboardDto?
    @State private var testing = false
    @State private var showPin = false
    @State private var pin1 = ""
    @State private var pin2 = ""
    @FocusState private var focusedField: Field?

    enum Field: Hashable { case primary, fallback }

    var body: some View {
        ScrollView {
            VStack(spacing: 16) {
                Text("Settings")
                    .font(.system(size: 28, weight: .black)).foregroundStyle(.white)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(.horizontal, 16).padding(.top, 8)

                // Server card: tunnel primary, LAN fallback
                VStack(alignment: .leading, spacing: 12) {
                    HStack {
                        Label("Media server", systemImage: "server.rack")
                            .font(.headline).foregroundStyle(.white)
                        Spacer()
                        HStack(spacing: 6) {
                            Circle()
                                .fill(ok == true ? T.ok : ok == false ? T.accent : T.faint)
                                .frame(width: 9, height: 9)
                            Text(api.activeLabel).font(.caption2).bold().foregroundStyle(T.sub)
                        }
                    }
                    labeledField("Primary (tunnel)", text: $primary,
                                 placeholder: "https://your-share.share.zrok.io",
                                 field: .primary, next: .fallback)
                    labeledField("Fallback (home LAN)", text: $fallback,
                                 placeholder: "http://192.0.2.10:8080",
                                 field: .fallback, next: nil)
                    Toggle(isOn: Binding(
                        get: { api.autoFallback },
                        set: { api.autoFallback = $0 }
                    )) {
                        Text("Auto-fallback to LAN if tunnel is down")
                            .font(.caption).foregroundStyle(T.sub)
                    }
                    .tint(T.accent)
                    HStack(spacing: 10) {
                        Button {
                            saveAndTest()
                        } label: {
                            Label(testing ? "Testing…" : "Save & connect",
                                  systemImage: "bolt.fill")
                            .font(.headline).foregroundStyle(.white)
                            .frame(maxWidth: .infinity).padding(.vertical, 13)
                            .background(
                                LinearGradient(colors: [T.accent, T.accent2],
                                               startPoint: .leading, endPoint: .trailing)
                            )
                            .clipShape(RoundedRectangle(cornerRadius: 14))
                        }
                        .disabled(testing)
                        .accessibilityLabel("Save server URLs and test connection")
                    }
                    // Inline Done: guaranteed dismissal path (item 2).
                    if focusedField != nil {
                        Button("Done editing") { focusedField = nil }
                            .font(.caption).bold().foregroundStyle(T.accent)
                    }
                    if !status.isEmpty {
                        Text(status).font(.caption).foregroundStyle(ok == true ? T.ok : T.accent)
                    }
                }
                .padding(16)
                .background(T.card)
                .clipShape(RoundedRectangle(cornerRadius: T.cardRadius))
                .padding(.horizontal, 16)

                // Stats bento
                if let d = dash {
                    LazyVGrid(columns: [GridItem(.flexible()), GridItem(.flexible())], spacing: 10) {
                        statTile("\(d.unwatchedVideos)", "Unwatched", "play.fill", T.accent)
                        statTile("\(d.downloadedVideos)", "Downloaded", "arrow.down.circle.fill", T.ok)
                        statTile("\(d.enabledChannels)/\(d.totalChannels)", "Channels", "tv.fill", T.accent2)
                        statTile("\(d.activeDownloads + d.activeLiveRecordings)", "Active jobs", "gearshape.2.fill", .orange)
                    }
                    .padding(.horizontal, 16)
                }

                // Manage links (rest of the frontend)
                VStack(spacing: 0) {
                    navRowValue("Playlists", "music.note.list", SettingsRoute.playlists)
                    Divider().background(T.card2).padding(.leading, 46)
                    navRow("Channels", "tv.fill", ChannelsManagerView())
                    Divider().background(T.card2).padding(.leading, 46)
                    navRow("Diagnostics", "stethoscope", DiagnosticsView())
                    Divider().background(T.card2).padding(.leading, 46)
                    navRow("Duplicates", "doc.on.doc.fill", DuplicatesView())
                    Divider().background(T.card2).padding(.leading, 46)
                    navRow("Blocked authors", "nosign", BlockedAuthorsView())
                    Divider().background(T.card2).padding(.leading, 46)
                    navRow("Server settings", "slider.horizontal.3", ServerSettingsEditorView())
                    Divider().background(T.card2).padding(.leading, 46)
                    navRow("App debug log", "bandage.fill", DebugLogView())
                }
                .background(T.card)
                .clipShape(RoundedRectangle(cornerRadius: T.cardRadius))
                .padding(.horizontal, 16)

                VStack(alignment: .leading, spacing: 8) {
                    Label("Background audio", systemImage: "headphones")
                        .font(.headline).foregroundStyle(.white)
                    Text("Built for listening: playback session + background mode + lock-screen controls. Play, switch apps, lock the phone — it keeps going, just like Spotify.")
                        .font(.caption).foregroundStyle(T.sub)
                }
                .padding(16)
                .background(T.card)
                .clipShape(RoundedRectangle(cornerRadius: T.cardRadius))
                .padding(.horizontal, 16)

                // Privacy lock (item 39).
                VStack(alignment: .leading, spacing: 10) {
                    HStack {
                        Label("Privacy lock", systemImage: "lock.fill")
                            .font(.headline).foregroundStyle(.white)
                        Spacer()
                        Toggle("", isOn: Binding(
                            get: { lock.enabled },
                            set: { v in
                                if v, !lock.hasPIN {
                                    showPin = true
                                } else {
                                    lock.enabled = v
                                    if !v { lock.locked = false }
                                }
                            }
                        ))
                        .labelsHidden()
                        .tint(T.accent)
                    }
                    Text(lock.enabled
                         ? "Locked on launch + after 60s away. Face ID or PIN to open."
                         : "Require Face ID or a PIN to open the app.")
                        .font(.caption).foregroundStyle(T.sub)
                    if lock.enabled {
                        Button(lock.hasPIN ? "Change PIN" : "Set PIN") { showPin = true }
                            .font(.caption).bold().foregroundStyle(T.accent)
                    }
                }
                .padding(16)
                .background(T.card)
                .clipShape(RoundedRectangle(cornerRadius: T.cardRadius))
                .padding(.horizontal, 16)

                Text("uWatchTube iOS · v1.1 · bundle app.date2513.meerkat9435")
                    .font(.caption2).foregroundStyle(T.faint)
                    .padding(.bottom, 100)
            }
        }
        .background(T.bg)
        .onAppear {
            primary = api.primaryBase
            fallback = api.fallbackBase
        }
        .navigationDestination(for: AuthorRef.self) { a in
            AuthorActivityView(author: a.name)
        }
        .navigationDestination(for: SettingsRoute.self) { route in
            switch route {
            case .playlists: PlaylistsView()
            }
        }
        .alert("Set app PIN", isPresented: $showPin) {
            TextField("4–6 digit PIN", text: $pin1)
                .keyboardType(.numberPad)
            TextField("Repeat PIN", text: $pin2)
                .keyboardType(.numberPad)
            Button("Save") { savePin() }
            Button("Cancel", role: .cancel) { pin1 = ""; pin2 = "" }
        } message: {
            Text("Used when Face ID isn't available.")
        }
    }

    private func savePin() {
        let a = pin1.trimmingCharacters(in: .whitespaces)
        let b = pin2.trimmingCharacters(in: .whitespaces)
        defer { pin1 = ""; pin2 = "" }
        guard a.count >= 4, a == b, a.allSatisfy(\.isNumber) else {
            ToastCenter.shared.showError("PINs must match, 4+ digits.")
            return
        }
        lock.pin = a
        lock.enabled = true
        ToastCenter.shared.showOK("Privacy lock on.")
    }

    private func clean(_ s: String) -> String {
        let t = s.trimmingCharacters(in: .whitespacesAndNewlines)
        return t.isEmpty ? s : t
    }

    private func labeledField(_ label: String, text: Binding<String>,
                              placeholder: String, field: Field, next: Field?) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(label).font(.caption2).bold().foregroundStyle(T.faint)
            TextField(placeholder, text: text)
                .textInputAutocapitalization(.never)
                .autocorrectionDisabled()
                .keyboardType(.URL) // URLs, not sentences (item 1).
                .textContentType(.URL)
                .focused($focusedField, equals: field)
                .submitLabel(next == nil ? .done : .next)
                .onSubmit {
                    if let next { focusedField = next }
                    else { saveAndTest() } // Go submits (item 3).
                }
                .foregroundStyle(.white)
                .padding(12)
                .background(T.card2)
                .clipShape(RoundedRectangle(cornerRadius: 12))
        }
    }

    private func saveAndTest() {
        focusedField = nil // Save always blurs the keyboard (item 4).
        H.tap()
        api.primaryBase = clean(primary)
        api.fallbackBase = clean(fallback)
        Task { await test() }
    }

    private func navRow<D: View>(_ title: String, _ icon: String, _ dest: D) -> some View {
        NavigationLink(destination: dest) {
            navRowLabel(title, icon)
        }
        .buttonStyle(.plain)
    }

    private func navRowValue<D: Hashable>(_ title: String, _ icon: String, _ value: D) -> some View {
        NavigationLink(value: value) {
            navRowLabel(title, icon)
        }
        .buttonStyle(.plain)
    }

    private func navRowLabel(_ title: String, _ icon: String) -> some View {
        HStack(spacing: 12) {
            Image(systemName: icon)
                .foregroundStyle(.white).font(.subheadline)
                .frame(width: 30, height: 30)
                .background(T.card2).clipShape(Circle())
            Text(title).font(.subheadline).foregroundStyle(.white)
            Spacer()
            Image(systemName: "chevron.right").font(.caption).foregroundStyle(T.faint)
        }
        .padding(.horizontal, 14).padding(.vertical, 10)
    }

    private func statTile(_ value: String, _ label: String, _ icon: String, _ color: Color) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Image(systemName: icon).foregroundStyle(color).font(.title3)
            Text(value).font(.title2).bold().foregroundStyle(.white)
            Text(label).font(.caption).foregroundStyle(T.sub)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(14)
        .background(T.card)
        .clipShape(RoundedRectangle(cornerRadius: T.cardRadius))
    }

    private func test() async {
        await MainActor.run { testing = true; status = ""; ok = nil }
        await api.ensureResolved()
        do {
            let healthy = try await api.fetchHealth()
            let d = try? await api.fetchDashboard()
            await MainActor.run {
                ok = healthy
                status = healthy
                    ? "Connected via \(api.activeLabel)."
                    : "Neither tunnel nor LAN answered. Check Wi-Fi / zrok / server on :8080."
                dash = d
                testing = false
            }
        } catch {
            await MainActor.run {
                ok = false
                status = "No connection — tunnel down and LAN unreachable."
                testing = false
            }
        }
    }
}
