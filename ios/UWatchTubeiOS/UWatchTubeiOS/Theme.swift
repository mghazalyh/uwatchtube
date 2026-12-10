import SwiftUI
import UIKit

/// Slick dark design system (YouTube/Spotify/Tidal vibes). Zero dependencies.
enum T {
    static let bg = Color(red: 0.043, green: 0.043, blue: 0.063)          // near-black violet
    static let card = Color(red: 0.098, green: 0.098, blue: 0.133)        // raised surface
    static let card2 = Color(red: 0.137, green: 0.137, blue: 0.180)       // pressed / inset
    static let accent = Color(red: 1.0, green: 0.12, blue: 0.243)         // hot red-pink
    static let accent2 = Color(red: 0.545, green: 0.31, blue: 1.0)        // violet for gradients
    static let text = Color.white
    static let sub = Color.white.opacity(0.6)
    static let faint = Color.white.opacity(0.38)
    static let live = Color(red: 1.0, green: 0.23, blue: 0.23)
    static let ok = Color(red: 0.2, green: 0.9, blue: 0.45)
    static let cardRadius: CGFloat = 16
}

// MARK: - Formatters

func formatViews(_ n: Int?) -> String {
    guard let n, n > 0 else { return "0 views" }
    let v = Double(n)
    switch v {
    case 1_000_000...: return String(format: "%.1fM views", v / 1_000_000)
    case 1_000...: return String(format: "%.1fK views", v / 1_000)
    default: return "\(n) views"
    }
}

func timeAgo(_ iso: String?) -> String {
    guard let iso, !iso.isEmpty, let d = parseISO(iso) else { return "" }
    let s = Int(Date().timeIntervalSince(d))
    if s < 60 { return "just now" }
    if s < 3600 { return "\(s / 60)m ago" }
    if s < 86400 { return "\(s / 3600)h ago" }
    if s < 86400 * 30 { return "\(s / 86400)d ago" }
    if s < 86400 * 365 { return "\(s / (86400 * 30))mo ago" }
    return "\(s / (86400 * 365))y ago"
}

/// Parses every ISO-8601 shape our API emits: with/without fractional
/// seconds, "Z" or numeric offsets, and bare timestamps. Without the
/// fractional step, rows sourced from FetchedAt/UpdatedAt rendered BLANK ages.
private func parseISO(_ iso: String) -> Date? {
    let plain = ISO8601DateFormatter()
    if let d = plain.date(from: iso) { return d }
    let fractional = ISO8601DateFormatter()
    fractional.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
    if let d = fractional.date(from: iso) { return d }
    return SelfLoose.date(iso)
}

private enum SelfLoose {
    private static let formats = [
        "yyyy-MM-dd'T'HH:mm:ss.SSSSSSSXXXXX",
        "yyyy-MM-dd'T'HH:mm:ss.SSSXXXXX",
        "yyyy-MM-dd'T'HH:mm:ssXXXXX",
        "yyyy-MM-dd'T'HH:mm:ss.SSSSSSS",
        "yyyy-MM-dd'T'HH:mm:ss",
    ]
    static func date(_ iso: String) -> Date? {
        for fmt in formats {
            let f = DateFormatter()
            f.locale = Locale(identifier: "en_US_POSIX")
            f.timeZone = TimeZone(secondsFromGMT: 0)
            f.dateFormat = fmt
            if let d = f.date(from: iso) { return d }
        }
        return nil
    }
}

// MARK: - Motion (item 41)

/// Animates unless the user asked for reduced motion.
func smartAnimate(_ reduceMotion: Bool, _ action: @escaping () -> Void) {
    if reduceMotion { action() } else { withAnimation { action() } }
}

// MARK: - Filter panel (DisclosureGroup so content taps can never collapse it)

/// Collapse is owned ONLY by the label button. Tapping chips, toggles or
/// steppers inside can never dismiss the panel — the exact bug class where a
/// filter tap collapsed the whole section before Apply.
struct FilterDisclosureStyle: DisclosureGroupStyle {
    func makeBody(configuration: Configuration) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            Button {
                configuration.isExpanded.toggle()
            } label: {
                configuration.label
            }
            .buttonStyle(.plain)
            if configuration.isExpanded {
                configuration.content
            }
        }
    }
}

// MARK: - Cached thumbnail (no flicker while scrolling)

final class ThumbCache {
    static let shared: NSCache<NSString, UIImage> = {
        // Bounded: thumbnails must never grow into a jetsam kill mid-video.
        let c = NSCache<NSString, UIImage>()
        c.countLimit = 200
        c.totalCostLimit = 50 * 1024 * 1024
        return c
    }()
}

struct Thumb: View {
    let url: URL?
    /// Second chance when the primary 404s (e.g. local thumb missing →
    /// YouTube CDN). This is what keeps thumbnail-less videos good-looking.
    var fallback: URL?
    var aspect: CGFloat = 16 / 9
    var radius: CGFloat = T.cardRadius

    @State private var img: UIImage?

    var body: some View {
        ZStack {
            RoundedRectangle(cornerRadius: radius).fill(T.card2)
            if let img {
                Image(uiImage: img).resizable().aspectRatio(contentMode: .fill)
                    .clipShape(RoundedRectangle(cornerRadius: radius))
            } else {
                Image(systemName: "play.rectangle.fill")
                    .font(.largeTitle).foregroundStyle(T.faint)
            }
        }
        .aspectRatio(aspect, contentMode: .fit)
        .task(id: url?.absoluteString) { await load() }
    }

    private func load() async {
        guard let url else { return }
        let key = url.absoluteString as NSString
        if let hit = ThumbCache.shared.object(forKey: key) {
            await MainActor.run { img = hit }
            return
        }
        if let ui = await fetch(url) {
            ThumbCache.shared.setObject(ui, forKey: key,
                cost: Int(ui.size.width * ui.size.height * 4))
            await MainActor.run { img = ui }
            return
        }
        // Primary failed: try the fallback before giving up.
        if let fallback, fallback != url, let ui = await fetch(fallback) {
            await MainActor.run { img = ui }
        }
    }

    private func fetch(_ url: URL) async -> UIImage? {
        guard let (data, resp) = try? await URLSession.shared.data(from: url),
              (resp as? HTTPURLResponse)?.statusCode ?? 500 < 400,
              let ui = UIImage(data: data) else { return nil }
        return ui
    }
}

/// Duration badge, e.g. "12:34"
struct DurationBadge: View {
    let seconds: Double?
    var body: some View {
        if let seconds, seconds > 0 {
            Text(formatDuration(seconds))
                .font(.caption2).bold().foregroundStyle(.white)
                .padding(.horizontal, 6).padding(.vertical, 3)
                .background(.black.opacity(0.75))
                .clipShape(RoundedRectangle(cornerRadius: 6))
        }
    }
}

/// Red YouTube-style progress under a thumbnail
struct WatchBar: View {
    let pct: Double
    var body: some View {
        if pct > 0.01 {
            GeometryReader { g in
                ZStack(alignment: .leading) {
                    T.card2
                    T.accent.frame(width: g.size.width * min(max(pct, 0), 1))
                }
            }
            .frame(height: 3)
            .clipShape(Capsule())
        }
    }
}

/// Filter pill (YouTube chips)
struct Chip: View {
    let label: String
    let active: Bool
    let action: () -> Void
    var body: some View {
        Button(action: action) {
            Text(label).font(.subheadline).bold(active)
                .foregroundStyle(active ? .white : T.sub)
                .padding(.horizontal, 14).padding(.vertical, 8)
                .background(active ? T.accent : T.card)
                .clipShape(Capsule())
        }
    }
}

/// LIVE badge
struct LiveBadge: View {
    var body: some View {
        HStack(spacing: 4) {
            Circle().fill(.white).frame(width: 6, height: 6)
            Text("LIVE").font(.caption2).bold()
        }
        .foregroundStyle(.white)
        .padding(.horizontal, 8).padding(.vertical, 4)
        .background(T.live)
        .clipShape(Capsule())
    }
}

/// Channel avatar: thumbnail or initial
struct Avatar: View {
    let url: URL?
    let name: String
    var size: CGFloat = 40
    var body: some View {
        ZStack {
            LinearGradient(colors: [T.accent, T.accent2], startPoint: .topLeading, endPoint: .bottomTrailing)
            if let url {
                Thumb(url: url, aspect: 1, radius: size / 2)
                    .frame(width: size, height: size)
            } else {
                Text(String(name.prefix(1)).uppercased())
                    .font(.headline).bold().foregroundStyle(.white)
            }
        }
        .frame(width: size, height: size)
        .clipShape(Circle())
    }
}
