#!/bin/sh
set -e
root=$(dirname "$0")/..
cd "$root"
echo "=== uWatchTube dev ==="
if [ -f .env ]; then set -a; . ./.env; set +a; fi
# Single source of truth for dev backend port is UWatchTube:HttpPort (appsettings.json, default 8080).
# --no-launch-profile prevents Properties/launchSettings.json from overriding the port (e.g. 5089 drift -> Vite 502).
export ASPNETCORE_ENVIRONMENT=Development
dotnet run --project src/UWatchTube.Api/UWatchTube.Api.csproj --no-launch-profile
