#!/usr/bin/env bash
# Builds the iPhone app from main and uploads it to App Store Connect, for TestFlight. Needs a Mac with Xcode, which is
# signed in to an Apple account in the team of ios/Local.xcconfig. With --dry-run it makes the same file, signed for the
# App Store, but leaves it on this Mac, changes nothing at Apple, and takes any branch.
set -euo pipefail

build_number() { date -r "$1" +%y%m%d%H%M; } # from the time in seconds, so that each is higher than the last
last_day() { LC_ALL=C date -r "$1" -v+90d '+%-d %B %Y'; } # TestFlight stops a build after 90 days

stop() {
  echo "$1" >&2
  exit 1
}

# A setting in ios/Local.xcconfig, where // starts a comment.
setting() { sed -nE "s,^[[:space:]]*$1[[:space:]]*=[[:space:]]*,,p" ios/Local.xcconfig | sed -E 's,[[:space:]]*(//.*)?$,,' | tail -n 1; }

answers() { # with JSON, and not with a page that says something else
  local type
  type=$(curl --silent --fail --max-time 20 --output /dev/null --write-out '%{content_type}' "$1") && [[ "$type" == application/json* ]]
}

# Xcode keeps a list of the teams of its accounts. If a later Xcode keeps it elsewhere, Xcode itself says what is wrong.
has_account() {
  local teams
  teams=$(defaults export com.apple.dt.Xcode - 2> /dev/null | plutil -extract IDEProvisioningTeamByIdentifier xml1 -o - - 2> /dev/null) || return 0
  [[ "$teams" == *"<string>$team</string>"* ]]
}
no_account="Xcode on this Mac has no account for the team in ios/Local.xcconfig. Sign in under Accounts in Xcode's settings, and run this again."

# The names of the teams that Xcode knows, and of whoever uses this Mac.
team_names() {
  defaults export com.apple.dt.Xcode - 2> /dev/null | plutil -extract IDEProvisioningTeamByIdentifier xml1 -o - - 2> /dev/null \
    | sed -nE '/<key>teamName<\/key>/{n;s/.*<string>(.*)<\/string>.*/\1/p;}' \
    | sed -e 's/&lt;/</g' -e 's/&gt;/>/g' -e 's/&amp;/\&/g' || true
}

# Hides the team, the addresses, and the names of people, teams and devices, because people paste errors. Only what an
# upload says at its end names the site, on purpose: whoever uploads should see where the app sends rooms.
hide() {
  local line name names me
  names=$(team_names) me=$(id -F 2> /dev/null || true)
  while IFS= read -r line; do
    while IFS= read -r name; do [ -z "$name" ] || line=${line//"$name"/(the team)}; done <<< "$names"
    [ -z "$me" ] || line=${line//"$me"/(you)}
    line=${line//"$team"/(the team)}
    line=${line//"$realm"/(the realm)}
    line=${line//"$site"/(the site)}
    echo "$line"
  done | sed -E -e 's/(Apple|iPhone|iOS) (Development|Distribution|Developer): [^",]*/\1 \2/g' \
    -e 's/([Tt]eam|[Dd]evice|[Aa]ccount) ("[^"]*"|“.*”)/\1 (hidden)/g' \
    -e "s/([Dd]evice|[Aa]ccount) ('.*'|‘.*’)([^[:alpha:]]|$)/\\1 (hidden)\\3/g" \
    -e 's/Team [A-Z0-9][^[:space:]]*( (&|and|of|[A-Z0-9][^[:space:]]*|\(+[^)]*\)+))*/Team (hidden)/g' \
    -e 's/\(hidden\) \(+[^)]*\)+/(hidden)/g' \
    -e '/platform:/s/name:[^,}]*[^,} ]/name:(hidden)/g' -e 's/[0-9A-F]{8}-[0-9A-F]{16}|[0-9a-f]{40}/(hidden)/g' \
    -e "s,/Users/[^/[:space:]\"':]+,/Users/(you),g" \
    -e 's/[^[:space:]"<(]+@[^[:space:]">)]+/(an account)/g'
}

# Whether the folder is as it is in Git, whatever Git is set to show. Xcode puts every file in ios/KitchenScanner into the
# app, also those that Git ignores, such as a scan.
is_committed() {
  local found
  found=$(git status --porcelain --untracked-files=all) && [ -z "$found" ]
}
has_strays() {
  local found
  found=$(git ls-files --others ios/KitchenScanner | grep -v '\.DS_Store$' || true)
  [ -n "$found" ]
}

xcode() { # the log, and arguments for xcodebuild
  local log=$1
  shift
  xcodebuild "$@" > "$log" 2>&1 && return
  if grep -qE 'No Accounts|No Account for Team' "$log"; then
    stop "$no_account"
  fi
  if [ -n "$dry_run" ] && grep -q 'No profiles for' "$log"; then
    echo "Xcode has no profile to sign the app with. A dry run doesn't make one, because that changes the Apple account. An upload does." >&2
  fi
  { grep -E '(^|[[:space:]])error:' "$log" || tail -n 20 "$log"; } | sort -u | hide >&2
  stop "Xcode couldn't do it. All that it said is in $log. Don't paste that anywhere, because it names the team."
}

main() {
  local dry_run='' destination=upload commit now build folder archive app
  local -a updates=(-allowProvisioningUpdates)
  case "$#${1:-}" in
    0) ;;
    1--dry-run) dry_run=yes destination=export updates=() ;;
    *) stop "Usage: scripts/testflight.sh [--dry-run]" ;;
  esac
  cd "$(dirname "${BASH_SOURCE[0]}")/.."

  [ -f ios/Local.xcconfig ] || stop "There is no ios/Local.xcconfig. It needs DEVELOPMENT_TEAM, KITCHEN_SITE and KITCHEN_REALM, as in the README."
  team=$(setting DEVELOPMENT_TEAM) site=$(setting KITCHEN_SITE) realm=$(setting KITCHEN_REALM)
  [[ "$team" =~ ^[A-Z0-9]{10}$ ]] || stop "DEVELOPMENT_TEAM in ios/Local.xcconfig isn't set to a team ID, which has 10 letters and digits."
  [ -n "$site" ] || stop "KITCHEN_SITE isn't set in ios/Local.xcconfig."
  [ -n "$realm" ] || stop "KITCHEN_REALM isn't set in ios/Local.xcconfig."
  has_account || stop "$no_account"

  commit=$(git rev-parse HEAD)
  is_committed || stop "Something here isn't committed. Commit it or remove it first."
  ! has_strays || stop "A file in ios/KitchenScanner isn't in Git, and would go into the app. Remove it first."
  if [ -z "$dry_run" ]; then
    git fetch --quiet origin main 2> /dev/null || stop "GitHub doesn't answer, so this can't tell whether you have the newest main."
    [ "$commit" = "$(git rev-parse FETCH_HEAD)" ] || stop "This isn't the main that is on GitHub. Switch to main and pull first."
  fi

  answers "https://$site/api/site" || stop "The site in ios/Local.xcconfig doesn't answer as it should at /api/site."
  answers "https://$realm/.well-known/openid-configuration" || stop "The realm in ios/Local.xcconfig doesn't answer as it should."

  ./scripts/check-ios.sh

  now=$(date +%s)
  build=$(build_number "$now")
  folder=ios/DerivedData/TestFlight/$build
  archive=$folder/KitchenScanner.xcarchive
  mkdir -p "$folder"

  echo "Building $build. This takes a few minutes."
  # ${updates[@]+...} is for the Mac's own bash, which takes an empty list for an unset one.
  xcode "$folder/archive.log" archive -project ios/KitchenScanner.xcodeproj -scheme KitchenScanner \
    -destination 'generic/platform=iOS' -derivedDataPath ios/DerivedData -archivePath "$archive" \
    ${updates[@]+"${updates[@]}"} DEVELOPMENT_TEAM="$team" CURRENT_PROJECT_VERSION="$build"
  app=$archive/Products/Applications/KitchenScanner.app
  ./scripts/check-built-app.sh "$app"
  [ "$(plutil -extract CFBundleVersion raw "$app/Info.plist")" = "$build" ] || stop "The app was built with another build number."
  [ "$(plutil -extract ApplicationProperties.Team raw "$archive/Info.plist" 2> /dev/null)" = "$team" ] \
    || stop "The app was signed for another team than the one in ios/Local.xcconfig."
  # A line such as KITCHEN_SITE[config=Release] in the settings counts for Xcode, and not for setting().
  if [ "$(plutil -extract KitchenSite raw "$app/Info.plist" 2> /dev/null)" != "$site" ] \
    || [ "$(plutil -extract KitchenRealm raw "$app/Info.plist" 2> /dev/null)" != "$realm" ]; then
    stop "The app was built for another site or realm than the ones that were checked. Look for a second line for them in ios/Local.xcconfig."
  fi
  if [ "$(git rev-parse HEAD)" != "$commit" ] || ! is_committed || has_strays; then
    stop "Something here changed while the app was built, so it may not be what is on main. Nothing was uploaded. Run this again."
  fi

  cat > "$folder/ExportOptions.plist" << END
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
	<key>method</key>
	<string>app-store-connect</string>
	<key>destination</key>
	<string>$destination</string>
	<key>signingStyle</key>
	<string>automatic</string>
	<key>teamID</key>
	<string>$team</string>
	<key>manageAppVersionAndBuildNumber</key>
	<false/>
</dict>
</plist>
END
  [ -n "$dry_run" ] && echo "Signing it." || echo "Signing and uploading it."
  xcode "$folder/export.log" -exportArchive -archivePath "$archive" -exportOptionsPlist "$folder/ExportOptions.plist" \
    -exportPath "$folder" ${updates[@]+"${updates[@]}"}

  if [ -n "$dry_run" ]; then
    echo "Nothing was uploaded. The signed app is $folder/KitchenScanner.ipa. Uploaded today, it would work until $(last_day "$now")."
    return
  fi
  cat << END

Uploaded build $build of version $(plutil -extract CFBundleShortVersionString raw "$app/Info.plist"), which sends rooms to $site.
It works until $(last_day "$now"). Upload another before then.

To give it to people, once Apple has processed it, which takes some minutes:
1. Open App Store Connect, https://appstoreconnect.apple.com, and choose the app.
2. Choose TestFlight, and then your group under External Testing.
3. Press + beside Builds, choose $build, and press Add.
4. Press Submit for Review or Start Testing, whichever it shows.
END
}

if [ "${BASH_SOURCE[0]}" = "$0" ]; then main "$@"; fi
