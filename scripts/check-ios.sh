#!/usr/bin/env bash
# Tests the scan conversion and the upload script, then compiles the app for a real iPhone, unsigned, and checks what
# was built. Needs a Mac with Xcode.
set -euo pipefail
cd "$(dirname "$0")/../ios"
../scripts/test-testflight.sh
swift test --package-path RoomConversion
xcodebuild build -quiet -project KitchenScanner.xcodeproj -scheme KitchenScanner \
  -destination 'generic/platform=iOS' -derivedDataPath DerivedData CODE_SIGNING_ALLOWED=NO
../scripts/check-built-app.sh DerivedData/Build/Products/Debug-iphoneos/KitchenScanner.app
echo "iPhone app: tests passed, it compiles, and it has what Apple needs."
