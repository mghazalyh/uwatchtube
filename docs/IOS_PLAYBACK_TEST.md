# iOS Playback Test (iPhone Safari)

Status: **NOT physically tested.** No iPhone was available during development.
The implementation below is verified by automated tests (unit + Playwright)
only. Do not mark this document passed until somebody completes the manual
steps on a real device.

## What was implemented for background/lock-screen playback

- Native `<video>` element kept as the single playback engine (`playsInline`,
  thumbnail `poster`).
- `navigator.audioSession.type = "playback"` applied on play (feature-detected).
- Media Session metadata (title/channel/uWatchTube + local thumbnail artwork),
  `playbackState`, throttled position state, and `play`/`pause`/`seekbackward`/
  `seekforward`/`seekto` handlers driving the real element.
- Hiding the page (`visibilitychange`, `pagehide`) persists progress via
  `fetch(PUT, keepalive)` and **never pauses** playback.
- Progress throttle: at most one save per 4s while playing; pause/seek/ended
  save immediately. SQL Server remains the source of truth.

## Manual test

```text
Device:
iPhone

OS:
actual iOS 26.x version

Browser:
Safari

1. Open uWatchTube.
2. Open Library.
3. Play video.
4. Confirm sound.
5. Lock phone.
6. Leave locked at least 60 seconds.
7. Confirm sound continues.
8. Test lock-screen pause.
9. Test resume.
10. Test seek if available.
11. Unlock.
12. Return to Safari.
13. Confirm playback position.
14. Confirm SQL Server watch progress eventually reflects position.
```

Also test switching to another application.

## Results

| Date | Device/OS | Tester | Outcome |
| ---- | --------- | ------ | ------- |
| -    | -         | -      | NOT TESTED |
