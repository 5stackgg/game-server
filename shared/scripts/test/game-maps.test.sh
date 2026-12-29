#!/bin/bash
# Tests for the panel's maps on CS:GO, CS:S and CS 1.6 community servers.
# Run: bash shared/scripts/test/game-maps.test.sh

set -u

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "${SCRIPT_DIR}/../../.." && pwd)"

failures=0

fail() {
  echo "  FAIL: $1" >&2
  failures=$((failures + 1))
}

root="$(mktemp -d)"
trap 'rm -rf "$root"' EXIT

put() {
  mkdir -p "$(dirname "$1")"
  printf '%s\n' "${2:-stock}" > "$1"
}

# Serves $web and notes each request.
mkdir -p "$root/bin"
cat > "$root/bin/curl" << 'EOF'
#!/bin/bash
while [ $# -gt 1 ]; do
  [ "$1" = "-o" ] && out="$2"
  shift
done
echo "$1" >> "$WEB/requests"
path="${1#https://panel/fastdl/game/}"
cp "$WEB/${path%%\?*}" "$out" 2>/dev/null
EOF
chmod +x "$root/bin/curl"

sandbox() {
  work="$root/$1"
  mod="$2"
  web="$work/web"
  own="$work/opt/custom-plugins"
  game="$work/instance/$mod"
  mkdir -p "$work/scripts" "$own" "$web/maps" "$work/base"
  local script
  for script in setup-csgo.sh setup-cs16.sh util.sh game.sh; do
    sed "s#/opt/#${work}/opt/#g" "$REPO_DIR/shared/scripts/$script" > "$work/scripts/$script"
  done
  cp -R "$REPO_DIR/shared/cfg" "$work/opt/server-cfg"
  put "$work/base/$mod/maps/de_dust2.bsp"
  put "$work/base/$mod/cfg/mapcycle.txt" "valve"
  put "$work/base/$mod/mapcycle.txt" "valve"
  put "$work/base/$mod/liblist.gam" 'gamedll_linux "dlls/cs.so"'
  put "$work/base/$mod/steam.inf" "appID=1"
  put "$work/opt/csgo-sourcemod/cfg/sourcemod/sourcemod.cfg"
  put "$work/opt/csgo-sourcemod/addons/sourcemod/configs/admins_simple.ini"
  put "$work/opt/csgo-metamod/addons/metamod.vdf"
  put "$work/opt/csgo-no-lobby-reservation/addons/nlr.vdf"
  put "$work/opt/cs16-rehlds/hlds_linux"
  put "$work/opt/cs16-regamedll/game.cfg"
  put "$work/opt/cs16-addons/addons/amxmodx/configs/plugins.ini"
  put "$work/opt/match-css/fivestack_match.smx"
  put "$work/opt/teams-sourcemod/fivestack_teams.smx"
  put "$work/opt/match-cs16/fivestack_match.amxx"
  put "$work/opt/csgo-sourcemod/addons/sourcemod/plugins/basebans.smx"
  put "$work/opt/access-sourcemod/fivestack_access.smx"
  put "$work/opt/access-amxmodx/fivestack_access.amxx"
  put "$work/opt/community-sourcemod/fivestack_community.smx"
  put "$work/opt/community-amxmodx/fivestack_community.amxx"
  put "$work/opt/cs16-addons/addons/amxmodx/plugins/admin.amxx"
}

# serve <name> <contents> [bz2]: puts a map on the panel and prints its line.
serve() {
  local file="$web/maps/$1.bsp"
  printf '%s\n' "$2" > "$file"
  if [ -n "${3:-}" ]; then
    bzip2 -f "$file"
    file="$file.bz2"
  fi
  echo "$(sha256sum < "$file" | cut -d' ' -f1) $(stat -c %s "$file") maps/${file##*/}"
}

boot() {
  local maps="$1" files="$2" start="$3" type="${4:-Custom}"
  rm -rf "$work/instance"
  mkdir -p "$work/instance"
  : > "$web/requests"
  env -i PATH="$root/bin:$PATH" WEB="$web" GAME_ID="$game_id" SERVER_TYPE="$type" OLDER_GAMES="true" \
    BASE_SERVER_DIR="$work/base" INSTANCE_SERVER_DIR="$work/instance" \
    GAME_MAPS="$maps" GAME_MAPS_URL="https://panel/fastdl/game" \
    GAME_MAPS_FILES="$(printf '%s\n' "$files" | base64 -w0)" \
    EXTRA_GAME_PARAMS="-maxplayers 10 +map $start" \
    bash "$work/scripts/$setup" > "$work/out" 2>&1 || fail "$setup failed: $(tail -n 3 "$work/out")"
}

requests() {
  wc -l < "$web/requests"
}

for spec in "740 csgo setup-csgo.sh bz2 cfg/mapcycle.txt" \
  "232330 cstrike setup-csgo.sh bz2 cfg/mapcycle.txt" \
  "90 cstrike setup-cs16.sh  mapcycle.txt"; do
  IFS=' ' read -r game_id mod setup packed cycle <<< "$spec"
  if [ -z "$cycle" ]; then
    cycle="$packed"
    packed=""
  fi
  sandbox "$game_id" "$mod"
  mesa="$(serve surf_mesa one "$packed")"
  kitsune="$(serve surf_kitsune two "$packed")"

  echo "$game_id downloads its rotation and plays it in order"
  boot "surf_mesa de_dust2 surf_kitsune" "$mesa
$kitsune" surf_mesa
  [ "$(cat "$game/maps/surf_mesa.bsp")" = "one" ] || fail "surf_mesa is: $(cat "$game/maps/surf_mesa.bsp" 2>&1)"
  [ "$(cat "$game/maps/surf_kitsune.bsp")" = "two" ] || fail "surf_kitsune is missing"
  [ -e "$game/maps/de_dust2.bsp" ] || fail "the game's own map is missing"
  # CS 1.6 reads on from the top after its start map.
  order="surf_mesa
de_dust2
surf_kitsune"
  [ "$game_id" = 90 ] && order="de_dust2
surf_kitsune
surf_mesa"
  [ "$(cat "$game/$cycle")" = "$order" ] || fail "$cycle is: $(cat "$game/$cycle")"
  [ -e "$work/instance/.5stack-start-map" ] && fail "the start map was replaced"
  [ "$(cat "$work/base/$mod/cfg/mapcycle.txt" "$work/base/$mod/mapcycle.txt")" = "valve
valve" ] || fail "the game's own map cycle was changed"
  ls "$own/maps" | grep -q '\.get$\|\.new$\|\.bz2$' && fail "left behind: $(ls "$own/maps")"

  if [ "$game_id" = "740" ]; then
    echo "740 lists the rotation in its map group, not in the server's own file"
    [ "$(grep -o '"[a-z0-9_]*" ""' "$game/maps/mg_public.txt" | tr -d '" \n')" = "surf_mesade_dust2surf_kitsune" ] ||
      fail "mg_public.txt is: $(cat "$game/maps/mg_public.txt")"
    grep -q surf_mesa "$own/maps/mg_public.txt" && fail "the server's own map group was changed"
  fi

  echo "$game_id downloads nothing twice"
  boot "surf_mesa surf_kitsune" "$mesa
$kitsune" surf_mesa
  [ "$(requests)" = 0 ] || fail "asked for: $(cat "$web/requests")"

  echo "$game_id replaces a map changed in the panel or cut short, and drops one that left"
  mesa="$(serve surf_mesa three "$packed")"
  boot "surf_mesa" "$mesa" surf_mesa
  [ "$(cat "$game/maps/surf_mesa.bsp")" = "three" ] || fail "surf_mesa is: $(cat "$game/maps/surf_mesa.bsp")"
  [ -e "$own/maps/surf_kitsune.bsp" ] && fail "surf_kitsune is still there"
  : > "$own/maps/surf_mesa.bsp"
  boot "surf_mesa" "$mesa" surf_mesa
  [ "$(cat "$game/maps/surf_mesa.bsp")" = "three" ] || fail "a cut-short map was kept"
  rm -f "$own/maps/surf_mesa.bsp.own"

  echo "$game_id sets the server's own file aside for the panel's map of that name"
  put "$own/maps/surf_own.bsp" "own"
  put "$own/maps/surf_kitsune.bsp" "own"
  boot "surf_mesa surf_kitsune" "$mesa
$kitsune" surf_mesa
  [ "$(cat "$game/maps/surf_kitsune.bsp")" = "two" ] || fail "players would get another surf_kitsune"
  [ "$(cat "$own/maps/surf_kitsune.bsp.own")" = "own" ] || fail "the server's own file is gone"
  boot "surf_mesa" "$mesa" surf_mesa
  [ -e "$own/maps/surf_own.bsp" ] && [ -e "$own/maps/surf_kitsune.bsp.own" ] || fail "the server's own file was removed"
  [ -e "$own/maps/surf_kitsune.bsp" ] && fail "the panel's map stayed after it left the rotation"
  rm -f "$own/maps/surf_kitsune.bsp.own"

  echo "$game_id never removes a file put in the place of a panel map"
  put "$own/maps/surf_mesa.bsp" "by hand"
  boot "" "" de_dust2
  [ "$(cat "$own/maps/surf_mesa.bsp" 2>&1)" = "by hand" ] || fail "a file put there by hand was removed"
  rm -f "$own/maps/surf_mesa.bsp"

  echo "$game_id keeps the server's own file when the download fails"
  put "$own/maps/surf_kitsune.bsp" "own"
  mv "$web/maps" "$web/away"
  boot "surf_kitsune" "$kitsune" surf_kitsune
  mv "$web/away" "$web/maps"
  [ "$(cat "$game/maps/surf_kitsune.bsp" 2>&1)" = "own" ] || fail "the server's own file was given up"
  rm -f "$own/maps/surf_kitsune.bsp"

  echo "$game_id takes over a file that is already the panel's"
  printf 'two\n' > "$own/maps/surf_kitsune.bsp"
  boot "surf_mesa surf_kitsune" "$mesa
$kitsune" surf_mesa
  [ -e "$own/maps/surf_kitsune.bsp.own" ] && fail "an identical file was set aside"
  boot "surf_mesa" "$mesa" surf_mesa
  [ -e "$own/maps/surf_kitsune.bsp" ] && fail "surf_kitsune is still there"

  echo "$game_id starts on a map it has when the download fails or is damaged"
  rm -f "$web/maps"/surf_kitsune*
  boot "surf_kitsune surf_mesa" "$mesa
$kitsune" surf_kitsune
  [ "$(cat "$work/instance/.5stack-start-map" 2>&1)" = "surf_mesa" ] || fail "it starts on: $(cat "$work/instance/.5stack-start-map" 2>&1)"
  [ "$(cat "$game/$cycle")" = "surf_mesa" ] || fail "$cycle lists a missing map: $(cat "$game/$cycle")"
  serve surf_kitsune other "$packed" > /dev/null
  boot "surf_kitsune" "$kitsune" surf_kitsune
  [ -e "$own/maps/surf_kitsune.bsp" ] && fail "a file that is not the panel's was kept"
  [ "$(cat "$work/instance/.5stack-start-map" 2>&1)" = "de_dust2" ] || fail "it does not fall back to de_dust2"

  echo "$game_id refuses a path outside maps"
  boot "" "$(printf 'a%.0s' {1..64}) 5 maps/../../evil.bsp" de_dust2
  [ "$(requests)" = 0 ] || fail "asked for: $(cat "$web/requests")"

  echo "$game_id without a rotation keeps the game's map cycle"
  boot "" "" de_dust2
  [ "$(cat "$game/$cycle")" = "valve" ] || fail "$cycle is: $(cat "$game/$cycle")"
  [ -e "$own/maps/surf_mesa.bsp" ] && fail "a map that left the rotation is still there"

  echo "$game_id downloads nothing for a match"
  boot "surf_mesa" "$mesa" de_dust2 Ranked
  [ "$(requests)" = 0 ] || fail "asked for: $(cat "$web/requests")"
done

if [ "$failures" -gt 0 ]; then
  echo "$failures failure(s)" >&2
  exit 1
fi

echo "all passed"
