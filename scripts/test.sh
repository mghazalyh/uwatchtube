#!/bin/sh
# Full quality gate. Prints "All tests passed" ONLY if every applicable step succeeds.
set -e
root=$(dirname "$0")/..
cd "$root"
root=$(pwd)
if [ -f .env ]; then set -a; . ./.env; set +a; fi

step() {
  echo "=== $1 ==="
  shift
  "$@"
}

step "restore + Release build" dotnet build UWatchTube.slnx -c Release --nologo -v q
step "backend unit tests" dotnet test tests/UWatchTube.UnitTests/UWatchTube.UnitTests.csproj -c Release --no-build --nologo
if [ -z "$TEST_SQLSERVER_CONNECTION_STRING" ]; then
  echo "(no TEST_SQLSERVER_CONNECTION_STRING; SQL tests self-skip)"
else
  step "SQL Server integration tests" dotnet test tests/UWatchTube.IntegrationTests/UWatchTube.IntegrationTests.csproj -c Release --no-build --nologo
fi
step "API tests" dotnet test tests/UWatchTube.ApiTests/UWatchTube.ApiTests.csproj -c Release --no-build --nologo

echo "=== frontend ==="
cd src/UWatchTube.Web
if ! npm ci --no-audit --no-fund; then
  echo "npm ci failed; attempting in-place npm install ..."
  npm install --no-audit --no-fund --prefer-offline || { echo "npm install failed"; exit 1; }
  npx --no-install vite --version || { echo "frontend dependencies unusable"; exit 1; }
  echo "Proceeding with repaired node_modules."
fi
npm run typecheck
npx vitest run
npm run build
cd "$root"

# Playwright needs the real backend for proxy/thumbnail/player suites, and a
# healthy frontend built from current source on a dedicated test Vite (:5199).
STARTED_BACKEND=0
if ! curl -fsS -m 5 http://localhost:8080/api/v1/health >/dev/null 2>&1; then
  echo "=== starting dev backend for E2E (temporary, Release to avoid Debug file locks) ==="
  dotnet run --project src/UWatchTube.Api/UWatchTube.Api.csproj -c Release --no-launch-profile >/tmp/uwt-test-backend.log 2>&1 &
  BACKEND_PID=$!
  STARTED_BACKEND=1
  for i in $(seq 1 60); do
    if curl -fsS -m 5 http://localhost:8080/api/v1/health >/dev/null 2>&1; then break; fi
    sleep 3
  done
fi
(cd src/UWatchTube.Web && npx vite --port 5199 --strictPort --force >/tmp/uwt-test-vite.log 2>&1 &
echo $! > /tmp/uwt-test-vite.pid)
for i in $(seq 1 60); do
  if curl -fsS -m 5 http://localhost:5199/ >/dev/null 2>&1; then break; fi
  sleep 2
done
E2E_STATUS=0
(cd tests/UWatchTube.E2E && E2E_NO_SERVER=1 E2E_BASE_URL=http://localhost:5199 npx playwright test --reporter=list) || E2E_STATUS=$?
if [ -f /tmp/uwt-test-vite.pid ]; then kill "$(cat /tmp/uwt-test-vite.pid)" 2>/dev/null || true; fi
VITE_LISTENER=$(lsof -ti tcp:5199 2>/dev/null || true)
if [ -n "$VITE_LISTENER" ]; then kill $VITE_LISTENER 2>/dev/null || true; fi
if [ "$STARTED_BACKEND" -eq 1 ]; then kill "$BACKEND_PID" 2>/dev/null || true; fi
if [ "$E2E_STATUS" -ne 0 ]; then echo "Playwright suites failed"; exit 1; fi

./scripts/real-e2e.sh
./scripts/smoke-prod.sh

echo "All tests passed"
