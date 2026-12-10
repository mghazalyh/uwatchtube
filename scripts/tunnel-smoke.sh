#!/bin/sh
# Verifies a public uWatchTube origin (zrok or any reverse tunnel).
# Usage: ./scripts/tunnel-smoke.sh https://xyz.zrok.io
set -e
BASE="${1:?Usage: tunnel-smoke.sh PUBLIC_BASE_URL}"
BASE=$(printf '%s' "$BASE" | sed 's:/*$::')
fail=0
pass() { echo "PASS $1"; }
oops() { echo "FAIL $1 : $2"; fail=$((fail + 1)); }

code=$(curl -s -o /dev/null -w '%{http_code}' "$BASE/") || code=000
[ "$code" = 200 ] && pass "GET /" || oops "GET /" "$code"

health=$(curl -s "$BASE/api/v1/health" || true)
echo "$health" | grep -q healthy && pass "GET health" || oops "GET health" "$health"

code=$(curl -s -o /dev/null -w '%{http_code}' "$BASE/api/v1/channels") || code=000
[ "$code" = 200 ] && pass "GET channels" || oops "GET channels" "$code"

code=$(curl -s -o /dev/null -w '%{http_code}' "$BASE/api/v1/videos?page=1&pageSize=5") || code=000
[ "$code" = 200 ] && pass "GET videos" || oops "GET videos" "$code"

first=$(curl -s "$BASE/api/v1/videos?page=1&pageSize=30&sort=publishedAt&direction=desc" | grep -o '"id":"[^"]*"' | head -n 1 | cut -d'"' -f4 || true)
if [ -z "$first" ]; then
  echo "SKIP thumbnail/range (empty library)"
else
  tcode=$(curl -s -o /dev/null -w '%{http_code}' "$BASE/api/v1/videos/$first/thumbnail") || tcode=000
  ttype=$(curl -s -o /dev/null -w '%{content_type}' "$BASE/api/v1/videos/$first/thumbnail") || ttype=""
  case "$ttype" in image/*) timg=1;; *) timg=0;; esac
  [ "$tcode" = 200 ] && [ "$timg" = 1 ] && pass "GET thumbnail" || oops "GET thumbnail" "$tcode $ttype"
  range_out=$(curl -s -D - -o /dev/null -r 0-65535 "$BASE/api/v1/videos/$first/stream" 2>/dev/null || true)
  # Server clamps the range to the file size; validate shape, not exact bounds.
  echo "$range_out" | grep -q "206" && echo "$range_out" | grep -qi "accept-ranges: bytes" && echo "$range_out" | grep -qiE "content-range: bytes 0-[0-9]+/[0-9]+" \
    && pass "Range stream 206" || oops "Range stream 206" "$(echo "$range_out" | tr '\n' ' ' | cut -c1-200)"
fi

if [ "$fail" -gt 0 ]; then echo "$fail tunnel checks FAILED"; exit 1; fi
echo "Tunnel smoke passed"
