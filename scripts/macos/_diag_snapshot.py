#!/usr/bin/env python3
"""Emit shell-safe assignments from a diagnostics JSON snapshot.
Used by storage-monitor.sh (avoids heredoc inside eval)."""
import json
import sys

path = sys.argv[1]
with open(path, encoding="utf-8") as fh:
    d = json.load(fh)

def b(key):
    return "1" if d.get(key) else "0"

def q(value):
    if value is None:
        return ""
    return str(value).replace('"', "")

print(f'st="{q(d.get("storageState", "UNKNOWN"))}"')
print(f'reason="{q(d.get("storageReason"))}"')
print(f'mount_ok={b("nasMountHealthy")}')
print(f'nasmount={b("nasMountActive")}')
print(f'smb={b("smbPortReachable")}')
print(f'avail={int(d.get("videosAvailable") or 0)}')
print(f'downloaded={int(d.get("videosMarkedDownloaded") or 0)}')
print(f'missing={int(d.get("videosWithMediaMissing") or 0)}')
print(f'paused={int(d.get("pausedStorageJobs") or 0)}')
print(f'free={d.get("freeDiskBytes") or "null"}')
print(f'stray={int(d.get("strayLocalMediaFiles") or 0)}')
print(f'lastmount="{q(d.get("lastSuccessfulMountAt"))}"')
print(f'mounterr="{q(d.get("lastMountError"))}"')
