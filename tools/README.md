# tools directory
Place optional local binaries here (not committed):
- yt-dlp / yt-dlp.exe
- ffmpeg / ffmpeg.exe
- ffprobe / ffprobe.exe

Discovery order: explicit config path → ./tools → system PATH.
Diagnostics (`GET /api/v1/diagnostics`) shows resolved paths and versions.
