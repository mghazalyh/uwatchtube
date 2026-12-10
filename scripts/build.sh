#!/bin/sh
set -e
root=$(dirname "$0")/..
cd "$root"
echo "=== backend restore + Release build ==="
dotnet restore UWatchTube.slnx
dotnet build UWatchTube.slnx -c Release --no-restore
echo "=== frontend build ==="
cd src/UWatchTube.Web
npm ci --no-audit --no-fund
npm run typecheck
npm run build
cd ../..
rm -rf src/UWatchTube.Api/wwwroot
mkdir -p src/UWatchTube.Api/wwwroot
cp -r src/UWatchTube.Web/dist/* src/UWatchTube.Api/wwwroot/
echo "Build OK"
