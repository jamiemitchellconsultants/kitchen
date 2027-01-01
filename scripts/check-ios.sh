#!/usr/bin/env bash
# Tests the scan conversion and compiles the app for a real iPhone, unsigned. Needs a Mac with Xcode.
set -euo pipefail
cd "$(dirname "$0")/../ios"
swift test --package-path RoomConversion
xcodebuild build -quiet -project KitchenScanner.xcodeproj -scheme KitchenScanner \
  -destination 'generic/platform=iOS' -derivedDataPath DerivedData CODE_SIGNING_ALLOWED=NO
echo "iPhone app: tests passed and it compiles."
