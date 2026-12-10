import AVFoundation
import AudioToolbox
import MediaPlayer
import UIKit
import os

private let plog = Logger(subsystem: "app.date2513.meerkat9435", category: "player")

extension Notification.Name {
    /// Posted on pause / item end: lists merge progress without a refetch.
    /// userInfo: id, position, duration, completed.
    static let progressSaved = Notification.Name("ProgressSaved")
    /// Posted when a video record is deleted: lists drop the row.
    static let videoRemoved = Notification.Name("VideoRemoved")
}

/// Up-next queue for backlog autoplay (video after video). The list comes
/// from wherever playback started (Library feed, resume rail, playlist).
/// Session temp memory only: Apply/load snapshots replace it, and each
/// snapshot is tagged with its owner so browsing around never clobbers an
/// unrelated run (e.g. Library must not steal a playlist's queue).
final class PlayQueue: ObservableObject {
    static let shared = PlayQueue()

    @Published var autoplay: Bool {
        didSet { UserDefaults.standard.set(autoplay, forKey: "autoplay") }
    }

    private(set) var items: [VideoDto] = []
    private(set) var index: Int?
    private(set) var owner: String?
    private(set) var label: String = ""
    /// Ids known-completed AFTER the snapshot (finished mid-session, marked
    /// watched anywhere). The queue holds structs, so without this it replays
    /// videos you just finished. Session temp memory, like the queue itself.
    private var completedIds: Set<String> = []
    private var progressObs: NSObjectProtocol?

    /// True when this id finished after the snapshot (or was marked watched).
    func isKnownCompleted(_ id: String) -> Bool { completedIds.contains(id) }

    private init() {
        self.autoplay = UserDefaults.standard.object(forKey: "autoplay") as? Bool ?? true
        // Learn completions + fresh positions live, so autoplay never replays
        // a just-finished video and always resumes the latest spot.
        progressObs = NotificationCenter.default.addObserver(
            forName: .progressSaved, object: nil, queue: .main) { [weak self] n in
            guard let self,
                  let id = n.userInfo?["id"] as? String,
                  let i = self.items.firstIndex(where: { $0.id == id }) else { return }
            if let pos = n.userInfo?["position"] as? Double,
               let dur = n.userInfo?["duration"] as? Double {
                self.items[i].watchPosition = pos
                self.items[i].watchPercentage = dur > 0 ? min(max(pos / dur, 0), 1) : 0
                self.items[i].durationSeconds = dur > 0 ? dur : self.items[i].durationSeconds
            }
            if let done = n.userInfo?["completed"] as? Bool, done {
                self.items[i].isCompleted = true
                self.completedIds.insert(id)
            } else if let done = n.userInfo?["completed"] as? Bool, !done {
                self.items[i].isCompleted = false
                self.completedIds.remove(id)
            }
        }
    }

    /// Replace the queue (starting playback from a list).
    func set(_ items: [VideoDto], startingAt id: String, owner: String? = nil, label: String = "") {
        self.items = items
        self.index = items.firstIndex(where: { $0.id == id })
        if let owner { self.owner = owner }
        if !label.isEmpty { self.label = label }
    }

    /// Snapshot the Apply list as the temp playlist (replaces any prior
    /// Library snapshot, never a foreign run). Called on every Library load.
    func snapshotLibrary(_ items: [VideoDto], label: String) {
        if let owner, !owner.hasPrefix("library") { return }
        let currentId = index.flatMap { $0 < self.items.count ? self.items[$0].id : nil }
        self.items = items
        self.owner = "library"
        self.label = label
        if let currentId {
            self.index = items.firstIndex(where: { $0.id == currentId })
        } else {
            self.index = nil
        }
    }

    /// Keep the current list, just move the pointer (e.g. detail Play).
    /// Returns false when the video isn't queued (caller should seed single).
    @discardableResult
    func move(to id: String) -> Bool {
        if let i = items.firstIndex(where: { $0.id == id }) {
            index = i
            return true
        }
        items = []
        index = nil
        return false
    }

    /// Next unfinished AND playable video after the given one, if any.
    /// Unplayable items (not downloaded, no live capture) can never produce
    /// audio, so the queue walks straight past them instead of jamming.
    /// Consults live completions too: struct snapshots go stale the moment
    /// you finish something mid-session.
    func nextUnwatched(after id: String) -> VideoDto? {
        guard let i = items.firstIndex(where: { $0.id == id }) else { return nil }
        return items[(i + 1)...].first(where: {
            !$0.isCompleted && !completedIds.contains($0.id) && isPlayableVideo($0)
        })
    }

    func upNextTitle(after id: String?) -> String? {
        guard let id, let n = nextUnwatched(after: id) else { return nil }
        return n.title
    }
}

/// Owns the single AVPlayer for the whole app so audio keeps playing when you
/// leave the player screen, switch tabs, or switch to other apps / lock screen.
///
/// Background-audio recipe (all required, all present):
/// 1. Info.plist UIBackgroundModes = ["audio"]
/// 2. AVAudioSession category .playback, activated before any playback
/// 3. AVPlayer held strongly in this singleton (not in a View)
/// 4. Video rendered with AVPlayerLayer (NOT SwiftUI VideoPlayer / AVPlayerViewController,
///    which pauses playback when the app resigns active)
/// 5. MPNowPlayingInfoCenter + MPRemoteCommandCenter for lock screen / Control Center
/// 6. Auto-recovery: interruptions, stalls, item errors, foreground re-sync
final class PlayerManager: ObservableObject {
    static let shared = PlayerManager()

    @Published var player: AVPlayer?
    @Published var currentVideo: VideoDto?
    @Published var isPlaying = false
    /// Playback speed multiplier (1x / 1.5x / 2x / 3x), remembered across videos.
    @Published var speed: Double = 1.0
    static let speedOptions: [Double] = [1, 1.5, 2, 3]
    /// Display-only next video (server-discovered) for the Up-next line when
    /// the queue itself has nothing after the current one. Refreshed on every
    /// new video; the end-of-item path still re-discovers live.
    @Published var upNextPreview: VideoDto?
    /// Ad segments for the playing video (auto-skip). Set directly when the
    /// detail is in hand, otherwise fetched once in the background.
    private var currentSegments: [SegmentDto] = []
    private var currentSegmentsVideoId: String?
    private var lastSkipPos = 0.0
    private var skippedToastIds: Set<String> = []
    private var skipTimer: Timer?

    /// Intent state: true from play() until pause() / item end. Auto-recovery
    /// only acts when this is true, so we never restart something you stopped.
    private var shouldBePlaying = false
    private var resumeAfterInterruption = false
    private var currentURL: URL?
    /// Stream bases for the current video, in try order (tunnel first).
    private var streamURLs: [URL] = []
    private var streamURLIndex = 0

    private var progressTimer: Timer?
    private var observers: [NSObjectProtocol] = []
    private var tcObs: NSKeyValueObservation?
    private var rateObs: NSKeyValueObservation?
    /// Consecutive failures of the same stream URL (poison-item detector).
    private var failCount = 0
    private var failURL: URL?
    private var lastSent = Date.distantPast

    // MARK: - Per-video audio boost (gain for soft videos)

    /// Off by default; remembered per video id so the next video in autoplay
    /// always starts unboosted (no loud blasts).
    @Published var boostOn = false
    @Published var boostLevel: Float = 1.5
    private var rememberedGains: [String: Float] = [:]
    private let gainLock = NSLock()
    private var _gain: Float = 1.0
    private var mixStatusObs: NSKeyValueObservation?
    private var diagStatusObs: NSKeyValueObservation?

    private func currentGain() -> Float {
        gainLock.lock()
        defer { gainLock.unlock() }
        return _gain
    }

    private func setGain(_ g: Float) {
        gainLock.lock()
        _gain = g
        gainLock.unlock()
    }

    /// C audio tap: multiplies samples by the current gain (clamped).
    /// Runs on the audio thread — touches nothing but the locked gain.
    /// NOTE: storage comes from tapInit below. Without it, GetStorage returns
    /// garbage and the first processed buffer crashes the app — that was the
    /// boost-on crash: init was nil.
    private static let tapInit: @convention(c) (
        MTAudioProcessingTap, UnsafeMutableRawPointer?,
        UnsafeMutablePointer<UnsafeMutableRawPointer?>
    ) -> Void = { _, client, storageOut in
        storageOut.pointee = client
    }

    private static let tapProcess: @convention(c) (
        MTAudioProcessingTap, CMItemCount, MTAudioProcessingTapFlags,
        UnsafeMutablePointer<AudioBufferList>, UnsafeMutablePointer<CMItemCount>,
        UnsafeMutablePointer<MTAudioProcessingTapFlags>
    ) -> Void = { tap, numberFrames, _, ioData, numberFramesOut, flagsOut in
        var outFlags = MTAudioProcessingTapFlags(0)
        var outRange = CMTimeRange.zero
        var outFrames: CMItemCount = 0
        MTAudioProcessingTapGetSourceAudio(tap, numberFrames, ioData, &outFlags, &outRange, &outFrames)
        let manager = Unmanaged<PlayerManager>
            .fromOpaque(MTAudioProcessingTapGetStorage(tap)).takeUnretainedValue()
        let gain = manager.currentGain()
            if gain != 1.0 {
                let abl = UnsafeMutableAudioBufferListPointer(ioData)
                for buf in abl {
                    guard let data = buf.mData, buf.mDataByteSize > 0 else { continue }
                    // Cap iterations: corrupt sizes must hang neither the
                    // audio thread nor the app.
                    let n = min(Int(buf.mDataByteSize) / MemoryLayout<Float32>.size, 1 << 20)
                    guard n > 0 else { continue }
                    let p = data.bindMemory(to: Float32.self, capacity: n)
                    for i in 0..<n {
                        let v = p[i] * gain
                        p[i] = min(1.0, max(-1.0, v))
                    }
                }
            }
        numberFramesOut.pointee = outFrames
        flagsOut.pointee = outFlags
    }

    /// (Re)applies the tap mix for the current boost state. Safe to call
    /// any time; no-ops when the item isn't ready yet (status observer retries).
    /// Returns true when a mix is attached (or already correct).
    @discardableResult
    private func applyMix() -> Bool {
        guard let item = player?.currentItem else { return false }
        guard boostOn, boostLevel > 1.0 else {
            item.audioMix = nil
            return true
        }
        if let track = item.tracks.first(where: { $0.assetTrack?.mediaType == .audio })?.assetTrack {
            attachMix(track: track, to: item)
            return true
        }
        // Tracks not exposed yet (item still loading): resolve via the asset
        // asynchronously, then attach if this is still the current item.
        Task { [weak self, weak item] in
            guard let self, let item else { return }
            guard let asset = self.player?.currentItem?.asset else { return }
            guard let track = try? await asset.loadTracks(withMediaType: .audio).first else {
                await MainActor.run {
                    if self.boostOn {
                        ToastCenter.shared.showError("Boost: no audio track found on this video.")
                    }
                }
                return
            }
            await MainActor.run {
                guard self.player?.currentItem === item, self.boostOn else { return }
                self.attachMix(track: track, to: item)
                ToastCenter.shared.show("Boost on — this video only.")
            }
        }
        return true
    }

    private func attachMix(track: AVAssetTrack, to item: AVPlayerItem) {
        let params = AVMutableAudioMixInputParameters(track: track)
        params.audioTapProcessor = makeTap()
        guard params.audioTapProcessor != nil else {
            plog.error("boost tap creation failed")
            DLog("boost", "tap creation failed")
            ToastCenter.shared.showError("Boost: audio tap failed on this video.")
            return
        }
        let mix = AVMutableAudioMix()
        mix.inputParameters = [params]
        item.audioMix = mix
        plog.info("boost mix attached")
        DLog("boost", "mix attached")
    }

    private func makeTap() -> MTAudioProcessingTap? {
        var callbacks = MTAudioProcessingTapCallbacks(
            version: kMTAudioProcessingTapCallbacksVersion_0,
            clientInfo: Unmanaged.passUnretained(self).toOpaque(),
            init: Self.tapInit, finalize: nil, prepare: nil, unprepare: nil,
            process: Self.tapProcess)
        var tap: MTAudioProcessingTap?
        // NOTE: flags=0 is rejected (-12780) — a creation flag is mandatory.
        // PreEffects: gain applies before any system effects.
        guard MTAudioProcessingTapCreate(kCFAllocatorDefault, &callbacks,
                                         kMTAudioProcessingTapCreationFlag_PreEffects,
                                         &tap) == noErr,
              tap != nil else {
            return nil
        }
        return tap
    }

    /// User enables boost for THIS video (remembered for it only).
    func setBoost(on: Bool) {
        H.tap()
        DLog("boost", on ? "enabled level=\(boostLevel)" : "disabled")
        boostOn = on
        if let id = currentVideo?.id {
            if on {
                if rememberedGains.count > 200 { rememberedGains.removeAll() }
                rememberedGains[id] = boostLevel
            } else {
                rememberedGains.removeValue(forKey: id)
            }
        }
        setGain(on ? boostLevel : 1.0)
        _ = applyMix()
        if on {
            ToastCenter.shared.show("Boost on — this video only.")
            // Belt and suspenders: re-assert shortly after, in case the audio
            // tracks weren't exposed yet when toggled.
            Task { [weak self] in
                try? await Task.sleep(nanoseconds: 1_500_000_000)
                await MainActor.run {
                    guard let self, self.boostOn else { return }
                    _ = self.applyMix()
                }
            }
        } else {
            ToastCenter.shared.show("Boost off.")
        }
    }

    func setBoostLevel(_ v: Float) {
        boostLevel = min(3.0, max(1.0, v))
        if boostOn {
            if let id = currentVideo?.id { rememberedGains[id] = boostLevel }
            setGain(boostLevel)
            applyMix()
        }
    }

    private init() {
        // Remembered playback speed (applies to every video until changed).
        let stored = UserDefaults.standard.double(forKey: "playerSpeed")
        self.speed = Self.speedOptions.contains(stored) ? stored : 1.0
        configureAudioSession()
        setupRemoteCommands()
        observeLifecycle()
    }

    // MARK: - Audio session (the key to background playback)

    func configureAudioSession() {
        do {
            let s = AVAudioSession.sharedInstance()
            // .playback: audio continues in background, silent switch ignored.
            // Neutral .default mode (no movie/spoken quirks on backgrounding).
            try s.setCategory(.playback, mode: .default, options: [])
            try s.setActive(true, options: [])
            plog.info("audio session active category=\(s.category.rawValue, privacy: .public) sampleRate=\(s.sampleRate)")
        } catch {
            plog.error("audio session failed: \(error.localizedDescription, privacy: .public)")
            print("audio session failed: \(error)")
        }
    }

    // MARK: - Playback

    /// Start (or resume) a video. streamUrl from API is relative (/api/v1/videos/{id}/stream).
    /// Pass the surrounding list as `queue` to enable backlog autoplay;
    /// nil keeps the existing queue (moves the pointer to this video).
    func play(_ video: VideoDto, startAt: Double = 0, queue: [VideoDto]? = nil,
              queueOwner: String? = nil, queueLabel: String = "",
              segments: [SegmentDto] = []) {
        // Pre-flight: never load an item that can only 404 (not downloaded,
        // no live capture). Loading it would stall the player and, under
        // autoplay, poison the whole run.
        guard isPlayableVideo(video) else {
            plog.info("not playable id=\(video.id, privacy: .public) reason=\(video.mediaAvailabilityReason ?? "none", privacy: .public)")
            DLog("player", "refused unloadable item")
            if video.isStorageOutage {
                ToastCenter.shared.show("NAS temporarily unavailable. Reconnecting automatically…")
            } else if video.mediaFileMissing {
                ToastCenter.shared.showError("Media file missing on server.")
            } else {
                ToastCenter.shared.show("Not downloaded yet — open it to queue the download.")
            }
            return
        }
        let api = APIClient.shared
        let urls = api.playbackURLs(video.streamUrl)
        guard let url = urls.first else { return }
        // A finished video must restart at 0: resuming at (or past) the end
        // seeks beyond the last frame, so the item reports "played to end"
        // instantly and nothing plays. Matches the web player's
        // `saved < duration - 5` guard.
        var resumeAt = startAt
        let total = video.durationSeconds ?? 0
        if video.isCompleted || (total > 0 && resumeAt >= total - 5) { resumeAt = 0 }
        streamURLs = urls
        streamURLIndex = 0
        // New stream, new chances: reset the poison counter unless this is
        // the same URL failing again (handled in the failure observer).
        if url != failURL { failCount = 0; failURL = nil }
        plog.info("play id=\(video.id, privacy: .public) startAt=\(startAt) url=\(url.absoluteString, privacy: .public)")
        DLog("player", "play \(video.youtubeVideoId ?? "-") startAt=\(Int(resumeAt)) host=\(url.host ?? "-")")
        plog.info("play id=\(video.id, privacy: .public) startAt=\(startAt) url=\(url.absoluteString, privacy: .public)")
        DLog("player", "play \(video.youtubeVideoId ?? "-") startAt=\(Int(resumeAt)) host=\(url.host ?? "-")")

        configureAudioSession()
        stopTimer()
        shouldBePlaying = true
        cancelBackgroundResume()
        RecentsStore.shared.touch(video.id)
        SessionRestore.shared.setPlaying(true)
        if let queue {
            PlayQueue.shared.set(queue, startingAt: video.id, owner: queueOwner, label: queueLabel)
        } else if !PlayQueue.shared.move(to: video.id) {
            PlayQueue.shared.set([video], startingAt: video.id)
        }

        if currentVideo?.id == video.id, let p = player {
            // Same video: just resume.
            p.play()
            isPlaying = true
            refreshNowPlayingRate()
            refreshUpNextPreview()
            startTimer()
            return
        }

        currentURL = url
        let item = makeItem(url: url)

        // New video: boost resets to off unless previously set FOR THIS video
        // (autoplay to the next one never inherits a blast).
        if let g = rememberedGains[video.id] {
            boostOn = true
            boostLevel = g
        } else {
            boostOn = false
        }
        setGain(boostOn ? boostLevel : 1.0)

        if let p = player {
            p.replaceCurrentItem(with: item)
        } else {
            let p = AVPlayer(playerItem: item)
            p.allowsExternalPlayback = true
            self.player = p
            observePlayerState(p)
        }

        currentVideo = video
        observeItem(item)
        applySpeed()
        updateNowPlaying(duration: video.durationSeconds ?? 0, position: resumeAt)
        applyMix()
        refreshUpNextPreview()
        currentSegments = segments
        currentSegmentsVideoId = video.id
        lastSkipPos = resumeAt
        skippedToastIds = []
        ensureSegments()

        // Resume from server progress (web does this when saved > 5s).
        if resumeAt > 5 {
            Task { [weak self] in
                // Wait for item to be ready before seeking.
                try? await Task.sleep(nanoseconds: 500_000_000)
                await MainActor.run { [weak self] in
                    guard let self, self.shouldBePlaying else { return }
                    self.player?.seek(to: CMTime(seconds: resumeAt, preferredTimescale: 600))
                    self.player?.play()
                    self.isPlaying = true
                    self.refreshNowPlayingRate()
                }
            }
        } else {
            player?.play()
            isPlaying = true
            refreshNowPlayingRate()
        }

        startTimer()
    }

    private func makeItem(url: URL) -> AVPlayerItem {
        let item = AVPlayerItem(url: url)
        item.preferredForwardBufferDuration = 5
        return item
    }

    func toggle() {
        guard player != nil else { return }
        if isPlaying { pause() } else { resume() }
    }

    /// Change playback speed. 1x / 1.5x / 2x / 3x; applies immediately and is
    /// remembered for the next video.
    func setSpeed(_ value: Double) {
        let nearest = Self.speedOptions.min(by: { abs($0 - value) < abs($1 - value) }) ?? 1
        speed = nearest
        UserDefaults.standard.set(speed, forKey: "playerSpeed")
        applySpeed()
        DLog("player", "speed=\(speed) rate=\(player?.rate ?? -1)")
        plog.info("speed -> \(self.speed, privacy: .public) rate=\(self.player?.rate ?? -1)")
        refreshNowPlayingRate()
    }

    private func applySpeed() {
        guard let p = player else { return }
        let rate = Float(speed)
        // defaultRate drives the next play(); setting rate only while playing
        // keeps a paused player paused.
        p.defaultRate = rate
        if p.timeControlStatus == .playing { p.rate = rate }
    }

    func resume() {
        plog.info("resume")
        DLog("player", "resume")
        configureAudioSession()
        shouldBePlaying = true
        cancelBackgroundResume()
        SessionRestore.shared.setPlaying(true)
        if let id = currentVideo?.id { RecentsStore.shared.touch(id) }
        applySpeed()
        player?.play()
        isPlaying = true
        refreshNowPlayingRate()
        startTimer()
    }

    func pause() {
        plog.info("pause")
        DLog("player", "pause")
        shouldBePlaying = false
        cancelBackgroundResume()
        SessionRestore.shared.setPlaying(false)
        if let id = currentVideo?.id { RecentsStore.shared.touch(id) }
        player?.pause()
        isPlaying = false
        refreshNowPlayingRate()
        if let v = currentVideo, let p = player {
            let pos = p.currentTime().seconds
            let dur = p.currentItem?.duration.seconds ?? v.durationSeconds ?? 0
            if pos.isFinite, dur.isFinite, dur > 0 {
                postProgress(id: v.id, position: pos, duration: dur,
                             completed: v.isCompleted || (dur > 0 && pos >= dur - 1))
            }
        }
        saveProgressNow()
        stopTimer()
    }

    /// Tell lists to merge fresh progress in place (no refetch, no scroll jump).
    private func postProgress(id: String, position: Double, duration: Double, completed: Bool) {
        NotificationCenter.default.post(
            name: .progressSaved, object: nil,
            userInfo: ["id": id, "position": position,
                       "duration": duration, "completed": completed])
    }

    private func finishPlayback() {
        shouldBePlaying = false
        isPlaying = false
        upNextPreview = nil
        SessionRestore.shared.setPlaying(false)
        refreshNowPlayingRate()
        stopTimer()
    }

    /// Shared advance path (item end, failure-skip, manual Next): queued next
    /// first, then filtered server discover, else a clean stop.
    private func advanceAfterEnd(_ v: VideoDto) {
        guard PlayQueue.shared.autoplay else { finishPlayback(); return }
        if let nxt = PlayQueue.shared.nextUnwatched(after: v.id) {
            plog.info("autoplay queued next id=\(nxt.id, privacy: .public)")
            ToastCenter.shared.show("Up next: \(nxt.title)")
            play(nxt, startAt: nxt.watchPosition)
            return
        }
        // Entered from a thread/detail with no queue: discover the next
        // Fresh video from the server instead of just stopping.
        plog.info("autoplay discovering next from server")
        DLog("autoplay", "discovering from server")
        Task { [weak self] in
            guard let self else { return }
            _ = await self.discoverNext(after: v.id)
        }
    }

    /// Manual ⏭ Next: same path as automatic advance, but says so aloud
    /// when the shelf is truly empty.
    func playNext() {
        guard let cur = currentVideo else { return }
        H.tap()
        if let nxt = PlayQueue.shared.nextUnwatched(after: cur.id) {
            ToastCenter.shared.show("Up next: \(nxt.title)")
            play(nxt, startAt: nxt.watchPosition)
        } else {
            Task { [weak self] in
                guard let self else { return }
                let found = await self.discoverNext(after: cur.id)
                if !found {
                    await MainActor.run {
                        ToastCenter.shared.show("Nothing up next.")
                    }
                }
            }
        }
    }

    /// No queued next (playback started outside a list): pull the Fresh shelf
    /// in the user's backlog order and continue there. Honors the Library
    /// channel/duplicate/type/caption filters — never plays outside them —
    /// and only playable (downloaded/live) items. Stops cleanly if the shelf
    /// is empty, offline, or the user paused. Returns whether we continue.
    /// Detail didn't carry segments (autoplay/resume path): fetch once in the
    /// background. Mid-video arrival is fine — most segments sit mid-video.
    private func ensureSegments() {
        guard let id = currentVideo?.id,
              currentSegmentsVideoId == id, currentSegments.isEmpty else { return }
        Task { [weak self] in
            guard let self else { return }
            if let d = try? await APIClient.shared.fetchVideo(id: id) {
                await MainActor.run {
                    guard self.currentVideo?.id == id else { return }
                    self.currentSegments = d.segments
                    self.currentSegmentsVideoId = id
                }
            }
        }
    }

    /// 1s skip loop (background-safe, unlike the view timer): natural forward
    /// crossings jump to the segment end with one toast. Landing INSIDE via a
    /// manual seek never skips (deliberate rewatch respected).
    private func checkSkip() {
        guard shouldBePlaying, let p = player else { return }
        let pos = p.currentTime().seconds
        guard pos.isFinite else { return }
        defer { lastSkipPos = pos }
        for seg in currentSegments {
            guard !skippedToastIds.contains(seg.id) else { continue }
            guard lastSkipPos < seg.startSeconds, pos >= seg.startSeconds,
                  pos < seg.endSeconds else { continue }
            skippedToastIds.insert(seg.id)
            p.seek(to: CMTime(seconds: seg.endSeconds + 0.3, preferredTimescale: 600))
            lastSkipPos = seg.endSeconds + 0.3
            let range = "\(formatClock(seg.startSeconds))–\(formatClock(seg.endSeconds))"
            ToastCenter.shared.show("Skipped \(seg.kind) \(range)")
            plog.info("skipped \(seg.kind, privacy: .public) \(seg.startSeconds)-\(seg.endSeconds)")
            DLog("player", "skipped \(seg.kind) \(seg.startSeconds)-\(seg.endSeconds)")
            break
        }
    }
    /// after the current video, ask the server what's actually next (same
    /// filters as autoplay) so the line isn't blank. Silent on failure.
    private func refreshUpNextPreview() {
        upNextPreview = nil
        guard PlayQueue.shared.autoplay, let cur = currentVideo else { return }
        guard PlayQueue.shared.nextUnwatched(after: cur.id) == nil else { return }
        Task { [weak self] in
            guard let self else { return }
            do {
                let items = try await self.fetchFreshCandidates(limit: 5)
                await MainActor.run {
                    // Only if we're still on the same video.
                    guard self.currentVideo?.id == cur.id else { return }
                    self.upNextPreview = items.first(where: {
                        $0.id != cur.id && !$0.isCompleted
                            && !PlayQueue.shared.isKnownCompleted($0.id)
                            && isPlayableVideo($0)
                    })
                }
            } catch {
                // Stay silent: no preview is not an error worth a toast.
            }
        }
    }

    /// Fresh unwatched shelf honoring the Library filters (sort, channels,
    /// dup/type/captions). Shared by display prefetch and end-of-item advance.
    private func fetchFreshCandidates(limit: Int) async throws -> [VideoDto] {
        let d = UserDefaults.standard
        let key = d.string(forKey: "libSort") ?? "newest"
        let params: (String, String)
        switch key {
        case "oldest": params = ("publishedAt", "asc")
        case "shortest": params = ("duration", "asc")
        case "longest": params = ("duration", "desc")
        default: params = ("publishedAt", "desc")
        }
        let chans = d.stringArray(forKey: "libChannels") ?? []
        let dup = d.string(forKey: "libDup") ?? ""
        let vtype = d.string(forKey: "libType") ?? ""
        let cc = d.string(forKey: "libCC") ?? ""
        // Multi-channel: backend takes one channelId, so pull a big page
        // and filter client-side (same as the Library feed).
        let multi = chans.count > 1
        let res = try await APIClient.shared.fetchVideos(
            page: 1, pageSize: multi ? 100 : limit, watched: "unwatched",
            channelId: chans.count == 1 ? chans.first : nil,
            duplicateState: dup.isEmpty ? nil : dup,
            videoType: vtype.isEmpty ? nil : vtype,
            hasCaptions: cc.isEmpty ? nil : (cc == "yes"),
            sort: params.0, direction: params.1)
        var items = res.items
        if multi {
            items = items.filter { chans.contains($0.channelId ?? "") }
        }
        return items
    }

    private func discoverNext(after id: String) async -> Bool {
        do {
            let items = try await fetchFreshCandidates(limit: 20)
            // The user may have paused/stopped while we fetched.
            let stillWanted = await MainActor.run { self.shouldBePlaying }
            guard stillWanted else { return true } // don't complain; they stopped us
            if let nxt = items.first(where: {
                $0.id != id && !$0.isCompleted
                    && !PlayQueue.shared.isKnownCompleted($0.id)
                    && isPlayableVideo($0)
            }) {
                plog.info("autoplay discovered id=\(nxt.id, privacy: .public)")
                DLog("autoplay", "discovered next")
                await MainActor.run {
                    ToastCenter.shared.show("Up next: \(nxt.title)")
                    self.play(nxt, startAt: nxt.watchPosition, queue: items)
                }
                return true
            }
            await MainActor.run { self.finishPlayback() }
            return false
        } catch {
            plog.error("autoplay discover failed: \(error.localizedDescription, privacy: .public)")
            DLog("autoplay", "discover failed")
            await MainActor.run { self.finishPlayback() }
            return false
        }
    }

    func seek(to seconds: Double) {
        guard let p = player else { return }
        p.seek(to: CMTime(seconds: seconds, preferredTimescale: 600))
        saveProgressNow()
    }

    /// Scrub seek: keyframe-tolerant (fast on network streams) instead of
    /// frame-accurate (which stutters while dragging). Saved on release.
    func seekScrub(to seconds: Double) {
        guard let p = player else { return }
        p.seek(to: CMTime(seconds: seconds, preferredTimescale: 600),
               toleranceBefore: CMTime(seconds: 1, preferredTimescale: 600),
               toleranceAfter: .zero)
    }

    func seek(by seconds: Double) {
        guard let p = player else { return }
        let cur = p.currentTime().seconds
        let dur = p.currentItem?.duration.seconds ?? 0
        guard cur.isFinite else { return }
        let target = min(max(0, cur + seconds), dur.isFinite ? dur : cur + seconds)
        p.seek(to: CMTime(seconds: target, preferredTimescale: 600))
        saveProgressNow()
    }

    // MARK: - Auto-recovery (background killers)

    private func observePlayerState(_ p: AVPlayer) {
        tcObs = p.observe(\.timeControlStatus, options: [.new]) { player, _ in
            plog.info("timeControl -> \(String(describing: player.timeControlStatus), privacy: .public) rate=\(player.rate)")
        }
        rateObs = p.observe(\.rate, options: [.new]) { [weak self] player, _ in
            plog.info("rate -> \(player.rate) tc=\(String(describing: player.timeControlStatus), privacy: .public)")
            DLog("player", "rate=\(player.rate) tc=\(player.timeControlStatus.rawValue)")
            guard let self else { return }
            // The OS pauses video-backed players ~1s after backgrounding
            // (video-target teardown). Press play straight back on —
            // the teardown is one-time, audio then flows like Spotify.
            if player.rate == 0, self.shouldBePlaying, self.appIsBackgrounded() {
                self.scheduleBackgroundResume()
            }
        }
    }

    private func appIsBackgrounded() -> Bool {
        UIApplication.shared.applicationState != .active
    }

    /// Re-press play while backgrounded. Bounded retries; cancelled the
    /// moment playback recovers, you pause, or we return to foreground.
    private var bgResumeItem: DispatchWorkItem?
    private var bgResumeTries = 0

    private func scheduleBackgroundResume(after delay: TimeInterval = 0.8) {
        guard shouldBePlaying, appIsBackgrounded() else { return }
        bgResumeItem?.cancel()
        guard bgResumeTries < 4 else {
            plog.info("background auto-resume gave up after 4 tries")
            DLog("player", "bg resume gave up")
            return
        }
        let work = DispatchWorkItem { [weak self] in
            guard let self else { return }
            guard self.shouldBePlaying, self.appIsBackgrounded() else { return }
            if self.player?.rate == 0 {
                self.bgResumeTries += 1
                plog.info("background auto-resume try \(self.bgResumeTries)")
                DLog("player", "bg auto-resume try")
                self.player?.play()
                self.isPlaying = true
                self.refreshNowPlayingRate()
                self.startTimer()
                self.scheduleBackgroundResume(after: 2.0)
            } else {
                self.bgResumeTries = 0
            }
        }
        bgResumeItem = work
        DispatchQueue.main.asyncAfter(deadline: .now() + delay, execute: work)
    }

    private func cancelBackgroundResume() {
        bgResumeItem?.cancel()
        bgResumeItem = nil
        bgResumeTries = 0
    }

    private func observeLifecycle() {
        let nc = NotificationCenter.default
        observers.append(nc.addObserver(forName: AVAudioSession.interruptionNotification,
                                        object: nil, queue: .main) { [weak self] n in
            self?.handleInterruption(n)
        })
        observers.append(nc.addObserver(forName: AVAudioSession.routeChangeNotification,
                                        object: nil, queue: .main) { [weak self] n in
            self?.handleRouteChange(n)
        })
        observers.append(nc.addObserver(forName: UIApplication.willResignActiveNotification,
                                        object: nil, queue: .main) { [weak self] _ in
            guard let self else { return }
            let tc = self.player.map { String(describing: $0.timeControlStatus) } ?? "no-player"
            plog.info("willResignActive shouldPlay=\(self.shouldBePlaying) isPlaying=\(self.isPlaying) tc=\(tc, privacy: .public)")
        })
        observers.append(nc.addObserver(forName: UIApplication.didEnterBackgroundNotification,
                                        object: nil, queue: .main) { [weak self] _ in
            guard let self else { return }
            let tc = self.player.map { String(describing: $0.timeControlStatus) } ?? "no-player"
            let rate = self.player?.rate ?? -1
            plog.info("didEnterBackground shouldPlay=\(self.shouldBePlaying) isPlaying=\(self.isPlaying) tc=\(tc, privacy: .public) rate=\(rate)")
            DLog("player", "didEnterBackground")
            // Pre-arm: if the teardown pause lands, we answer within ~2s.
            self.bgResumeTries = 0
            self.scheduleBackgroundResume(after: 2.0)
        })
        // If anything paused us while away (or a stall slipped through),
        // come back playing — like Spotify/YouTube.
        observers.append(nc.addObserver(forName: UIApplication.didBecomeActiveNotification,
                                        object: nil, queue: .main) { [weak self] _ in
            guard let self else { return }
            self.configureAudioSession()
            self.cancelBackgroundResume()
            if self.shouldBePlaying, self.player?.timeControlStatus != .playing {
                plog.info("didBecomeActive resuming")
                DLog("player", "foreground resuming")
                self.player?.play()
                self.isPlaying = true
                self.refreshNowPlayingRate()
                self.startTimer()
            }
        })
    }

    /// Ask the server what kind of failure this is (503 = storage outage,
    /// 404 = verified file missing). Bounded: 4s timeout, HEAD only.
    private func classifyStreamFailure(_ url: URL, completion: @escaping (String?) -> Void) {
        var req = URLRequest(url: url)
        req.httpMethod = "HEAD"
        req.timeoutInterval = 4
        req.cachePolicy = .reloadIgnoringLocalCacheData
        URLSession.shared.dataTask(with: req) { _, resp, _ in
            let code = (resp as? HTTPURLResponse)?.statusCode
            let kind: String? = code == 503 ? "storage" : (code == 404 ? "missing" : nil)
            DispatchQueue.main.async { completion(kind) }
        }.resume()
    }

    private func observeItem(_ item: AVPlayerItem) {
        let nc = NotificationCenter.default
        nc.removeObserver(self, name: .AVPlayerItemDidPlayToEndTime, object: nil)
        nc.removeObserver(self, name: .AVPlayerItemPlaybackStalled, object: nil)
        nc.removeObserver(self, name: .AVPlayerItemFailedToPlayToEndTime, object: nil)
        let statusObs = item.observe(\.status, options: [.new, .initial]) { it, _ in
            DLog("player", "item status=\(it.status.rawValue) err=\(it.error?.localizedDescription ?? "-")")
        }
        diagStatusObs = statusObs
        mixStatusObs?.invalidate()
        // Audio track IDs only exist once ready — (re)assert the boost then.
        mixStatusObs = item.observe(\.status, options: [.new]) { [weak self] item, _ in
            guard let self, item.status == .readyToPlay, self.boostOn else { return }
            self.applyMix()
        }
        observers.append(nc.addObserver(forName: .AVPlayerItemDidPlayToEndTime,
                                        object: item, queue: .main) { [weak self] _ in
            guard let self, let v = self.currentVideo else { return }
            plog.info("item ended")
            DLog("player", "item ended")
            RecentsStore.shared.touch(v.id)
            let dur = self.player?.currentItem?.duration.seconds ?? 0
            Task { await APIClient.shared.putProgress(id: v.id, position: dur, duration: dur) }
            SessionRestore.shared.save(video: v, position: dur, duration: dur, completed: true)
            self.postProgress(id: v.id, position: dur, duration: dur, completed: true)
            self.advanceAfterEnd(v)
        })
        // Network blip (tunnel hiccup, Wi-Fi roam): just press on.
        observers.append(nc.addObserver(forName: .AVPlayerItemPlaybackStalled,
                                        object: item, queue: .main) { [weak self] _ in
            guard let self, self.shouldBePlaying else { return }
            plog.info("item stalled, pressing on")
            DLog("player", "stalled, pressing on")
            self.player?.play()
        })
        // Item died: one free rebuild (transient blip), then skip it instead
        // of looping forever on a poison item (404 file, corrupt media).
        observers.append(nc.addObserver(forName: .AVPlayerItemFailedToPlayToEndTime,
                                        object: item, queue: .main) { [weak self] note in
            guard let self, self.shouldBePlaying, let url = self.currentURL else { return }
            plog.error("item failed: \(note.userInfo.debugDescription, privacy: .public)")
            DLog("player", "item failed (1st)")
            // Try the other base before treating the video as poison. This is
            // what saves playback when `active` is the LAN fallback but the
            // phone is on cellular: the primary (tunnel) is next.
            if self.streamURLIndex + 1 < self.streamURLs.count {
                self.streamURLIndex += 1
                let next = self.streamURLs[self.streamURLIndex]
                self.currentURL = next
                self.failCount = 0
                self.failURL = nil
                plog.info("stream base failover -> \(next.absoluteString, privacy: .public)")
                DLog("player", "stream base failover")
                let pos = self.player?.currentTime().seconds ?? 0
                let fresh = self.makeItem(url: next)
                self.observeItem(fresh)
                self.player?.replaceCurrentItem(with: fresh)
                if pos.isFinite, pos > 1 {
                    self.player?.seek(to: CMTime(seconds: pos, preferredTimescale: 600))
                }
                self.player?.play()
                self.isPlaying = true
                self.refreshNowPlayingRate()
                return
            }
            if url == self.failURL { self.failCount += 1 }
            else { self.failURL = url; self.failCount = 1 }
            if self.failCount >= 2 {
                plog.error("item failed twice, classifying stream failure")
                DLog("player", "failed twice, classifying")
                self.failCount = 0
                self.failURL = nil
                // The server knows whether this is a storage outage or a
                // genuinely missing file; AVPlayer only says "failed".
                self.classifyStreamFailure(url) { [weak self] kind in
                    guard let self else { return }
                    if kind == "storage" {
                        plog.error("stream failure: storage unavailable")
                        ToastCenter.shared.show("NAS temporarily unavailable. Reconnecting automatically…")
                        self.finishPlayback()
                        return
                    }
                    if kind == "missing" {
                        plog.error("stream failure: media file missing")
                        ToastCenter.shared.showError("Media file missing on server.")
                    }
                    guard let v = self.currentVideo else { return }
                    if kind == "missing" || PlayQueue.shared.autoplay {
                        if kind == nil { ToastCenter.shared.show("Skipped an unavailable video.") }
                        self.advanceAfterEnd(v)
                    } else {
                        if kind == nil { ToastCenter.shared.showError("Couldn't play this video.") }
                        self.finishPlayback()
                    }
                }
                return
            }
            // First failure: rebuild at last position and carry on.
            let pos = self.player?.currentTime().seconds ?? 0
            let fresh = self.makeItem(url: url)
            self.observeItem(fresh)
            self.player?.replaceCurrentItem(with: fresh)
            if pos.isFinite, pos > 1 {
                self.player?.seek(to: CMTime(seconds: pos, preferredTimescale: 600))
            }
            self.player?.play()
            self.isPlaying = true
            self.refreshNowPlayingRate()
        })
    }

    private func handleInterruption(_ n: Notification) {
        guard let info = n.userInfo,
              let raw = info[AVAudioSessionInterruptionTypeKey] as? UInt,
              let type = AVAudioSession.InterruptionType(rawValue: raw) else { return }
        switch type {
        case .began:
            // Call / alarm / Siri: remember intent, system pauses us.
            plog.info("interruption began")
            DLog("player", "interruption began")
            resumeAfterInterruption = shouldBePlaying
            isPlaying = false
            refreshNowPlayingRate()
        case .ended:
            let opts = (info[AVAudioSessionInterruptionOptionKey] as? UInt)
                .map(AVAudioSession.InterruptionOptions.init(rawValue:)) ?? []
            plog.info("interruption ended shouldResume=\(opts.contains(.shouldResume)) wantResume=\(self.resumeAfterInterruption)")
            if opts.contains(.shouldResume) || resumeAfterInterruption {
                resumeAfterInterruption = false
                configureAudioSession()
                if shouldBePlaying {
                    player?.play()
                    isPlaying = true
                    refreshNowPlayingRate()
                    startTimer()
                }
            }
        @unknown default:
            break
        }
    }

    private func handleRouteChange(_ n: Notification) {
        guard let info = n.userInfo,
              let raw = info[AVAudioSessionRouteChangeReasonKey] as? UInt,
              let reason = AVAudioSession.RouteChangeReason(rawValue: raw) else { return }
        // Headphones unplugged: pause like every other player. Everything else: carry on.
        if reason == .oldDeviceUnavailable {
            DLog("player", "route headphones unplugged")
            pause()
        }
    }

    // MARK: - Progress sync (mirrors web: every 5s while playing)

    private func startTimer() {
        stopTimer()
        progressTimer = Timer.scheduledTimer(withTimeInterval: 5.0, repeats: true) { [weak self] _ in
            self?.saveProgressNow()
        }
        skipTimer = Timer.scheduledTimer(withTimeInterval: 1.0, repeats: true) { [weak self] _ in
            self?.checkSkip()
        }
    }

    private func stopTimer() {
        progressTimer?.invalidate()
        progressTimer = nil
        skipTimer?.invalidate()
        skipTimer = nil
    }

    func saveProgressNow() {
        guard let v = currentVideo, let p = player else { return }
        let pos = p.currentTime().seconds
        let dur = p.currentItem?.duration.seconds ?? v.durationSeconds ?? 0
        guard pos.isFinite, dur.isFinite, dur > 0 else { return }
        // Throttle: at most one PUT per ~4s unless ended.
        let now = Date()
        let ended = dur > 0 && pos >= dur - 1
        if !ended && now.timeIntervalSince(lastSent) < 4 { return }
        lastSent = now
        updateNowPlaying(duration: dur, position: pos)
        SessionRestore.shared.save(video: v, position: pos, duration: dur,
                                   completed: ended || v.isCompleted)
        Task { await APIClient.shared.putProgress(id: v.id, position: pos, duration: dur) }
    }

    // MARK: - Lock screen / Control Center

    private func refreshNowPlayingRate() {
        guard currentVideo != nil else { return }
        var info = MPNowPlayingInfoCenter.default().nowPlayingInfo ?? [:]
        info[MPNowPlayingInfoPropertyPlaybackRate] = isPlaying ? speed : 0.0
        MPNowPlayingInfoCenter.default().nowPlayingInfo = info
    }

    private func updateNowPlaying(duration: Double, position: Double) {
        guard let v = currentVideo else { return }
        let info: [String: Any] = [
            MPMediaItemPropertyTitle: v.title,
            MPMediaItemPropertyArtist: v.channelName,
            MPMediaItemPropertyAlbumTitle: "uWatchTube",
            MPNowPlayingInfoPropertyElapsedPlaybackTime: position,
            MPMediaItemPropertyPlaybackDuration: duration.isFinite ? duration : 0,
            MPNowPlayingInfoPropertyPlaybackRate: isPlaying ? 1.0 : 0.0,
        ]
        MPNowPlayingInfoCenter.default().nowPlayingInfo = info
        // Artwork async: local thumbnail, YouTube CDN fallback.
        // (thumbnailUrl is relative /api/v1/videos/{id}/thumbnail).
        let candidates = [APIClient.shared.absoluteURL(v.thumbnailUrl),
                          APIClient.shared.ytThumbnail(v)].compactMap { $0 }
        if !candidates.isEmpty {
            Task {
                var image: UIImage?
                for url in candidates {
                    if let (data, resp) = try? await URLSession.shared.data(from: url),
                       (resp as? HTTPURLResponse)?.statusCode ?? 500 < 400,
                       let img = UIImage(data: data) {
                        image = img
                        break
                    }
                }
                if let image {
                    await MainActor.run {
                        var cur = MPNowPlayingInfoCenter.default().nowPlayingInfo ?? [:]
                        cur[MPMediaItemPropertyArtwork] = MPMediaItemArtwork(boundsSize: image.size) { _ in image }
                        MPNowPlayingInfoCenter.default().nowPlayingInfo = cur
                    }
                }
            }
        }
    }

    private func setupRemoteCommands() {
        let cc = MPRemoteCommandCenter.shared()
        cc.playCommand.addTarget { [weak self] _ in
            self?.resume()
            return .success
        }
        cc.pauseCommand.addTarget { [weak self] _ in
            self?.pause()
            return .success
        }
        cc.togglePlayPauseCommand.addTarget { [weak self] _ in
            self?.toggle()
            return .success
        }
        cc.skipBackwardCommand.preferredIntervals = [15]
        cc.skipBackwardCommand.addTarget { [weak self] _ in
            self?.seek(by: -15)
            return .success
        }
        cc.skipForwardCommand.preferredIntervals = [15]
        cc.skipForwardCommand.addTarget { [weak self] _ in
            self?.seek(by: 15)
            return .success
        }
    }
}
