#!/bin/bash
# Tests for each setup script on a dedicated server, whose node game files and
# node plugins are mounted read-only.
# Run: bash shared/scripts/test/read-only-base.test.sh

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

snapshot() {
  if [ ! -d "$1" ]; then
    return 0
  fi

  (
    cd "$1" || exit 1
    find . -print | LC_ALL=C sort | while IFS= read -r path; do
      if [ -L "$path" ]; then
        printf '%s -> %s\n' "$path" "$(readlink "$path")"
      elif [ -f "$path" ]; then
        printf '%s %s\n' "$path" "$(cksum < "$path")"
      else
        printf '%s/\n' "$path"
      fi
    done
  )
}

# Root ignores chmod, so a read-only mount is stood in for by the check itself;
# anything written into the base or node plugins still shows in the snapshots.
prepare() {
  local setup="$1" mode="$2"

  mkdir -p "$work/scripts" "$work/instance" "$work/opt/custom-plugins" "$work/opt/server-cfg"
  sed "s#/opt/#${work}/opt/#g" "$REPO_DIR/$setup" > "$work/scripts/setup.sh"
  sed "s#/opt/#${work}/opt/#g" "$REPO_DIR/shared/scripts/util.sh" > "$work/scripts/util.sh"
  cp "$REPO_DIR/shared/scripts/game.sh" "$work/scripts/game.sh"

  if [ "$mode" = "read-only" ]; then
    printf '\nbase_server_writable() {\n  return 1\n}\n' >> "$work/scripts/util.sh"
  fi

  echo "{}" > "$work/opt/server-cfg/core.json"
  echo '{"CommandPrefixes": ["!"], "CommandSilentPrefixes": ["/"]}' > "$work/opt/server-cfg/core.jsonc"
  touch "$work/opt/server-cfg/mg_public.txt" "$work/opt/server-cfg/public.server.cfg"
}

cs2_fixture() {
  local setup="$1" mode="$2" variant="$3"
  work="$root/$(basename "$(dirname "$(dirname "$setup")")")-$mode-$variant"
  prepare "$setup" "$mode"

  local game="$work/base/game"
  mkdir -p "$game/csgo/cfg" "$game/csgo/maps" "$game/csgo/resource/overviews" "$game/bin/linuxsteamrt64"
  echo "hostname base" > "$game/csgo/cfg/server.cfg"
  printf '\t\t\tGame_LowViolence\tcsgo_lv\n\t\t\tGame\tcsgo\n' > "$game/csgo/gameinfo.gi"
  printf '"GameInfo"\n{\n}\n' > "$game/csgo/gameinfo_branchspecific.gi"
  echo "ClientVersion=1" > "$game/csgo/steam.inf"
  echo "dust2" > "$game/csgo/maps/de_dust2.vpk"
  echo "dust2 overview" > "$game/csgo/resource/overviews/de_dust2.txt"
  echo "cs2" > "$game/bin/linuxsteamrt64/cs2"

  if [ "$variant" = "workshop" ]; then
    mkdir -p "$game/bin/linuxsteamrt64/steamapps/workshop/content/730/123"
    echo "acf" > "$game/bin/linuxsteamrt64/steamapps/workshop/appworkshop_730.acf"
    echo "map" > "$game/bin/linuxsteamrt64/steamapps/workshop/content/730/123/123.vpk"
  fi

  mkdir -p \
    "$work/opt/addons/swiftlys2/configs" \
    "$work/opt/addons/swiftlys2/plugins" \
    "$work/opt/addons/counterstrikesharp/configs" \
    "$work/opt/addons/counterstrikesharp/plugins" \
    "$work/opt/node-plugins/addons/swiftlys2/plugins/NodePlugin" \
    "$work/opt/node-plugins/addons/counterstrikesharp/plugins/NodePlugin" \
    "$work/opt/node-plugins/resource/overviews"
  echo "dll" > "$work/opt/node-plugins/addons/swiftlys2/plugins/NodePlugin/NodePlugin.dll"
  echo "dll" > "$work/opt/node-plugins/addons/counterstrikesharp/plugins/NodePlugin/NodePlugin.dll"
  echo "node" > "$work/opt/node-plugins/resource/node.txt"
  echo "node overview" > "$work/opt/node-plugins/resource/overviews/de_node.txt"
}

csgo_fixture() {
  local mode="$1" variant="$2"
  work="$root/csgo-$mode-$variant"
  prepare "shared/scripts/setup-csgo.sh" "$mode"

  mkdir -p "$work/base/csgo/cfg" "$work/base/csgo/maps" "$work/base/bin"
  echo "hostname base" > "$work/base/csgo/cfg/server.cfg"
  echo "appID=730" > "$work/base/csgo/steam.inf"
  echo "srcds" > "$work/base/srcds_linux"
  echo "engine" > "$work/base/bin/engine.so"

  if [ "$variant" = "workshop" ]; then
    mkdir -p "$work/base/bin/linuxsteamrt64/steamapps/workshop"
    echo "acf" > "$work/base/bin/linuxsteamrt64/steamapps/workshop/appworkshop_730.acf"
  fi

  mkdir -p \
    "$work/opt/csgo-sourcemod/cfg/sourcemod" \
    "$work/opt/csgo-sourcemod/addons/sourcemod/configs" \
    "$work/opt/csgo-metamod/addons/metamod" \
    "$work/opt/csgo-no-lobby-reservation/addons/sourcemod/plugins"
}

run() {
  local own="$1"
  shift

  snapshot "$work/base" > "$work/base.before"
  snapshot "$work/opt/node-plugins" > "$work/node-plugins.before"

  env -i PATH="$PATH" \
    BASE_SERVER_DIR="$work/base" \
    INSTANCE_SERVER_DIR="$work/instance" \
    CUSTOM_PLUGINS_DIR="$own" \
    "$@" bash "$work/scripts/setup.sh" > "$work/log" 2>&1
  status=$?

  snapshot "$work/base" > "$work/base.after"
  snapshot "$work/opt/node-plugins" > "$work/node-plugins.after"
}

# A restart is a new container: the instance is gone, the mounts are not.
restart() {
  rm -rf "$work/instance"
  mkdir -p "$work/instance"
  run "$@"
}

assert_started() {
  if [ "$status" -ne 0 ]; then
    fail "$1: setup exited $status, so the server would not start"
  fi
}

assert_untouched() {
  local name="$1" label="$2"

  if ! diff "$work/$name.before" "$work/$name.after" > "$work/$name.diff"; then
    fail "$label: wrote into the read-only $name: $(tr '\n' ' ' < "$work/$name.diff")"
  fi
}

assert_private_steamapps() {
  local steamapps="$1" label="$2"

  if [ -L "$steamapps" ] || [ ! -d "$steamapps" ]; then
    fail "$label: steamapps is not a real directory of the server's own"
    return
  fi

  if [ ! -w "$steamapps" ]; then
    fail "$label: steamapps is not writable"
  fi

  if [ -n "$(ls -A "$steamapps")" ]; then
    fail "$label: steamapps is not empty: $(ls -A "$steamapps" | tr '\n' ' ')"
  fi
}

assert_own_steamapps() {
  local steamapps="$1" own="$2" label="$3"

  if [ ! -L "$steamapps" ] || [ ! "$steamapps" -ef "$own/.steamapps" ]; then
    fail "$label: steamapps is not the server's own .steamapps"
    return
  fi

  if [ ! -w "$steamapps" ]; then
    fail "$label: steamapps is not writable"
  fi
}

assert_shared_steamapps() {
  local steamapps="$1" base_steamapps="$2" label="$3"

  if [ ! -d "$base_steamapps" ]; then
    fail "$label: steamapps was not created in the node's game files"
  fi

  if [ ! -L "$steamapps" ] || [ ! "$steamapps" -ef "$base_steamapps" ]; then
    fail "$label: steamapps is not the node's shared one"
  fi
}

for setup in apps/swiftly/scripts/setup.sh apps/counterstrikesharp/scripts/setup.sh; do
  image="$(basename "$(dirname "$(dirname "$setup")")")"
  steamapps="game/bin/linuxsteamrt64/steamapps"

  echo "$image setup.sh starts on read-only game files without writing into them"
  cs2_fixture "$setup" read-only none
  own="$work/opt/custom-plugins"
  run "$own" SERVER_TYPE=Casual
  assert_started "$image"
  assert_untouched base "$image"
  assert_untouched node-plugins "$image"

  echo "$image setup.sh keeps a read-only server's steamapps in its own folder"
  assert_own_steamapps "$work/instance/$steamapps" "$own" "$image"
  echo "map" > "$work/instance/$steamapps/appworkshop_730.acf"
  if [ "$(cat "$own/.steamapps/appworkshop_730.acf" 2>/dev/null)" != "map" ]; then
    fail "$image: a workshop map written to steamapps did not land in the server's own folder"
  fi

  echo "$image setup.sh keeps a read-only server's workshop maps across a restart"
  restart "$own" SERVER_TYPE=Casual
  assert_started "$image"
  assert_own_steamapps "$work/instance/$steamapps" "$own" "$image after a restart"
  if [ "$(cat "$work/instance/$steamapps/appworkshop_730.acf" 2>/dev/null)" != "map" ]; then
    fail "$image: the workshop map was gone after a restart"
  fi
  assert_untouched base "$image after a restart"
  assert_untouched node-plugins "$image after a restart"
  if [ -e "$work/instance/game/csgo/.steamapps" ] || [ -L "$work/instance/game/csgo/.steamapps" ]; then
    fail "$image: the server's .steamapps was linked into game/csgo as a plugin file"
  fi

  echo "$image setup.sh keeps the node's workshop maps out of a read-only server's steamapps"
  cs2_fixture "$setup" read-only workshop
  own="$work/opt/custom-plugins"
  run "$own" SERVER_TYPE=Casual
  assert_started "$image"
  assert_untouched base "$image"
  assert_own_steamapps "$work/instance/$steamapps" "$own" "$image"
  if [ -n "$(ls -A "$own/.steamapps" 2>/dev/null)" ]; then
    fail "$image: the server's .steamapps holds the node's files: $(ls -A "$own/.steamapps" | tr '\n' ' ')"
  fi

  echo "$image setup.sh merges the game files into a node plugin folder without writing into it"
  assert_untouched node-plugins "$image"
  for file in resource/node.txt resource/overviews/de_node.txt resource/overviews/de_dust2.txt; do
    if [ ! -f "$work/instance/game/csgo/$file" ]; then
      fail "$image: game/csgo/$file is missing from the server"
    fi
  done

  echo "$image setup.sh gives a read-only server with no folder of its own an empty steamapps"
  cs2_fixture "$setup" read-only no-own-folder
  run "$work/missing" SERVER_TYPE=Casual
  assert_started "$image"
  assert_untouched base "$image"
  assert_private_steamapps "$work/instance/$steamapps" "$image"

  echo "$image setup.sh still shares steamapps through writable game files"
  cs2_fixture "$setup" writable none
  run "$work/opt/custom-plugins" SERVER_TYPE=Casual
  assert_started "$image"
  assert_shared_steamapps "$work/instance/$steamapps" "$work/base/$steamapps" "$image"
done

steamapps="bin/linuxsteamrt64/steamapps"

echo "setup-csgo.sh starts on read-only game files without writing into them"
csgo_fixture read-only none
own="$work/opt/custom-plugins"
run "$own"
assert_untouched base "CS:GO"

echo "setup-csgo.sh keeps a read-only server's steamapps in its own folder"
assert_own_steamapps "$work/instance/$steamapps" "$own" "CS:GO"
echo "map" > "$work/instance/$steamapps/appworkshop_730.acf"
if [ "$(cat "$own/.steamapps/appworkshop_730.acf" 2>/dev/null)" != "map" ]; then
  fail "CS:GO: a workshop map written to steamapps did not land in the server's own folder"
fi

echo "setup-csgo.sh keeps a read-only server's workshop maps across a restart"
restart "$own"
assert_own_steamapps "$work/instance/$steamapps" "$own" "CS:GO after a restart"
if [ "$(cat "$work/instance/$steamapps/appworkshop_730.acf" 2>/dev/null)" != "map" ]; then
  fail "CS:GO: the workshop map was gone after a restart"
fi
assert_untouched base "CS:GO after a restart"

echo "setup-csgo.sh keeps the node's workshop maps out of a read-only server's steamapps"
csgo_fixture read-only workshop
own="$work/opt/custom-plugins"
run "$own"
assert_untouched base "CS:GO"
assert_own_steamapps "$work/instance/$steamapps" "$own" "CS:GO"
if [ -n "$(ls -A "$own/.steamapps" 2>/dev/null)" ]; then
  fail "CS:GO: the server's .steamapps holds the node's files: $(ls -A "$own/.steamapps" | tr '\n' ' ')"
fi

echo "setup-csgo.sh gives a read-only server with no folder of its own an empty steamapps"
csgo_fixture read-only no-own-folder
run "$work/missing"
assert_untouched base "CS:GO"
assert_private_steamapps "$work/instance/$steamapps" "CS:GO"

echo "setup-csgo.sh still shares steamapps through writable game files"
csgo_fixture writable none
run "$work/opt/custom-plugins"
assert_shared_steamapps "$work/instance/$steamapps" "$work/base/$steamapps" "CS:GO"

if [ "$failures" -gt 0 ]; then
  echo "$failures failure(s)" >&2
  exit 1
fi

echo "all passed"
