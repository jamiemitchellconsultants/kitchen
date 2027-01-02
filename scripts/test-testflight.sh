#!/usr/bin/env bash
# Tests testflight.sh and check-built-app.sh without building, and without reaching Apple or a site. It runs them in a
# throwaway repository, where curl and xcodebuild are stand-ins. Needs a Mac.
set -euo pipefail
scripts=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export CALLS=$work/calls TZ=Europe/London GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1
export GIT_AUTHOR_NAME=Test GIT_AUTHOR_EMAIL=test@example.test GIT_COMMITTER_NAME=Test GIT_COMMITTER_EMAIL=test@example.test
unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE
failures=0

fail() {
  echo "FAILED: $1" >&2
  failures=$((failures + 1))
}
same() { [ "$2" = "$3" ] || fail "$1: expected '$3', got '$2'"; }
holds() { [[ "$2" == *"$3"* ]] || fail "$1: expected '$3' in: $2"; }
lacks() { [[ "$2" != *"$3"* ]] || fail "$1: didn't expect '$3' in: $2"; }

# Stand-ins.

mkdir "$work/bin"
export PATH="$work/bin:$PATH"

# An app with everything in it, for $BUILT_SITE and $BUILT_REALM or else those of the settings: make-app <path> <build number>
cat > "$work/bin/make-app" << 'END'
#!/usr/bin/env bash
set -euo pipefail
mkdir -p "$1"
cat > "$1/Info.plist" << PLIST
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
<key>CFBundleIdentifier</key><string>com.jamiemitchellconsultants.kitchenscanner</string>
<key>CFBundleShortVersionString</key><string>1.0</string>
<key>CFBundleVersion</key><string>$2</string>
<key>KitchenSite</key><string>${BUILT_SITE-kitchen.example.test}</string>
<key>KitchenRealm</key><string>${BUILT_REALM-auth.example.test/realms/kitchen}</string>
<key>CFBundleIcons</key><dict><key>CFBundlePrimaryIcon</key><dict><key>CFBundleIconName</key><string>AppIcon</string></dict></dict>
<key>NSCameraUsageDescription</key><string>To scan.</string>
<key>ITSAppUsesNonExemptEncryption</key><false/>
</dict></plist>
PLIST
echo '<plist version="1.0"><dict/></plist>' > "$1/PrivacyInfo.xcprivacy"
touch "$1/Assets.car" "$1/AppIcon60x60@2x.png"
END

# Answers JSON, except for an address that has $DOWN in it, which fails, and one that has $PAGE in it, which is a web page.
cat > "$work/bin/curl" << 'END'
#!/usr/bin/env bash
address=${!#}
echo "curl $address" >> "$CALLS"
if [ -n "${DOWN:-}" ] && [[ "$address" == *"$DOWN"* ]]; then exit 22; fi
if [ -n "${PAGE:-}" ] && [[ "$address" == *"$PAGE"* ]]; then printf 'text/html'; else printf 'application/json; charset=utf-8'; fi
END

# Xcode's settings, with an account that is in $TEAMS, or settings that don't say.
cat > "$work/bin/defaults" << 'END'
#!/usr/bin/env bash
echo '<plist version="1.0"><dict>'
if [ "$TEAMS" != unknown ]; then
  echo '<key>IDEProvisioningTeamByIdentifier</key><dict><key>account</key><array>'
  for team in $TEAMS; do echo "<dict><key>teamID</key><string>$team</string><key>teamName</key><string>jjm of $team &amp; co</string></dict>"; done
  echo '</array></dict>'
fi
echo '</dict></plist>'
END

# The name of whoever uses this Mac.
printf '#!/usr/bin/env bash\necho "Sam Example"\n' > "$work/bin/id"

# Makes an archive of an app, for $ARCHIVE_TEAM or else the team it was given. It does $MEANWHILE while it builds. With
# $XCODE_SAYS it says that, and fails.
cat > "$work/bin/xcodebuild" << 'END'
#!/usr/bin/env bash
set -euo pipefail
echo "xcodebuild $*" >> "$CALLS"
if [ -n "${XCODE_SAYS:-}" ]; then echo "$XCODE_SAYS"; exit 65; fi
action='' archive='' options='' folder='' team='' build=''
while [ $# -gt 0 ]; do
  case $1 in
    archive | -exportArchive) action=$1 ;;
    -archivePath) archive=$2; shift ;;
    -exportOptionsPlist) options=$2; shift ;;
    -exportPath) folder=$2; shift ;;
    DEVELOPMENT_TEAM=*) team=${1#*=} ;;
    CURRENT_PROJECT_VERSION=*) build=${1#*=} ;;
  esac
  shift
done
if [ "$action" = archive ]; then
  eval "${MEANWHILE:-}"
  make-app "$archive/Products/Applications/KitchenScanner.app" "$build"
  echo "<plist version=\"1.0\"><dict><key>ApplicationProperties</key><dict><key>Team</key><string>${ARCHIVE_TEAM:-$team}</string></dict></dict></plist>" > "$archive/Info.plist"
else
  cp "$options" "$CALLS.options"
  mkdir -p "$folder" && touch "$folder/KitchenScanner.ipa"
fi
END
chmod +x "$work/bin/"*

# A throwaway repository.

git init --quiet --bare --initial-branch=main "$work/origin.git"
git init --quiet --initial-branch=main "$work/kitchen"
cd "$work/kitchen"
git remote add origin "$work/origin.git"
mkdir -p scripts ios/KitchenScanner
cp "$scripts/testflight.sh" "$scripts/check-built-app.sh" scripts/
cp "$scripts/../.gitignore" .
printf '#!/usr/bin/env bash\necho check-ios >> "$CALLS"\n' > scripts/check-ios.sh
chmod +x scripts/check-ios.sh
echo app > ios/KitchenScanner/App.swift
git add . && git commit --quiet -m one && git push --quiet origin main
team=ABCDE12345
export TEAMS="PERSON1234 $team"
settings() {
  printf '%s\n' "// DEVELOPMENT_TEAM = ZZZZZ99999" "DEVELOPMENT_TEAM = $team // the company's" \
    'KITCHEN_SITE = kitchen.example.test' 'KITCHEN_REALM=auth.example.test/realms/kitchen' > ios/Local.xcconfig
}
settings

# Runs testflight.sh, and leaves what it said in $said, its exit code in $code and what it called in $called.
run() {
  rm -f "$CALLS" "$CALLS.options" && touch "$CALLS"
  code=0
  said=$(./scripts/testflight.sh "$@" 2>&1) || code=$?
  called=$(cat "$CALLS")
}
# It stops, says so, and builds nothing.
stops() { # the case, what it says, and arguments for testflight.sh
  local case=$1 words=$2
  shift 2
  run "$@"
  [ "$code" != 0 ] || fail "$case: it went on"
  holds "$case" "$said" "$words"
  lacks "$case" "$called" check-ios
  lacks "$case" "$called" xcodebuild
  quiet "$case"
}
quiet() { # nothing that it says gives away the team or an address
  lacks "$1" "$said" "$team"
  lacks "$1" "$said" example.test
}

# The build number, and the day it ends.

source "$scripts/testflight.sh"
set +e
same 'build number' "$(build_number 1798900445)" 2701021434
same 'build number in summer' "$(build_number 1814400000)" 2707010100
same 'the day it ends' "$(last_day 1798900445)" '2 April 2027'
set -e

# What stops it.

stops 'an unknown argument' 'Usage' --dryrun
mv ios/Local.xcconfig "$work/"
stops 'no settings' 'DEVELOPMENT_TEAM'
settings
for name in DEVELOPMENT_TEAM KITCHEN_SITE KITCHEN_REALM; do
  sed -i '' "s,^$name *=.*,$name =," ios/Local.xcconfig
  stops "$name is empty" "$name"
  sed -i '' "/^$name/d" ios/Local.xcconfig
  stops "no $name" "$name"
  settings
done
sed -i '' 's/^DEVELOPMENT_TEAM.*/DEVELOPMENT_TEAM = YOUR_TEAM_ID/' ios/Local.xcconfig
stops 'the team of the README' 'DEVELOPMENT_TEAM'
settings

TEAMS=PERSON1234 stops 'an account in another team only' 'no account for the team'
TEAMS='' stops 'an account in no team' 'no account for the team'

echo change >> ios/KitchenScanner/App.swift
stops 'a change' "isn't committed"
stops 'a change in a dry run' "isn't committed" --dry-run
git checkout --quiet ios
echo '{}' > ios/KitchenScanner/mine.scan.json
stops 'an ignored file that would go in the app' "isn't in Git"
rm ios/KitchenScanner/mine.scan.json

git commit --quiet --allow-empty -m two
stops 'a commit that is not on GitHub' 'main'
git push --quiet origin main && git reset --quiet --hard HEAD~1 && git update-ref refs/remotes/origin/main HEAD
stops 'a commit behind GitHub, which this copy does not know' 'main'
git pull --quiet origin main
git remote set-url origin "$work/nowhere.git"
stops 'GitHub does not answer' "GitHub"
git remote set-url origin "$work/origin.git"

DOWN=/api/site stops 'the site does not answer' '/api/site'
PAGE=/api/site stops 'the site answers with a page' '/api/site'
DOWN=/realms/ stops 'the realm does not answer' 'realm'

# An upload.

touch ios/KitchenScanner/.DS_Store
run
same 'upload' "$code" 0
options() { plutil -extract "$1" raw -o - "$CALLS.options"; }
same 'method' "$(options method)" app-store-connect
same 'destination' "$(options destination)" upload
same 'signing style' "$(options signingStyle)" automatic
same 'export team' "$(options teamID)" "$team"
same 'Apple keeps our build number' "$(options manageAppVersionAndBuildNumber)" false
holds 'the site' "$called" 'curl https://kitchen.example.test/api/site'
holds 'the realm' "$called" 'curl https://auth.example.test/realms/kitchen/.well-known/openid-configuration'
same 'order' "$(grep -oE '^(check-ios|xcodebuild (archive|-exportArchive))' <<< "$called" | tr '\n' ' ')" \
  'check-ios xcodebuild archive xcodebuild -exportArchive '
same 'both may make profiles' "$(grep -c -- -allowProvisioningUpdates <<< "$called")" 2
number=$(grep -oE 'CURRENT_PROJECT_VERSION=[0-9]{10}' <<< "$called" | cut -d= -f2)
for words in "build $number" "$(last_day "$(date +%s)")" 'App Store Connect' TestFlight '+' 'Submit for Review' 'Start Testing' kitchen.example.test; do
  holds 'what is left to do' "$said" "$words"
done
lacks 'upload' "$said" "$team"
lacks 'upload' "$said" auth.example.test

# A dry run.

git commit --quiet --allow-empty -m three
run --dry-run
same 'dry run' "$code" 0
same 'dry run exports' "$(options destination)" export
lacks 'dry run changes nothing at Apple' "$called" -allowProvisioningUpdates
holds 'dry run' "$said" 'Nothing was uploaded'
lacks 'dry run' "$said" 'Submit for Review'
quiet 'dry run'

# When Xcode fails.

git push --quiet origin main
TEAMS=unknown XCODE_SAYS="error: No Account for Team \"$team\"." run
same 'no account' "$code" 1
holds 'no account' "$said" 'no account for the team'
quiet 'no account'
XCODE_SAYS="error: No profiles for \"$team.app\" in team \"Example Ltd\", \"Apple Distribution: Example Ltd ($team)\", sam@example.test
note: kitchen.example.test" run --dry-run
same 'another failure' "$code" 1
holds 'another failure' "$said" 'No profiles for'
holds 'another failure' "$said" "A dry run doesn't make one"
lacks 'another failure' "$said" 'Example Ltd'
quiet 'another failure'
ARCHIVE_TEAM=OTHER67890 run --dry-run
same 'another team' "$code" 1
holds 'another team' "$said" 'another team'
lacks 'another team' "$said" OTHER67890
lacks 'another team' "$called" -exportArchive

# What changes while it builds.

git config status.showUntrackedFiles no
echo new > notes.txt
stops 'a new file, where Git is told not to show them' "isn't committed" --dry-run
rm notes.txt
changes() { # what it does meanwhile, and what undoes that
  MEANWHILE=$1 run
  same "meanwhile: $1" "$code" 1
  holds "meanwhile: $1" "$said" 'changed while'
  holds "meanwhile: $1" "$called" 'xcodebuild archive'
  lacks "meanwhile: $1" "$called" -exportArchive
  quiet "meanwhile: $1"
  eval "$2"
}
changes 'echo change >> ios/KitchenScanner/App.swift' 'git checkout --quiet ios'
changes 'echo new > notes.txt' 'rm notes.txt'
changes 'echo "{}" > ios/KitchenScanner/mine.scan.json' 'rm ios/KitchenScanner/mine.scan.json'
changes 'git commit --quiet --allow-empty -m meanwhile' 'git reset --quiet --hard HEAD~1'
git config --unset status.showUntrackedFiles

# An app for another site, such as from KITCHEN_SITE[config=Release] in the settings.

for other in SITE REALM; do
  for value in other.example.test ''; do
    export "BUILT_$other=$value"
    run
    same "another $other" "$code" 1
    holds "another $other" "$said" 'another site or realm'
    lacks "another $other" "$called" -exportArchive
    quiet "another $other"
    unset "BUILT_$other"
  done
done

# What it hides.

hides() { # what Xcode says, and what is left of it
  same 'hides' "$(team=$team site=kitchen.example.test realm=auth.example.test/realms/kitchen hide <<< "$1")" "$2"
}
hides "error: Device \"Sam's iPhone\" isn't registered." "error: Device (hidden) isn't registered."
# shellcheck disable=SC1112
hides 'error: Device “Sam’s iPhone” is locked.' 'error: Device (hidden) is locked.'
hides "error: The device 'Sam's iPhone' (00008150-000A11112222401C) is offline." 'error: The device (hidden) is offline.'
hides "{ platform:iOS, arch:arm64, id:00008150-000A11112222401C, name:Sam's iPhone }" '{ platform:iOS, arch:arm64, id:(hidden), name:(hidden) }'
hides "error: Your account 'Sam O'Example' (sam@example.test) can't make profiles." "error: Your account (hidden) can't make profiles."
hides 'error: Your account "Sam Other" has no access.' 'error: Your account (hidden) has no access.'
hides "error: Team \"Example Ltd\" can't make profiles." "error: Team (hidden) can't make profiles."
hides "error: Team Example & Sons Ltd (ZZZZZ99999) can't make profiles." "error: Team (hidden) can't make profiles."
hides "error: jjm of $team & co has no agreement, says Sam Example." 'error: (the team) has no agreement, says (you).'
hides 'error: /Users/sam.example/kitchen/ios/App.swift:3:1: no such module' 'error: /Users/(you)/kitchen/ios/App.swift:3:1: no such module'
hides 'Certificate "Apple Distribution: Example Ltd (ZZZZZ99999)" is gone.' 'Certificate "Apple Distribution" is gone.'
hides 'error: Signing for "KitchenScanner" requires a development team. Choose one.' 'error: Signing for "KitchenScanner" requires a development team. Choose one.'
hides 'error: No profiles for it were found. The device support files are missing.' 'error: No profiles for it were found. The device support files are missing.'

# The built app.

check() { # what is wrong with the app, or nothing, and what to do to a good one
  local words=$1 said code=0
  shift
  rm -rf "$work/App.app" && make-app "$work/App.app" 1
  (cd "$work/App.app" && "$@")
  said=$("$scripts/check-built-app.sh" "$work/App.app" 2>&1) || code=$?
  if [ -z "$words" ]; then same 'a good app' "$code$said" 0; else
    [ "$code" != 0 ] || fail "the built app $words: it passed"
    holds 'the built app' "$said" "$words"
  fi
}
check '' true
check 'another bundle ID' plutil -replace CFBundleIdentifier -string other Info.plist
check 'no icon' rm 'AppIcon60x60@2x.png'
check 'no icon' plutil -remove CFBundleIcons Info.plist
check 'no privacy manifest' rm PrivacyInfo.xcprivacy
check 'the camera' plutil -remove NSCameraUsageDescription Info.plist
check 'the camera' plutil -replace NSCameraUsageDescription -string '' Info.plist
check 'the local network' plutil -insert NSLocalNetworkUsageDescription -string x Info.plist
check 'the local network' plutil -insert NSBonjourServices -array Info.plist
check 'encryption' plutil -replace ITSAppUsesNonExemptEncryption -bool true Info.plist
check 'encryption' plutil -remove ITSAppUsesNonExemptEncryption Info.plist
check 'no built app' rm Info.plist

[ "$failures" = 0 ] || { echo "$failures checks of the upload script failed." >&2; exit 1; }
echo "Upload script: tests passed."
