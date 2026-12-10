# uWatchTube portable deployment

Self-contained bundle: no Node.js, npm, or .NET SDK needed on this machine.

SQL Server is NOT included. All deployments connect to the SAME LAN
Microsoft SQL Server (see `config/uwatchtube.env`).

## First start (Windows)

```powershell
copy config\uwatchtube.env.example config\uwatchtube.env
notepad config\uwatchtube.env   # set SQLSERVER_CONNECTION_STRING + YOUTUBE_API_KEY
.\tools\bootstrap-tools.ps1     # install/check yt-dlp + ffmpeg
.\run.ps1
# open http://localhost:8080 (or the printed LAN URL from your iPhone)
```

## First start (Mac)

```sh
cp config/uwatchtube.env.example config/uwatchtube.env
nano config/uwatchtube.env   # set SQLSERVER_CONNECTION_STRING + YOUTUBE_API_KEY
./tools/bootstrap-tools.sh
./run.sh
# open http://localhost:8080
```

## Moving the server to another machine

1. Stop uWatchTube on the old machine.
2. Copy this whole folder (and the media folder if stored separately).
3. Start with `run.ps1` / `./run.sh` on the new machine.
4. The new server connects to the SAME LAN SQL Server; no database
   export/import is needed. Relative media paths keep working as long as
   the media folder travels with the app (or `UWATCHTUBE_MEDIA_ROOT`
   points at it).

Only run ONE server instance against the database at a time.

## Exposing over the internet (optional)

```powershell
.\scripts\zrok-share.ps1     # Windows
./scripts/zrok-share.sh      # Mac
```

## Contents

```text
UWatchTube.Api(.exe)  self-contained ASP.NET Core app + compiled React UI
config/               uwatchtube.env (your settings; not included, copy the .example)
data/                 media/ temp/ logs/ (created on first run)
tools/                yt-dlp + ffmpeg binaries or bootstrap scripts
scripts/              zrok-share helpers
run.ps1 / run.sh      one-command startup with preflight checks
```
