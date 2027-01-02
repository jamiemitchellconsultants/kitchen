#!/usr/bin/env bash
# Fails if a built app lacks something that Apple or its users need: scripts/check-built-app.sh <path to KitchenScanner.app>
set -euo pipefail
app=$1
faults=0
fault() {
  echo "The built app $1." >&2
  faults=1
}
value() { plutil -extract "$1" raw -o - "$app/Info.plist" 2> /dev/null || true; }
has() { plutil -extract "$1" xml1 -o /dev/null "$app/Info.plist" > /dev/null 2>&1; }

[ -f "$app/Info.plist" ] || { echo "There is no built app there." >&2; exit 1; }
[ "$(value CFBundleIdentifier)" = com.jamiemitchellconsultants.kitchenscanner ] || fault "has another bundle ID"
if [ "$(value CFBundleIcons.CFBundlePrimaryIcon.CFBundleIconName)" != AppIcon ] \
  || [ ! -f "$app/Assets.car" ] || [ ! -f "$app/AppIcon60x60@2x.png" ]; then
  fault "has no icon"
fi
plutil -lint -s "$app/PrivacyInfo.xcprivacy" > /dev/null 2>&1 || fault "has no privacy manifest that can be read"
[ -n "$(value NSCameraUsageDescription)" ] || fault "doesn't say why it needs the camera"
if has NSLocalNetworkUsageDescription || has NSBonjourServices; then fault "asks for the local network"; fi
[ "$(value ITSAppUsesNonExemptEncryption)" = false ] || fault "doesn't say that its encryption is exempt, so Apple asks about every build"
exit "$faults"
