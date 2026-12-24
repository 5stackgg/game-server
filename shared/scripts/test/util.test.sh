#!/bin/bash
# Regression tests for the managed-plugin helpers in util.sh.
# Run: bash shared/scripts/test/util.test.sh

set -u

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "${SCRIPT_DIR}/../util.sh"

failures=0
workdir=""

fail() {
  echo "  FAIL: $1" >&2
  failures=$((failures + 1))
}

assert_equals() {
  if [ "$1" != "$2" ]; then
    fail "$3 (expected '$2', got '$1')"
  fi
}

assert_missing() {
  if [ -e "$1" ]; then
    fail "$2"
  fi
}

setup() {
  workdir="$(mktemp -d)"

  # Stands in for /opt/5stack/custom-plugins: managed installs and hand-placed
  # files share this one directory now, which is what the index exists to tell
  # apart.
  mkdir -p "$workdir/plugins/addons/swiftlys2/configs/plugins/Existing"
  echo "SHARED-ORIGINAL" > "$workdir/plugins/addons/swiftlys2/configs/plugins/Existing/config.jsonc"

  mkdir -p "$workdir/plugins/addons/swiftlys2/plugins/InventorySimulator"
  echo "INVSIM" > "$workdir/plugins/addons/swiftlys2/plugins/InventorySimulator/InventorySimulator.dll"

  mkdir -p "$workdir/plugins/addons/swiftlys2/plugins/Retakes"
  echo "RETAKES" > "$workdir/plugins/addons/swiftlys2/plugins/Retakes/Retakes.dll"

  # Absent from the index: dropped in by hand, so it always loads.
  mkdir -p "$workdir/plugins/addons/swiftlys2/plugins/HandPlaced"
  echo "HAND" > "$workdir/plugins/addons/swiftlys2/plugins/HandPlaced/HandPlaced.dll"

  mkdir -p "$workdir/plugins/.5stack-plugins"
  printf 'inventory-simulator\t3.1.0\taddons/swiftlys2/plugins/InventorySimulator/InventorySimulator.dll\n' \
    > "$workdir/plugins/.5stack-plugins/index"
  printf 'retakes\t1.2.0\taddons/swiftlys2/plugins/Retakes/Retakes.dll\n' \
    >> "$workdir/plugins/.5stack-plugins/index"

  # The instance starts with a directory symlink pointing back at the shared
  # volume, which is the shape that used to let a later pass write through it
  # and mutate node-wide state. Only this one directory is pre-linked -- linking
  # the whole tree up front would mask whether link_plugins gates anything.
  mkdir -p "$workdir/instance/game/csgo/addons/swiftlys2"
  ln -s "$workdir/plugins/addons/swiftlys2/configs" \
    "$workdir/instance/game/csgo/addons/swiftlys2/configs"
}

teardown() {
  if [ -n "$workdir" ]; then
    rm -rf "$workdir"
  fi
}

echo "link_plugins links a managed plugin the mode selected"
setup
ENABLED_PLUGINS="inventory-simulator@3.1.0" \
  link_plugins "$workdir/plugins" "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_equals "$(cat "$workdir/instance/game/csgo/addons/swiftlys2/plugins/InventorySimulator/InventorySimulator.dll")" \
  "INVSIM" "selected plugin was not linked"
teardown

# The whole reason the index exists: a ranked match must not inherit whatever
# happens to be installed on the node.
echo "link_plugins leaves out a managed plugin the mode did not select"
setup
ENABLED_PLUGINS="inventory-simulator@3.1.0" \
  link_plugins "$workdir/plugins" "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_missing "$workdir/instance/game/csgo/addons/swiftlys2/plugins/Retakes/Retakes.dll" \
  "unselected plugin was linked anyway"
# An empty plugin directory is still a directory the runtime scans and warns
# about, so a fully gated plugin should leave nothing behind at all.
assert_missing "$workdir/instance/game/csgo/addons/swiftlys2/plugins/Retakes" \
  "gated plugin left an empty directory behind"
teardown

echo "link_plugins still links a plugin the node updated after the server was built"
setup
ENABLED_PLUGINS="inventory-simulator@3.0.0" \
  link_plugins "$workdir/plugins" "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_equals "$(cat "$workdir/instance/game/csgo/addons/swiftlys2/plugins/InventorySimulator/InventorySimulator.dll" 2>/dev/null)" \
  "INVSIM" "a plugin named at an older version than the node has was not linked"
assert_missing "$workdir/instance/game/csgo/addons/swiftlys2/plugins/Retakes/Retakes.dll" \
  "unselected plugin was linked anyway"
teardown

echo "link_plugins does not link a plugin whose slug is only part of an enabled one"
for enabled in "retakes-allocator@1.2.0" "pro-retakes@1.2.0"; do
  setup
  ENABLED_PLUGINS="$enabled" \
    link_plugins "$workdir/plugins" "$workdir/instance/game/csgo" > /dev/null 2>&1
  assert_missing "$workdir/instance/game/csgo/addons/swiftlys2/plugins/Retakes/Retakes.dll" \
    "retakes was linked because $enabled contains its slug"
  teardown
done

# The CS:GO and CS:S releases of one plugin ship the same paths.
echo "link_plugins links a file an unselected plugin also ships"
for enabled in inventory-simulator retakes; do
  setup
  shared="addons/swiftlys2/plugins/Shared.dll"
  echo "SHARED" > "$workdir/plugins/$shared"
  printf 'inventory-simulator\t3.1.0\t%s\nretakes\t1.2.0\t%s\n' "$shared" "$shared" \
    >> "$workdir/plugins/.5stack-plugins/index"
  ENABLED_PLUGINS="$enabled@1.0.0" \
    link_plugins "$workdir/plugins" "$workdir/instance/game/csgo" > /dev/null 2>&1
  assert_equals "$(cat "$workdir/instance/game/csgo/$shared" 2>/dev/null)" \
    "SHARED" "the file $enabled shares with an unselected plugin was not linked"
  ENABLED_PLUGINS="other@1.0.0"
  assert_equals "$(plugin_skip_list "$workdir/plugins" | grep -cxF "$shared")" "1" \
    "a file no selected plugin ships was not left out exactly once"
  unset ENABLED_PLUGINS
  teardown
done

echo "link_plugins links nothing managed when no mode is selected"
setup
ENABLED_PLUGINS="" \
  link_plugins "$workdir/plugins" "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_missing "$workdir/instance/game/csgo/addons/swiftlys2/plugins/InventorySimulator/InventorySimulator.dll" \
  "managed plugin linked with no mode selected"
assert_missing "$workdir/instance/game/csgo/addons/swiftlys2/plugins/Retakes/Retakes.dll" \
  "managed plugin linked with no mode selected"
teardown

# Anything absent from the index predates managed installs or was placed by
# hand. It has always loaded and must keep loading.
echo "link_plugins always links a hand-placed plugin"
setup
ENABLED_PLUGINS="" \
  link_plugins "$workdir/plugins" "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_equals "$(cat "$workdir/instance/game/csgo/addons/swiftlys2/plugins/HandPlaced/HandPlaced.dll")" \
  "HAND" "hand-placed plugin was not linked"
teardown

echo "link_plugins keeps its own bookkeeping out of the game directory"
setup
ENABLED_PLUGINS="inventory-simulator@3.1.0" \
  link_plugins "$workdir/plugins" "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_missing "$workdir/instance/game/csgo/.5stack-plugins" \
  "plugin index was linked into the game directory"
teardown

echo "link_plugins never writes back through a directory symlink"
setup
ENABLED_PLUGINS="inventory-simulator@3.1.0" \
  link_plugins "$workdir/plugins" "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_equals "$(cat "$workdir/plugins/addons/swiftlys2/configs/plugins/Existing/config.jsonc")" \
  "SHARED-ORIGINAL" "wrote through a directory symlink into the shared volume"
teardown

# A dedicated server mounts its own directory at /opt/custom-plugins and the
# node's at /opt/node-plugins. Its own copy has to win, or installing something
# node-wide would silently replace a file an operator put on one server.
echo "link_plugins lets a server's own copy win over the node-wide one"
setup
mkdir -p "$workdir/server-plugins/addons/swiftlys2/plugins/HandPlaced"
echo "SERVER-OWN" > "$workdir/server-plugins/addons/swiftlys2/plugins/HandPlaced/HandPlaced.dll"
ENABLED_PLUGINS="inventory-simulator@3.1.0" \
  link_plugins "$workdir/server-plugins" "$workdir/instance/game/csgo" > /dev/null 2>&1
ENABLED_PLUGINS="inventory-simulator@3.1.0" \
  link_plugins "$workdir/plugins" "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_equals "$(cat "$workdir/instance/game/csgo/addons/swiftlys2/plugins/HandPlaced/HandPlaced.dll")" \
  "SERVER-OWN" "node-wide copy overrode the server's own"
assert_equals "$(cat "$workdir/instance/game/csgo/addons/swiftlys2/plugins/InventorySimulator/InventorySimulator.dll")" \
  "INVSIM" "node-wide plugin did not reach the dedicated server"
teardown

# A plugin writes its own config on first load, inside the running server. That
# has to land on the node volume or it is lost when the pod goes away and is
# regenerated from scratch every match. Before managed installs this worked
# because whole directories were symlinked out; it must keep working.
echo "link_plugins lets a plugin's runtime config reach the node volume"
setup
ENABLED_PLUGINS="inventory-simulator@3.1.0" \
  link_plugins "$workdir/plugins" "$workdir/instance/game/csgo" > /dev/null 2>&1
echo "WRITTEN-AT-RUNTIME" \
  > "$workdir/instance/game/csgo/addons/swiftlys2/configs/plugins/Existing/generated.jsonc"
assert_equals "$(cat "$workdir/plugins/addons/swiftlys2/configs/plugins/Existing/generated.jsonc" 2>/dev/null)" \
  "WRITTEN-AT-RUNTIME" "runtime config did not reach the node volume"
teardown

echo "link_plugins lets a plugin create a new config directory on the node"
setup
ENABLED_PLUGINS="inventory-simulator@3.1.0" \
  link_plugins "$workdir/plugins" "$workdir/instance/game/csgo" > /dev/null 2>&1
mkdir -p "$workdir/instance/game/csgo/addons/swiftlys2/configs/plugins/Fresh"
echo "NEW-PLUGIN-CONFIG" \
  > "$workdir/instance/game/csgo/addons/swiftlys2/configs/plugins/Fresh/config.jsonc"
assert_equals "$(cat "$workdir/plugins/addons/swiftlys2/configs/plugins/Fresh/config.jsonc" 2>/dev/null)" \
  "NEW-PLUGIN-CONFIG" "a new plugin config directory did not reach the node volume"
teardown

echo "write_plugin_configs keeps per-match config inside the instance"
setup
PLUGIN_CONFIGS="$(printf '%s' '{"addons/swiftlys2/configs/plugins/Existing/config.jsonc":"PER-MATCH"}' | base64)" \
  write_plugin_configs "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_equals "$(cat "$workdir/instance/game/csgo/addons/swiftlys2/configs/plugins/Existing/config.jsonc")" \
  "PER-MATCH" "instance did not receive the override"
assert_equals "$(cat "$workdir/plugins/addons/swiftlys2/configs/plugins/Existing/config.jsonc")" \
  "SHARED-ORIGINAL" "per-match config leaked onto the shared node volume"
teardown

# On a dedicated server $workdir/plugins is the server's own directory and the
# node-wide volume sits at /opt/node-plugins, so the file belongs on the
# server's disk, where its Files tab shows it.
echo "write_plugin_configs writes into a dedicated server's own directory"
setup
mkdir -p "$workdir/node-plugins"
NODE_PLUGINS_DIR="$workdir/node-plugins" CUSTOM_PLUGINS_DIR="$workdir/plugins" \
  PLUGIN_CONFIGS="$(printf '%s' '{"addons/swiftlys2/configs/plugins/Deathmatch/modes.json":"[]"}' | base64)" \
  write_plugin_configs "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_equals "$(cat "$workdir/plugins/addons/swiftlys2/configs/plugins/Deathmatch/modes.json" 2>/dev/null)" \
  "[]" "the file did not reach the dedicated server's own directory"
echo "WRITTEN-AT-RUNTIME" \
  > "$workdir/instance/game/csgo/addons/swiftlys2/configs/plugins/Existing/generated.jsonc"
assert_equals "$(cat "$workdir/plugins/addons/swiftlys2/configs/plugins/Existing/generated.jsonc" 2>/dev/null)" \
  "WRITTEN-AT-RUNTIME" "a plugin's runtime config stopped reaching the server's directory"
teardown

# Only a dedicated server has the node's volume at /opt/node-plugins. Without
# it, /opt/custom-plugins is the node-wide volume and has to stay untouched.
echo "write_plugin_configs keeps a match server's file off the node volume"
setup
NODE_PLUGINS_DIR="$workdir/no-node-plugins" CUSTOM_PLUGINS_DIR="$workdir/plugins" \
  PLUGIN_CONFIGS="$(printf '%s' '{"addons/swiftlys2/configs/plugins/Existing/config.jsonc":"PER-MATCH"}' | base64)" \
  write_plugin_configs "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_equals "$(cat "$workdir/plugins/addons/swiftlys2/configs/plugins/Existing/config.jsonc")" \
  "SHARED-ORIGINAL" "a match server's config was written onto the node volume"
teardown

# A plugin can ship a file at the path the panel writes. Linked in from the
# node's copy, writing through the link would change it for the whole node.
echo "write_plugin_configs never writes through a file linked from the node"
setup
mkdir -p "$workdir/node-plugins/addons/swiftlys2/configs/plugins/Shipped"
echo "NODE-COPY" > "$workdir/node-plugins/addons/swiftlys2/configs/plugins/Shipped/config.jsonc"
mkdir -p "$workdir/plugins/addons/swiftlys2/configs/plugins/Shipped"
ln -s "$workdir/node-plugins/addons/swiftlys2/configs/plugins/Shipped/config.jsonc" \
  "$workdir/plugins/addons/swiftlys2/configs/plugins/Shipped/config.jsonc"
NODE_PLUGINS_DIR="$workdir/node-plugins" CUSTOM_PLUGINS_DIR="$workdir/plugins" \
  PLUGIN_CONFIGS="$(printf '%s' '{"addons/swiftlys2/configs/plugins/Shipped/config.jsonc":"THIS-SERVER"}' | base64)" \
  write_plugin_configs "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_equals "$(cat "$workdir/node-plugins/addons/swiftlys2/configs/plugins/Shipped/config.jsonc")" \
  "NODE-COPY" "the panel's file was written into the node's copy"
assert_equals "$(cat "$workdir/plugins/addons/swiftlys2/configs/plugins/Shipped/config.jsonc")" \
  "THIS-SERVER" "the server did not get the panel's file"
teardown

# Linking plugins is not writing a file: it still splits a gated directory out
# of the server's own disk instead of planting node links there.
echo "link_plugins still copies a gated directory on a dedicated server"
setup
mkdir -p "$workdir/node-plugins"
printf 'retakes\t1.2.0\taddons/swiftlys2/configs/plugins/Existing/config.jsonc\n' \
  >> "$workdir/plugins/.5stack-plugins/index"
NODE_PLUGINS_DIR="$workdir/node-plugins" CUSTOM_PLUGINS_DIR="$workdir/plugins" \
  ENABLED_PLUGINS="inventory-simulator@3.1.0" \
  link_plugins "$workdir/plugins" "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_equals "$([ -L "$workdir/instance/game/csgo/addons/swiftlys2/configs" ] && echo link || echo dir)" \
  "dir" "a gated directory was left linked to the server's disk"
teardown

metamod_line="                        Game    csgo/addons/metamod"
swiftlys2_line="                        Game    csgo/addons/swiftlys2"

# Valve's file is CRLF; the loader lines setup.sh adds are not.
gameinfo_sample() {
  printf '"GameInfo"\r\n{\r\n\tFileSystem\r\n\t{\r\n\t\tSearchPaths\r\n\t\t{\r\n\t\t\tGame_LowViolence\tcsgo_lv\r\n%s\n\t\t\tGame\tcsgo\r\n\t\t}\r\n\t}\r\n}\r\n' "$swiftlys2_line" \
    > "$workdir/gameinfo.gi"
}

loader_order() {
  grep -n 'csgo/addons/\(metamod\|swiftlys2\)' "$workdir/gameinfo.gi" | sed 's/:.*addons\//:/' | tr '\n' ' '
}

echo "place_metamod_loader puts Metamod directly above SwiftlyS2"
setup
gameinfo_sample
place_metamod_loader "$workdir/gameinfo.gi" "$swiftlys2_line" "true" > /dev/null
assert_equals "$(loader_order)" "8:metamod 9:swiftlys2 " "Metamod is not the line right above SwiftlyS2"
assert_equals "$(grep -cFx "$metamod_line" "$workdir/gameinfo.gi")" "1" "the Metamod line is not exactly 5Stack's"
assert_equals "$(grep -c $'\r$' "$workdir/gameinfo.gi")" "11" "Valve's own lines lost their CRLF"
teardown

echo "place_metamod_loader adds it once across boots"
setup
gameinfo_sample
place_metamod_loader "$workdir/gameinfo.gi" "$swiftlys2_line" "true" > /dev/null
place_metamod_loader "$workdir/gameinfo.gi" "$swiftlys2_line" "true" > /dev/null
assert_equals "$(loader_order)" "8:metamod 9:swiftlys2 " "a second boot moved or doubled the Metamod line"
teardown

# Where CSS compatibility mode used to put it, below SwiftlyS2, Metamod never loads.
echo "place_metamod_loader moves a Metamod line found below SwiftlyS2"
setup
gameinfo_sample
sed -i "$(grep -nFx "$swiftlys2_line" "$workdir/gameinfo.gi" | cut -d: -f1)a\\$metamod_line" "$workdir/gameinfo.gi"
place_metamod_loader "$workdir/gameinfo.gi" "$swiftlys2_line" "true" > /dev/null
assert_equals "$(loader_order)" "8:metamod 9:swiftlys2 " "a Metamod line below SwiftlyS2 was left there"
teardown

echo "place_metamod_loader leaves a server that does not want Metamod alone"
setup
gameinfo_sample
cp "$workdir/gameinfo.gi" "$workdir/before.gi"
place_metamod_loader "$workdir/gameinfo.gi" "$swiftlys2_line" "false" > /dev/null
assert_equals "$(cmp -s "$workdir/gameinfo.gi" "$workdir/before.gi" && echo same || echo changed)" "same" \
  "a server without Metamod had its gameinfo.gi changed"
teardown

metamod_plugin_setup() {
  setup
  mkdir -p "$workdir/plugins/addons/metamod" "$workdir/plugins/addons/cs2ac/bin/linuxsteamrt64" "$workdir/plugins/cfg"
  echo '"Metamod Plugin" {}' > "$workdir/plugins/addons/metamod/cs2ac.vdf"
  echo "SO" > "$workdir/plugins/addons/cs2ac/bin/linuxsteamrt64/cs2ac.so"
  echo "cs2ac_enabled 1" > "$workdir/plugins/cfg/cs2ac.cfg"
  for file in addons/metamod/cs2ac.vdf addons/cs2ac/bin/linuxsteamrt64/cs2ac.so cfg/cs2ac.cfg; do
    printf 'zerolag-ac\t1.0.14\t%s\n' "$file" >> "$workdir/plugins/.5stack-plugins/index"
  done
  mkdir -p "$workdir/instance/game/csgo/addons/metamod/bin" "$workdir/instance/game/csgo/cfg"
  echo "" > "$workdir/instance/game/csgo/addons/metamod/metaplugins.ini"
}

echo "a Metamod plugin the mode loads links its .vdf next to Metamod"
metamod_plugin_setup
ENABLED_PLUGINS="zerolag-ac@1.0.14" \
  link_plugins "$workdir/plugins" "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_equals "$(cat "$workdir/instance/game/csgo/addons/metamod/cs2ac.vdf" 2>/dev/null)" '"Metamod Plugin" {}' \
  "the enabled plugin's .vdf did not link into addons/metamod"
assert_equals "$(cat "$workdir/instance/game/csgo/addons/metamod/metaplugins.ini" 2>/dev/null)" "" \
  "Metamod's own file was replaced"
assert_equals "$(cat "$workdir/instance/game/csgo/addons/cs2ac/bin/linuxsteamrt64/cs2ac.so" 2>/dev/null)" "SO" \
  "the enabled plugin's binary did not link"
assert_equals "$(cat "$workdir/instance/game/csgo/cfg/cs2ac.cfg" 2>/dev/null)" "cs2ac_enabled 1" \
  "the enabled plugin's cfg did not link"
teardown

echo "a Metamod plugin the mode leaves out links nothing"
metamod_plugin_setup
ENABLED_PLUGINS="inventory-simulator@3.1.0" \
  link_plugins "$workdir/plugins" "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_missing "$workdir/instance/game/csgo/addons/metamod/cs2ac.vdf" "a plugin the mode left out still linked its .vdf"
assert_missing "$workdir/instance/game/csgo/addons/cs2ac" "a plugin the mode left out still linked its binary"
teardown

echo "the SwiftlyS2 setup.sh installs Metamod before any plugin links, and only when asked"
sw_setup="${SCRIPT_DIR}/../../../apps/swiftly/scripts/setup.sh"
metamod_copy_line="$(grep -n 'cp -r "/opt/addons-metamod/\." ' "$sw_setup" | head -n 1 | cut -d: -f1)"
first_link_line="$(grep -n '^[[:space:]]*link_plugins ' "$sw_setup" | head -n 1 | cut -d: -f1)"
if [ -z "$metamod_copy_line" ] || [ -z "$first_link_line" ] || [ "$metamod_copy_line" -ge "$first_link_line" ]; then
  fail "addons/metamod must exist before plugins link (copy line '${metamod_copy_line}', first link line '${first_link_line}')"
fi
assert_equals "$(grep -c '^if \[ "\$ENABLE_METAMOD" = "true" \] && \[ "\$ENABLE_CSS_COMPAT" != "true" \]' "$sw_setup")" "1" \
  "the SwiftlyS2 setup.sh copies Metamod without ENABLE_METAMOD"
assert_equals "$(grep -c '^place_metamod_loader "\$gameinfo_path" "\$new_line" "\$metamod_wanted"' "$sw_setup")" "1" \
  "the SwiftlyS2 setup.sh never places the Metamod loader"

database_jsonc() { printf '%s' "$workdir/instance/game/csgo/addons/swiftlys2/configs/database.jsonc"; }

echo "write_plugin_configs fills a plugin database password from its env var"
setup
PLUGIN_DATABASE_PASSWORD_ARENAS="0123abcd" \
  PLUGIN_CONFIGS="$(jq -cn '{"addons/swiftlys2/configs/database.jsonc": "{\"pass\": \"${PLUGIN_DATABASE_PASSWORD_ARENAS}\"}"}' | base64)" \
  write_plugin_configs "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_equals "$(jq -r '.pass' "$(database_jsonc)" 2>/dev/null)" "0123abcd" \
  "the password placeholder was not filled"
teardown

echo "write_plugin_configs JSON-escapes a password with quotes and backslashes"
setup
PLUGIN_DATABASE_PASSWORD_ARENAS='a"b\c' \
  PLUGIN_CONFIGS="$(jq -cn '{"addons/swiftlys2/configs/database.jsonc": "{\"pass\": \"${PLUGIN_DATABASE_PASSWORD_ARENAS}\"}"}' | base64)" \
  write_plugin_configs "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_equals "$(jq -r '.pass' "$(database_jsonc)" 2>/dev/null)" 'a"b\c' \
  "the filled password did not survive as one JSON string"
teardown

echo "write_plugin_configs leaves any other \${...} in a config as written"
setup
HOME_DIR="should-not-appear" PLUGIN_DATABASE_PASSWORD_ARENAS="secret" \
  PLUGIN_CONFIGS="$(jq -cn '{"addons/swiftlys2/configs/plugins/Existing/config.jsonc": "${HOME_DIR} ${PLUGIN_DATABASE_PASSWORD_arenas} $PLUGIN_DATABASE_PASSWORD_ARENAS"}' | base64)" \
  write_plugin_configs "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_equals "$(cat "$workdir/instance/game/csgo/addons/swiftlys2/configs/plugins/Existing/config.jsonc")" \
  '${HOME_DIR} ${PLUGIN_DATABASE_PASSWORD_arenas} $PLUGIN_DATABASE_PASSWORD_ARENAS' \
  "something other than a plugin database placeholder was replaced"
teardown

echo "write_plugin_configs names a missing password, keeps its placeholder and writes the other files"
setup
output="$(PLUGIN_DATABASE_PASSWORD_RANKS="ranks-secret" \
  PLUGIN_CONFIGS="$(jq -cn '{"addons/swiftlys2/configs/database.jsonc": "{\"a\": \"${PLUGIN_DATABASE_PASSWORD_ARENAS}\", \"r\": \"${PLUGIN_DATABASE_PASSWORD_RANKS}\"}", "addons/swiftlys2/configs/plugins/Existing/config.jsonc": "OTHER"}' | base64)" \
  write_plugin_configs "$workdir/instance/game/csgo" 2>&1)"
case "$output" in
  *"needs PLUGIN_DATABASE_PASSWORD_ARENAS, which is not set"*) ;;
  *) fail "the missing password's variable was not named" ;;
esac
case "$output" in
  *"ranks-secret"*) fail "a password value reached the log" ;;
esac
assert_equals "$(jq -r '.a' "$(database_jsonc)" 2>/dev/null)" '${PLUGIN_DATABASE_PASSWORD_ARENAS}' \
  "the unset placeholder did not stay as written"
assert_equals "$(jq -r '.r' "$(database_jsonc)" 2>/dev/null)" "ranks-secret" \
  "the set password next to it was not filled"
assert_equals "$(cat "$workdir/instance/game/csgo/addons/swiftlys2/configs/plugins/Existing/config.jsonc")" \
  "OTHER" "another file was not written"
teardown

echo "write_plugin_configs refuses absolute and traversal paths"
setup
output="$(PLUGIN_CONFIGS="$(printf '%s' '{"/etc/passwd":"x","../escape":"y"}' | base64)" \
  write_plugin_configs "$workdir/instance/game/csgo" 2>&1)"
case "$output" in
  *"refusing unsafe path /etc/passwd"*) ;;
  *) fail "absolute path was not refused" ;;
esac
case "$output" in
  *"refusing unsafe path ../escape"*) ;;
  *) fail "traversal path was not refused" ;;
esac
assert_missing "$workdir/escape" "traversal path escaped the instance"
teardown

echo "write_plugin_configs tolerates malformed input"
setup
PLUGIN_CONFIGS="not-base64!!" write_plugin_configs "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_equals "$?" "0" "invalid base64 should not abort setup"
PLUGIN_CONFIGS="$(printf '%s' 'not json' | base64)" \
  write_plugin_configs "$workdir/instance/game/csgo" > /dev/null 2>&1
assert_equals "$?" "0" "invalid JSON should not abort setup"
teardown

shipped_core_jsonc="${SCRIPT_DIR}/../../../apps/swiftly/cfg/core.jsonc"
node_core_jsonc() { printf '%s' "$workdir/plugins/addons/swiftlys2/configs/core.jsonc"; }
instance_core_jsonc() { printf '%s' "$workdir/instance/game/csgo/addons/swiftlys2/configs/core.jsonc"; }

echo "ensure_command_prefix adds . to a node core.jsonc that only has !"
setup
printf '{\n  "CommandPrefixes": ["!"],\n  "CommandSilentPrefixes": ["/"]\n}\n' > "$(node_core_jsonc)"
ensure_command_prefix "$(instance_core_jsonc)" "CommandPrefixes" "." "!" > /dev/null 2>&1
assert_equals "$?" "0" "ensure_command_prefix should succeed"
assert_equals "$(jq -c '.CommandPrefixes' "$(node_core_jsonc)" 2>/dev/null)" '[".","!"]' \
  "node core.jsonc did not gain the . prefix"
if [ ! -L "$workdir/instance/game/csgo/addons/swiftlys2/configs" ]; then
  fail "configs directory is no longer a symlink onto the node volume"
fi
teardown

echo "ensure_command_prefix is idempotent"
setup
printf '{\n  "CommandPrefixes": ["!"]\n}\n' > "$(node_core_jsonc)"
ensure_command_prefix "$(instance_core_jsonc)" "CommandPrefixes" "." "!" > /dev/null 2>&1
first_run="$(cat "$(node_core_jsonc)")"
ensure_command_prefix "$(instance_core_jsonc)" "CommandPrefixes" "." "!" > /dev/null 2>&1
assert_equals "$(jq -c '.CommandPrefixes' "$(node_core_jsonc)" 2>/dev/null)" '[".","!"]' \
  "second run duplicated a prefix"
assert_equals "$(cat "$(node_core_jsonc)")" "$first_run" "second run rewrote an already-correct file"
teardown

echo "ensure_command_prefix leaves the shipped core.jsonc byte-for-byte alone"
setup
cp "$shipped_core_jsonc" "$(node_core_jsonc)"
ensure_command_prefix "$(instance_core_jsonc)" "CommandPrefixes" "." "!" > /dev/null 2>&1
ensure_command_prefix "$(instance_core_jsonc)" "CommandSilentPrefixes" "/" "/" > /dev/null 2>&1
assert_equals "$(cat "$(node_core_jsonc)")" "$(cat "$shipped_core_jsonc")" \
  "an already-correct commented core.jsonc was rewritten"
teardown

echo "ensure_command_prefix fixes a commented core.jsonc without losing other keys"
setup
grep -v '^[[:space:]]*"\.",$' "$shipped_core_jsonc" > "$(node_core_jsonc)"
ensure_command_prefix "$(instance_core_jsonc)" "CommandPrefixes" "." "!" > /dev/null 2>&1
assert_equals "$(jq -c '.CommandPrefixes' "$(node_core_jsonc)" 2>/dev/null)" '[".","!"]' \
  "commented core.jsonc did not gain the . prefix"
assert_equals "$(jq -c '.CommandSilentPrefixes' "$(node_core_jsonc)" 2>/dev/null)" '["/"]' \
  "silent prefixes were lost"
assert_equals "$(jq -r '.FollowCS2ServerGuidelines' "$(node_core_jsonc)" 2>/dev/null)" "true" \
  "FollowCS2ServerGuidelines was lost"
assert_equals "$(jq -r '.Menu.ItemsPerPage' "$(node_core_jsonc)" 2>/dev/null)" "5" \
  "Menu.ItemsPerPage was lost"
assert_equals "$(jq -r '.Menu.NavigationPrefix' "$(node_core_jsonc)" 2>/dev/null)" "➤" \
  "Menu.NavigationPrefix was mangled"
assert_equals "$(jq -r '.CS2ServerGuidelines' "$(node_core_jsonc)" 2>/dev/null)" \
  "https://blog.counter-strike.net/index.php/server_guidelines/" \
  "a // inside a string value was treated as a comment"
teardown

echo "ensure_command_prefix keeps the runtime default when the key is missing"
setup
printf '{\n  "Language": "en"\n}\n' > "$(node_core_jsonc)"
ensure_command_prefix "$(instance_core_jsonc)" "CommandPrefixes" "." "!" > /dev/null 2>&1
ensure_command_prefix "$(instance_core_jsonc)" "CommandSilentPrefixes" "/" "/" > /dev/null 2>&1
assert_equals "$(jq -c '.CommandPrefixes' "$(node_core_jsonc)" 2>/dev/null)" '[".","!"]' \
  "missing CommandPrefixes did not keep the runtime's ! alongside ."
assert_equals "$(jq -c '.CommandSilentPrefixes' "$(node_core_jsonc)" 2>/dev/null)" '["/"]' \
  "missing CommandSilentPrefixes was not filled"
assert_equals "$(jq -r '.Language' "$(node_core_jsonc)" 2>/dev/null)" "en" "Language was lost"
teardown

echo "ensure_command_prefix leaves a malformed core.jsonc untouched"
setup
printf '{\n  "CommandPrefixes": ["!"], // trailing\n' > "$(node_core_jsonc)"
malformed="$(cat "$(node_core_jsonc)")"
output="$(ensure_command_prefix "$(instance_core_jsonc)" "CommandPrefixes" "." "!" 2>&1)"
assert_equals "$?" "0" "a malformed core.jsonc should not abort setup"
assert_equals "$(cat "$(node_core_jsonc)")" "$malformed" "a malformed core.jsonc was modified"
case "$output" in
  *"CommandPrefixes"*) ;;
  *) fail "a malformed core.jsonc was skipped without a warning" ;;
esac
teardown

echo "ensure_command_prefix swaps the node core.jsonc in whole, keeping its mode"
setup
printf '{\n  "CommandPrefixes": ["!"]\n}\n' > "$(node_core_jsonc)"
chmod 644 "$(node_core_jsonc)"
original_inode="$(ls -i "$(node_core_jsonc)" | awk '{print $1}')"
exec 3< "$(node_core_jsonc)"
ensure_command_prefix "$(instance_core_jsonc)" "CommandPrefixes" "." "!" > /dev/null 2>&1
assert_equals "$(cat <&3)" "$(printf '{\n  "CommandPrefixes": ["!"]\n}')" \
  "a reader holding the old core.jsonc saw it rewritten underneath it"
exec 3<&-
if [ "$(ls -i "$(node_core_jsonc)" | awk '{print $1}')" = "$original_inode" ]; then
  fail "core.jsonc was rewritten in place instead of replaced"
fi
assert_equals "$(ls -l "$(node_core_jsonc)" | cut -c2-10)" "rw-r--r--" "core.jsonc lost its mode"
assert_equals "$(ls -A "$workdir/plugins/addons/swiftlys2/configs" | grep -c '^\.core\.jsonc\.')" "0" \
  "a staged core.jsonc was left behind"
teardown

valve_branchspecific() { printf '%s' "$workdir/serverfiles/gameinfo_branchspecific.gi"; }
instance_branchspecific() { printf '%s' "$workdir/instance/game/csgo/gameinfo_branchspecific.gi"; }

# Trimmed from what CS2 build 2000922 ships, CRLF and all.
setup_branchspecific() {
  mkdir -p "$workdir/serverfiles"
  printf '"GameInfo"\r\n{\r\n\tFileSystem\r\n\t{\r\n\t\tForceFixedAppIds\t1\r\n\t\tSteamAppId\t\t\t730\r\n\t}\r\n\r\n\tConVars\r\n\t{\r\n\t\t"cl_usesocketsforloopback" "0"\r\n\t}\r\n}\r\n' \
    > "$(valve_branchspecific)"
  ln -s "$(valve_branchspecific)" "$(instance_branchspecific)"
}

echo "enable_steam_relay keeps Valve's app id and adds the relay settings"
setup
setup_branchspecific
enable_steam_relay "$(instance_branchspecific)"
assert_equals "$(grep -c 'SteamAppId' "$(instance_branchspecific)")" "1" "SteamAppId 730 was lost"
assert_equals "$(grep -c 'ConVars' "$(instance_branchspecific)")" "1" "a second ConVars block was added"
assert_equals "$(grep -A2 'ConVars' "$(instance_branchspecific)" | grep -c '"net_p2p_listen_dedicated" "1"')" "1" \
  "net_p2p_listen_dedicated is not in the ConVars block"
assert_equals "$(grep -c '"CreateListenSocketP2P" "2"' "$(instance_branchspecific)")" "1" "CreateListenSocketP2P was not set"
teardown

echo "enable_steam_relay never writes through to the node's game files"
setup
setup_branchspecific
original="$(cat "$(valve_branchspecific)")"
enable_steam_relay "$(instance_branchspecific)"
assert_equals "$(cat "$(valve_branchspecific)")" "$original" "the node's gameinfo_branchspecific.gi was modified"
if [ -L "$(instance_branchspecific)" ]; then
  fail "the instance file is still a symlink onto the node's game files"
fi
teardown

echo "enable_steam_relay adds a ConVars block when Valve ships none"
setup
mkdir -p "$workdir/serverfiles"
printf '"GameInfo"\n{\n}\n' > "$(valve_branchspecific)"
ln -s "$(valve_branchspecific)" "$(instance_branchspecific)"
enable_steam_relay "$(instance_branchspecific)"
assert_equals "$(grep -A2 'ConVars' "$(instance_branchspecific)" | grep -c '"net_p2p_listen_dedicated" "1"')" "1" \
  "net_p2p_listen_dedicated was not added"
teardown

addons_manager_config() {
  printf '%s' "$workdir/instance/game/csgo/addons/swiftlys2/configs/plugins/AddonsManager/config.jsonc"
}

echo "workshop_addon_ids keeps each workshop id once, in the order given"
assert_equals "$(workshop_addon_ids "3791548068" "100,3791548068,,200" "" 2>/dev/null | tr '\n' ' ')" \
  "3791548068 100 200 " "the ids were not deduplicated in order"

# AddonsManager validates its config on start and drops all of it over one bad
# entry, so nothing that is not a bare number may reach it.
echo "workshop_addon_ids drops anything that is not a bare workshop id"
assert_equals "$(workshop_addon_ids '100,"200",3 4,*,https://x/?id=5' 2>/dev/null | tr '\n' ' ')" \
  "100 " "a malformed id was passed through"
case "$(workshop_addon_ids '"200"' 2>&1 >/dev/null)" in
  *"'\"200\"' is not a workshop id"*) ;;
  *) fail "a malformed id was dropped without saying so" ;;
esac

echo "enable_addons_manager links AddonsManager and serves exactly the ids given"
setup
mkdir -p "$workdir/addons-manager/AddonsManager"
ADDONS_MANAGER_DIR="$workdir/addons-manager/AddonsManager" \
  NODE_PLUGINS_DIR="$workdir/no-node-plugins" CUSTOM_PLUGINS_DIR="$workdir/plugins" \
  enable_addons_manager "$workdir/instance/game/csgo" 100 200 > /dev/null 2>&1
assert_equals "$(readlink "$workdir/instance/game/csgo/addons/swiftlys2/plugins/AddonsManager")" \
  "$workdir/addons-manager/AddonsManager" "AddonsManager was not linked into the server"
assert_equals "$(jq -c '.Main' "$(addons_manager_config)" 2>/dev/null)" \
  '{"Addons":["100","200"],"RedownloadAddonOnMount":true}' "the config does not serve the ids given"
assert_missing "$workdir/plugins/addons/swiftlys2/configs/plugins/AddonsManager" \
  "one server's addons were written onto the node volume"
teardown

echo "enable_addons_manager replaces what an earlier boot served"
setup
mkdir -p "$workdir/addons-manager/AddonsManager"
ADDONS_MANAGER_DIR="$workdir/addons-manager/AddonsManager" \
  NODE_PLUGINS_DIR="$workdir/no-node-plugins" CUSTOM_PLUGINS_DIR="$workdir/plugins" \
  enable_addons_manager "$workdir/instance/game/csgo" 100 200 > /dev/null 2>&1
ADDONS_MANAGER_DIR="$workdir/addons-manager/AddonsManager" \
  NODE_PLUGINS_DIR="$workdir/no-node-plugins" CUSTOM_PLUGINS_DIR="$workdir/plugins" \
  enable_addons_manager "$workdir/instance/game/csgo" 300 > /dev/null 2>&1
assert_equals "$(jq -c '.Main.Addons' "$(addons_manager_config)" 2>/dev/null)" '["300"]' \
  "an earlier boot's addons were still served"
teardown

echo "enable_addons_manager leaves the server alone in an image without AddonsManager"
setup
ADDONS_MANAGER_DIR="$workdir/no-addons-manager" \
  enable_addons_manager "$workdir/instance/game/csgo" 100 > /dev/null 2>&1
assert_equals "$?" "0" "a missing AddonsManager should not abort setup"
assert_missing "$workdir/instance/game/csgo/addons/swiftlys2/plugins/AddonsManager" \
  "a link to a missing AddonsManager was planted"
assert_missing "$(addons_manager_config)" "a config was written for a plugin that is not there"
teardown

ice_line='net_option P2P_Transport_ICE_Enable 0'

# The public server.cfg is only seeded when missing, so one seeded before the
# line existed has to be given it on boot.
echo "ensure_p2p_ice_disabled adds the line to a server.cfg seeded before it"
setup
printf 'sv_hibernate_when_empty 1\nmapgroup mg_public\n' > "$workdir/server.cfg"
ensure_p2p_ice_disabled "$workdir/server.cfg" > /dev/null 2>&1
assert_equals "$(cat "$workdir/server.cfg")" "$(printf 'sv_hibernate_when_empty 1\nmapgroup mg_public\n%s' "$ice_line")" \
  "the line was not appended after the existing cvars"
teardown

echo "ensure_p2p_ice_disabled keeps a last line that has no newline"
setup
printf 'sv_hibernate_when_empty 1\nmapgroup mg_public' > "$workdir/server.cfg"
ensure_p2p_ice_disabled "$workdir/server.cfg" > /dev/null 2>&1
assert_equals "$(grep -cx 'mapgroup mg_public' "$workdir/server.cfg")" "1" "the last cvar was joined onto the new line"
assert_equals "$(grep -cx "$ice_line" "$workdir/server.cfg")" "1" "the line was not added on a line of its own"
teardown

echo "ensure_p2p_ice_disabled adds it once across boots"
setup
printf 'mapgroup mg_public\n' > "$workdir/server.cfg"
ensure_p2p_ice_disabled "$workdir/server.cfg" > /dev/null 2>&1
ensure_p2p_ice_disabled "$workdir/server.cfg" > /dev/null 2>&1
assert_equals "$(grep -c 'P2P_Transport_ICE_Enable' "$workdir/server.cfg")" "1" "a second boot added it again"
teardown

echo "ensure_p2p_ice_disabled leaves an admin's own setting alone"
setup
printf 'mapgroup mg_public\nnet_option P2P_Transport_ICE_Enable -1\n' > "$workdir/server.cfg"
original="$(cat "$workdir/server.cfg")"
ensure_p2p_ice_disabled "$workdir/server.cfg" > /dev/null 2>&1
assert_equals "$(cat "$workdir/server.cfg")" "$original" "an admin's -1 was overridden"
teardown

echo "ensure_p2p_ice_disabled creates no server.cfg of its own"
setup
ensure_p2p_ice_disabled "$workdir/server.cfg" > /dev/null 2>&1
assert_equals "$?" "0" "a missing server.cfg should not abort setup"
assert_missing "$workdir/server.cfg" "a server.cfg was created"
teardown

echo "every CS2 setup.sh gives the public server.cfg the line, and CS:GO's does not"
for setup in "${SCRIPT_DIR}/../../../apps/counterstrikesharp/scripts/setup.sh" "${SCRIPT_DIR}/../../../apps/swiftly/scripts/setup.sh"; do
  assert_equals "$(grep -cx '  ensure_p2p_ice_disabled "/opt/custom-plugins/cfg/server.cfg"' "$setup")" "1" \
    "$(basename "$(dirname "$(dirname "$setup")")") setup.sh never adds the line to an existing server.cfg"
done
assert_equals "$(grep -c 'ensure_p2p_ice_disabled' "${SCRIPT_DIR}/../setup-csgo.sh")" "0" \
  "setup-csgo.sh adds a command CS:GO does not have"

if [ "$failures" -gt 0 ]; then
  echo "$failures assertion(s) failed" >&2
  exit 1
fi

echo "all util.sh tests passed"
