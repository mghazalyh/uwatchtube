#!/bin/sh
# REAL end-to-end run: dedicated TEST SQL Server database + real ASP.NET Core
# backend + real Vite proxy + Playwright with zero API mocks.
set -e
root=$(dirname "$0")/..
cd "$root"
root=$(pwd)
if [ -f .env ]; then set -a; . ./.env; set +a; fi

APIPORT="${1:-18081}"
WEBPORT="${2:-5174}"

if [ -z "$TEST_SQLSERVER_CONNECTION_STRING" ]; then
  echo "ERROR: TEST_SQLSERVER_CONNECTION_STRING not set."
  exit 1
fi
dbname=$(printf '%s' "$TEST_SQLSERVER_CONNECTION_STRING" | sed -n 's/.*[Dd][Aa][Tt][Aa][Bb][Aa][Ss][Ee] *= *\([^;]*\).*/\1/p')
case "$dbname" in
  *test*|*Test*|*TEST*|*e2e*|*E2E*) echo "Real E2E against test database [$dbname]." ;;
  *)
    echo "ERROR: refusing real E2E: TEST_SQLSERVER_CONNECTION_STRING must target a dedicated test database (got [$dbname])."
    exit 1
    ;;
esac

cleanup() {
  if [ -n "$FRONTEND_PID" ]; then kill "$FRONTEND_PID" 2>/dev/null || true; fi
  if [ -n "$BACKEND_PID" ]; then kill "$BACKEND_PID" 2>/dev/null || true; fi
  # Kill anything still listening on our test ports (only our instances use them).
  for p in "$APIPORT" "$WEBPORT"; do
    pid=$(lsof -ti tcp:"$p" 2>/dev/null || true)
    if [ -n "$pid" ]; then kill $pid 2>/dev/null || true; fi
  done
}
trap cleanup EXIT INT TERM

echo "Starting backend on :$APIPORT ..."
SQLSERVER_CONNECTION_STRING="$TEST_SQLSERVER_CONNECTION_STRING" \
UWatchTube__SqlServerConnectionString="$TEST_SQLSERVER_CONNECTION_STRING" \
UWatchTube__DatabaseProvider=SqlServer \
ASPNETCORE_URLS="http://localhost:$APIPORT" \
ASPNETCORE_ENVIRONMENT=Development \
dotnet run --project src/UWatchTube.Api/UWatchTube.Api.csproj -c Release --no-launch-profile >/tmp/uwt-e2e-backend.log 2>&1 &
BACKEND_PID=$!
for i in $(seq 1 40); do
  if curl -fsS -m 5 "http://localhost:$APIPORT/api/v1/health" >/dev/null 2>&1; then break; fi
  sleep 3
done
curl -fsS -m 5 "http://localhost:$APIPORT/api/v1/health" >/dev/null || { echo "ERROR: backend never became healthy."; exit 1; }
echo "Backend healthy."

echo "Starting Vite proxy on :$WEBPORT ..."
cd src/UWatchTube.Web
VITE_BACKEND_URL="http://localhost:$APIPORT" npx vite --port "$WEBPORT" --strictPort >/tmp/uwt-e2e-vite.log 2>&1 &
FRONTEND_PID=$!
cd "$root"
for i in $(seq 1 30); do
  if curl -fsS -m 5 "http://localhost:$WEBPORT/" >/dev/null 2>&1; then break; fi
  sleep 2
done

echo "Running Playwright real suite ..."
cd tests/UWatchTube.E2E
E2E_BASE_URL="http://localhost:$WEBPORT" npx playwright test -c playwright.real.config.ts --reporter=list
cd "$root"
echo "Real E2E passed"
