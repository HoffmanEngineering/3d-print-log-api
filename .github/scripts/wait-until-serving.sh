#!/usr/bin/env bash
# Waits until a readiness URL is answered by the release that was just deployed. A healthy answer
# alone is not enough: App Service keeps the old process serving while the new one starts, so
# v1.24.0's three passes at 01:49 UTC came before the new process finished starting at 01:51.
# /health/ready reports the commit its build came from, and only that commit counts here. See
# docs/agents/deployment.md.
#
#   wait-until-serving.sh <ready-url> <commit>
#
# Passes on three HTTP 200s in a row from <commit>. WAIT_TIMEOUT_SECONDS and WAIT_INTERVAL_SECONDS
# override the 10 minute limit and the 10 seconds between tries.
set -euo pipefail

url="${1:?usage: wait-until-serving.sh <ready-url> <commit>}"
expected="${2:?usage: wait-until-serving.sh <ready-url> <commit>}"
timeout="${WAIT_TIMEOUT_SECONDS:-600}"
interval="${WAIT_INTERVAL_SECONDS:-10}"
needed=3

body=$(mktemp)
trap 'rm -f "$body"' EXIT

deadline=$((SECONDS + timeout))
passes=0
last="no answer"
while [ "$SECONDS" -lt "$deadline" ]; do
  : > "$body"
  status=$(curl -sS -o "$body" -w '%{http_code}' --max-time 20 "$url") || status=000
  # Releases before the commit was reported, and error pages that are not JSON, have none.
  commit=$(jq -r '.commit? // empty' "$body" 2>/dev/null) || commit=""

  if [ "$status" = "200" ] && [ "$commit" = "$expected" ]; then
    passes=$((passes + 1))
    echo "Pass $passes/$needed: HTTP 200 $(cat "$body")"
    if [ "$passes" -ge "$needed" ]; then
      exit 0
    fi
  else
    passes=0
    last="HTTP $status from commit ${commit:-unknown}"
    echo "Not serving $expected yet: $last"
  fi
  sleep "$interval"
done

echo "::error::$url did not answer 200 from commit $expected $needed times in a row within $timeout seconds of the deploy. Last other answer: $last."
exit 1
