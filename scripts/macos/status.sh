#!/bin/sh
# uWatchTube stack status (user domain, no sudo).
set -eu
U=$(id -u zali)
for s in com.uwatchtube.server com.uwatchtube.zrok com.uwatchtube.nas-mount com.uwatchtube.watchdog; do
  echo "== $s"
  launchctl print gui/$U/$s 2>/dev/null | grep -E 'state = ' || echo '  not loaded'
done
echo "== local health"
curl -fsS -m 10 http://127.0.0.1:8080/api/v1/health || echo '  DOWN'
echo ""
echo "== public URL"
cat $HOME/Applications/uWatchTube/data/zrok-url.txt 2>/dev/null || echo '  none on file'
echo "== media store"
mount | grep -q " on /Volumes/UWatchTubeMedia " && echo '  mounted (macext image)' || echo '  DOWN'
echo "== server processes (want exactly 1)"
pgrep -x UWatchTube.Api | wc -l
