#!/bin/sh
# Production single-origin smoke test: publishes the app, serves the compiled
# React build from ASP.NET Core (no Vite), and runs the prod Playwright suite.
# Uses the dedicated TEST database only. Cleans up seeded rows afterwards.
set -e
root=$(dirname "$0")/..
cd "$root"
root=$(pwd)
if [ -f .env ]; then set -a; . ./.env; set +a; fi
PORT="${1:-18083}"

case "$TEST_SQLSERVER_CONNECTION_STRING" in
  *test*|*Test*|*TEST*|*e2e*|*E2E*) echo "Prod smoke against test database." ;;
  *) echo "ERROR: refusing prod smoke: TEST_SQLSERVER_CONNECTION_STRING must target a dedicated test database."; exit 1 ;;
esac
if [ -z "$TEST_SQLSERVER_CONNECTION_STRING" ]; then
  echo "ERROR: TEST_SQLSERVER_CONNECTION_STRING not set."
  exit 1
fi

WORK=$(mktemp -d /tmp/uwt-prodsmoke-XXXXXX)
cleanup() {
  if [ -n "$APP_PID" ]; then kill "$APP_PID" 2>/dev/null || true; fi
  rm -rf "$WORK"
}
trap cleanup EXIT INT TERM

echo "Publishing ..."
cd src/UWatchTube.Web
npm run build >/dev/null 2>&1
cd "$root"
rm -rf src/UWatchTube.Api/wwwroot
mkdir -p src/UWatchTube.Api/wwwroot
cp -r src/UWatchTube.Web/dist/* src/UWatchTube.Api/wwwroot/
dotnet publish src/UWatchTube.Api/UWatchTube.Api.csproj -c Release -o "$WORK" --nologo -v q

echo "Starting published app on :$PORT ..."
SQLSERVER_CONNECTION_STRING="$TEST_SQLSERVER_CONNECTION_STRING" \
UWatchTube__SqlServerConnectionString="$TEST_SQLSERVER_CONNECTION_STRING" \
UWatchTube__DatabaseProvider=SqlServer \
ASPNETCORE_URLS="http://localhost:$PORT" \
ASPNETCORE_ENVIRONMENT=Production \
dotnet "$WORK/UWatchTube.Api.dll" >/tmp/uwt-prodsmoke.log 2>&1 &
APP_PID=$!
for i in $(seq 1 30); do
  if curl -fsS -m 5 "http://localhost:$PORT/api/v1/health" >/dev/null 2>&1; then break; fi
  sleep 3
done

echo "Running Playwright prod suite ..."
E2E_PROD_URL="http://localhost:$PORT" npx playwright test tests/prod.spec.ts --reporter=list
echo "Prod smoke passed"
