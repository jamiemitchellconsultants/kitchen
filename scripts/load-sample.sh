#!/usr/bin/env bash
# Gives the example people a kitchen each, with the made-up sample room and its design options. It is for Kitchen in
# Docker on this machine, as in the README. Needs curl and jq. Running it again adds the rooms again.
set -euo pipefail
cd "$(dirname "$0")/.."
site=http://localhost:8080
keycloak=http://localhost:8081

# Their ids are in dev/keycloak/kitchen-realm.json.
sam=00000000-0000-4000-8000-000000000001
alex=00000000-0000-4000-8000-000000000002
viv=00000000-0000-4000-8000-000000000003
sams_kitchen=00000000-0000-4000-8000-000000000011
alexs_kitchen=00000000-0000-4000-8000-000000000012

ready() {
  curl -fsS --retry 60 --retry-delay 1 --retry-all-errors --output /dev/null "$1" 2> /dev/null && return
  echo "$1 doesn't answer. Is Kitchen running?" >&2
  exit 1
}
ready "$site/health"
ready "$keycloak/realms/kitchen"

docker compose exec -T db psql --quiet --set ON_ERROR_STOP=1 --username kitchen kitchen << SQL
begin;
insert into people (id, name, email) values
  ('$sam', 'Sam Example', 'sam@example.test'),
  ('$alex', 'Alex Example', 'alex@example.test'),
  ('$viv', 'Viv Example', 'viv@example.test')
  on conflict do nothing;
insert into groups (id, name) values ('$sams_kitchen', 'Sam''s kitchen'), ('$alexs_kitchen', 'Alex''s kitchen')
  on conflict do nothing;
insert into members (group_id, person_id, role) values
  ('$sams_kitchen', '$sam', 'owner'), ('$sams_kitchen', '$viv', 'view'), ('$alexs_kitchen', '$alex', 'owner')
  on conflict do nothing;
commit;
SQL

add_room() { # the person's email, and their group
  local token room
  token=$(curl -fsS "$keycloak/realms/kitchen/protocol/openid-connect/token" --data grant_type=password --data client_id=kitchen-sample \
    --data scope=kitchen:all --data-urlencode "username=$1" --data password=example-kitchen | jq -r .access_token)
  post() {
    curl -fsS -H @<(echo "Authorization: Bearer $token") -H 'Content-Type: application/json' --data-binary @- "$site/api/groups/$1"
  }
  room=$(post "$2/rooms" < samples/room.json | jq -r .id)
  jq -c '.[]' samples/options.json | while IFS= read -r option; do
    post "$2/rooms/$room/options" <<< "$option" > /dev/null
  done
}
add_room sam@example.test "$sams_kitchen"
add_room alex@example.test "$alexs_kitchen"
echo "Loaded. Open $site and sign in as sam@example.test, alex@example.test or viv@example.test."
