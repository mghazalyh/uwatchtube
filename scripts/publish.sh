#!/bin/sh
# Builds self-contained portable bundles into dist/ (see publish.ps1).
set -e
RUNTIME=""
SKIP_TESTS=0
OUTDIR="publish"
ALL=0
while [ $# -gt 0 ]; do
  case "$1" in
    --runtime) RUNTIME="$2"; shift 2;;
    --skip-tests) SKIP_TESTS=1; shift;;
    --out) OUTDIR="$2"; shift 2;;
    --all) ALL=1; shift;;
    *) shift;;
  esac
done
root=$(dirname "$0")/..
cd "$root"
root=$(pwd)

build_frontend() {
  echo "=== frontend ==="
  cd src/UWatchTube.Web
  if ! npm ci --no-audit --no-fund; then
    echo "npm ci failed; attempting in-place npm install ..."
    npm install --no-audit --no-fund --prefer-offline || { echo "npm install failed"; exit 1; }
    npx --no-install vite --version || { echo "frontend dependencies unusable"; exit 1; }
    echo "Proceeding with repaired node_modules."
  fi
  npm run build
  cd "$root"
  rm -rf src/UWatchTube.Api/wwwroot
  mkdir -p src/UWatchTube.Api/wwwroot
  cp -r src/UWatchTube.Web/dist/* src/UWatchTube.Api/wwwroot/
}

build_bundle() {
  rid="$1"; dest="$2"
  echo "=== bundle ${rid:-framework-dependent} -> $dest ==="
  rm -rf "$dest"
  mkdir -p "$dest"
  if [ -n "$rid" ]; then
    dotnet publish src/UWatchTube.Api/UWatchTube.Api.csproj -c Release -o "$dest" -r "$rid" --self-contained true
  else
    dotnet publish src/UWatchTube.Api/UWatchTube.Api.csproj -c Release -o "$dest"
  fi
  cp dist-template/run.ps1 dist-template/run.sh dist-template/README.md "$dest/"
  mkdir -p "$dest/config" "$dest/data/media" "$dest/data/temp" "$dest/data/logs" "$dest/tools" "$dest/scripts"
  cp -r dist-template/config/* "$dest/config/"
  cp -r dist-template/tools/* "$dest/tools/"
  cp scripts/zrok-share.ps1 scripts/zrok-share.sh "$dest/scripts/"
  chmod +x "$dest/run.sh" "$dest/tools/bootstrap-tools.sh" "$dest/scripts/zrok-share.sh" 2>/dev/null || true
  echo "Bundle ready: $dest"
}

if [ "$SKIP_TESTS" -eq 0 ]; then
  echo "=== running tests ==="
  ./scripts/test.sh
fi
build_frontend
if [ "$ALL" -eq 1 ]; then
  build_bundle "win-x64" "$root/dist/uwatchtube-win-x64"
  build_bundle "osx-arm64" "$root/dist/uwatchtube-osx-arm64"
  build_bundle "osx-x64" "$root/dist/uwatchtube-osx-x64"
else
  build_bundle "$RUNTIME" "$root/$OUTDIR"
fi
echo "Done"
