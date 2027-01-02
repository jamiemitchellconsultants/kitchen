#!/usr/bin/env bash
# Fails if git tracks a file that could hold a home scan, a photo or a credential.
# .gitignore stops accidents; this also catches files added with --force.
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"
found=$(git ls-files | grep -iE \
  '(^|/)(private|scans)/|\.xcarchive/|\.(scan|room|kitchen)\.json$|(^|/)Local\.xcconfig$|\.(usdz|usda|usdc|heic|jpe?g|pem|p8|p12|key|mobileprovision|dump|ipa)$|(^|/)\.env($|\.)' \
  | grep -vE '^\.env\.example$' || true)
if [ -n "$found" ]; then
  echo "This repository is public. Remove these files from the commit:" >&2
  echo "$found" >&2
  exit 1
fi
# Rooms committed here must be invented ones.
if git grep -nE '"source"[[:space:]]*:[[:space:]]*"(scanned|measured)"' -- '*.json'; then
  echo "This repository is public. Only rooms with source \"sample\" may be committed." >&2
  exit 1
fi
echo "No private files tracked."
