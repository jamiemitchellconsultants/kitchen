#!/usr/bin/env bash
# Loads the made-up sample kitchen and its design options into a running API. Needs curl and jq.
set -euo pipefail
api="${1:-http://localhost:8080}"
samples="$(cd "$(dirname "$0")/../samples" && pwd)"
post() { curl -fsS -H 'Content-Type: application/json' --data-binary @- "$api$1"; }

room=$(post /api/rooms < "$samples/room.json" | jq -r .id)
jq -c '.[]' "$samples/options.json" | while IFS= read -r option; do
  post "/api/rooms/$room/options" <<< "$option" > /dev/null
done
echo "$api/api/rooms/$room/options"
