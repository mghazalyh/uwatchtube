import SwiftUI

/// Every per-video action the web VideoCard offers (play, download,
/// watch-toggle, save/remove playlist, delete) — shared by Library feed,
/// resume rail and playlist detail, exposed through BOTH long-press
/// (contextMenu) and swipe actions.
struct VideoActions {
    var play: (VideoDto) -> Void = { _ in }
    var toggleWatched: (VideoDto) -> Void = { _ in }
    var download: (VideoDto) -> Void = { _ in }
    var saveToPlaylist: (VideoDto) -> Void = { _ in }
    /// Non-nil only inside a playlist (remove-from-playlist action).
    var removeFromPlaylist: ((VideoDto) -> Void)?
    var delete: (VideoDto) -> Void = { _ in }
}

/// Long-press menu content. Attach with `.contextMenu { VideoCardMenu(...) }`.
struct VideoCardMenu: View {
    let video: VideoDto
    let actions: VideoActions

    var body: some View {
        Button {
            actions.play(video)
        } label: {
            Label("Play", systemImage: "play.fill")
        }
        Button {
            actions.toggleWatched(video)
        } label: {
            Label(video.isCompleted ? "Mark as unwatched" : "Mark as watched",
                  systemImage: video.isCompleted ? "circle" : "checkmark.circle.fill")
        }
        if video.downloadState != "Downloaded" {
            Button {
                actions.download(video)
            } label: {
                Label("Download", systemImage: "arrow.down.circle")
            }
        }
        Button {
            actions.saveToPlaylist(video)
        } label: {
            Label("Save to playlist…", systemImage: "plus")
        }
        if let remove = actions.removeFromPlaylist {
            Button(role: .destructive) {
                remove(video)
            } label: {
                Label("Remove from playlist", systemImage: "minus.circle")
            }
        }
        Button(role: .destructive) {
            actions.delete(video)
        } label: {
            Label("Delete…", systemImage: "trash")
        }
    }
}
