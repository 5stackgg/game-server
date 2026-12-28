#!/bin/bash
# Tests for the server setup-csgo.sh builds for CS:S and setup-cs16.sh for CS 1.6.
# Run: bash shared/scripts/test/setup-css-cs16.test.sh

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
tab="$(printf '\t')"

put() {
  mkdir -p "$(dirname "$1")"
  printf '%s\n' "${2:-stock}" > "$1"
}

sandbox() {
  work="$root/$1"
  mkdir -p "$work/scripts" "$work/instance" "$work/opt/custom-plugins"
  local script
  for script in setup-csgo.sh setup-cs16.sh util.sh game.sh; do
    sed "s#/opt/#${work}/opt/#g" "$REPO_DIR/shared/scripts/$script" > "$work/scripts/$script"
  done
  cp -R "$REPO_DIR/shared/cfg" "$work/opt/server-cfg"
  own="$work/opt/custom-plugins"
  node="$work/opt/node-plugins"
  game="$work/instance/cstrike"
}

run_setup() {
  local script="$1"
  shift
  rm -rf "$work/instance"
  mkdir -p "$work/instance"
  env -i PATH="$PATH" \
    BASE_SERVER_DIR="$work/base" \
    INSTANCE_SERVER_DIR="$work/instance" \
    ENABLED_PLUGINS="wanted@1.0.0" \
    HOSTS_FILE="$work/hosts" \
    "$@" \
    bash "$work/scripts/$script" > "$work/out" 2>&1 || fail "$script failed: $(tail -n 3 "$work/out")"
}

snapshot() {
  (cd "$1" && find . | sort && find . -type f -exec cksum {} + | sort)
}

sandbox css
put "$work/opt/csgo-sourcemod/addons/sourcemod/plugins/basebans.smx"
put "$work/opt/csgo-sourcemod/addons/sourcemod/plugins/basecomm.smx"
put "$work/opt/access-sourcemod/fivestack_access.smx" "access"
put "$work/opt/community-sourcemod/fivestack_community.smx" "community"
put "$work/opt/custom-plugins/addons/sourcemod/plugins/basebans.smx" "own"
put "$work/base/srcds_linux"
put "$work/base/cstrike/steam.inf" "appID=240"
put "$work/base/cstrike/cfg/server.cfg" "valve"
put "$work/base/cstrike/maps/de_dust2.bsp"
put "$work/opt/csgo-sourcemod/cfg/sourcemod/sourcemod.cfg"
put "$work/opt/csgo-sourcemod/addons/sourcemod/configs/admins_simple.ini"
put "$work/opt/csgo-sourcemod/addons/sourcemod/plugins/basecommands.smx"
put "$work/opt/csgo-metamod/addons/metamod.vdf"
put "$work/opt/csgo-metamod/addons/metamod_x64.vdf"
put "$node/addons/sourcemod/plugins/wanted.smx"
put "$node/addons/sourcemod/plugins/unwanted.smx"
put "$node/.5stack-plugins/index" "wanted${tab}1.0.0${tab}addons/sourcemod/plugins/wanted.smx
unwanted${tab}1.0.0${tab}addons/sourcemod/plugins/unwanted.smx"
base_before="$(snapshot "$work/base")"
run_setup setup-csgo.sh GAME_ID=232330 SERVER_TYPE=Custom

echo "CS:S gets the game, Metamod and SourceMod in its own folder"
for file in ../srcds_linux steam.inf maps/de_dust2.bsp addons/metamod.vdf \
  addons/sourcemod/configs/admins_simple.ini cfg/sourcemod/sourcemod.cfg; do
  [ -e "$game/$file" ] || fail "$file is missing"
done
[ -e "$work/instance/csgo" ] && fail "a csgo folder was made"

echo "CS:S gets its own server.cfg, without CS:GO's convars"
cmp -s "$game/cfg/server.cfg" "$REPO_DIR/shared/cfg/css/public.server.cfg" || fail "server.cfg is: $(cat "$game/cfg/server.cfg" 2>&1)"

echo "CS:S keeps its Steam app id and none of CS:GO's extras"
grep -q "appID=240" "$game/steam.inf" || fail "steam.inf is: $(cat "$game/steam.inf")"
[ -e "$own/maps/mg_public.txt" ] && fail "CS:GO's map group file was copied"

echo "CS:S loads the plugins the server asked for"
[ -e "$game/addons/sourcemod/plugins/wanted.smx" ] || fail "wanted.smx is missing"
[ -e "$game/addons/sourcemod/plugins/unwanted.smx" ] && fail "unwanted.smx is there"
[ "$base_before" = "$(snapshot "$work/base")" ] || fail "the CS:S install was changed"

echo "CS:S gets its own copy of a plugin's cfg folder, and the server's files in it win"
put "$node/cfg/wanted/list.txt" "shipped"
put "$node/cfg/wanted/spawns/de_dust2.txt" "shipped"
put "$node/cfg/wanted/spawns/de_nuke.txt" "shipped"
put "$node/cfg/fresh/list.txt" "shipped"
put "$node/cfg/unwanted/list.txt" "shipped"
put "$node/cfg/server.cfg" "from a plugin"
printf '%s\n' "wanted${tab}1.0.0${tab}cfg/wanted/list.txt" \
  "wanted${tab}1.0.0${tab}cfg/wanted/spawns/de_dust2.txt" \
  "wanted${tab}1.0.0${tab}cfg/wanted/spawns/de_nuke.txt" \
  "wanted${tab}1.0.0${tab}cfg/fresh/list.txt" \
  "wanted${tab}1.0.0${tab}cfg/server.cfg" \
  "unwanted${tab}1.0.0${tab}cfg/unwanted/list.txt" >> "$node/.5stack-plugins/index"
put "$own/cfg/wanted/spawns/de_dust2.txt" "own"
node_before="$(snapshot "$node")"
run_setup setup-csgo.sh GAME_ID=232330 SERVER_TYPE=Custom
[ "$(cat "$game/cfg/wanted/list.txt")" = "shipped" ] || fail "the plugin's list is missing"
[ "$(cat "$game/cfg/wanted/spawns/de_nuke.txt")" = "shipped" ] || fail "the plugin's spawns are missing"
[ "$(cat "$game/cfg/wanted/spawns/de_dust2.txt")" = "own" ] || fail "the server's own spawns lost"
[ "$(cat "$game/cfg/fresh/list.txt")" = "shipped" ] || fail "a folder new to the server is missing"
[ -e "$game/cfg/unwanted" ] && fail "a plugin that is off has its cfg folder"
grep -q "from a plugin" "$game/cfg/server.cfg" && fail "a plugin replaced server.cfg"
echo "edited" > "$game/cfg/wanted/spawns/de_nuke.txt"
echo "new" > "$game/cfg/wanted/spawns/de_new.txt"
run_setup setup-csgo.sh GAME_ID=232330 SERVER_TYPE=Custom
[ "$(cat "$game/cfg/wanted/spawns/de_nuke.txt")" = "edited" ] || fail "an edit was lost on a restart"
[ "$(cat "$game/cfg/wanted/spawns/de_new.txt")" = "new" ] || fail "a new file was lost on a restart"
[ "$node_before" = "$(snapshot "$node")" ] || fail "the node's plugins were changed"
rm -rf "$own/cfg/wanted" "$own/cfg/fresh"

echo "CS:S runs the panel's cvars from its server.cfg, also from one the server brought"
[ -f "$game/cfg/5stack.cfg" ] && [ ! -s "$game/cfg/5stack.cfg" ] || fail "there is no empty 5stack.cfg"
printf 'sv_gravity 400' > "$own/cfg/server.cfg"
panel="$(printf '{"cfg/5stack.cfg":"sv_gravity 600\\n"}' | base64 -w0)"
run_setup setup-csgo.sh GAME_ID=232330 SERVER_TYPE=Custom PLUGIN_CONFIGS="$panel"
run_setup setup-csgo.sh GAME_ID=232330 SERVER_TYPE=Custom PLUGIN_CONFIGS="$panel"
[ "$(cat "$game/cfg/server.cfg")" = "sv_gravity 400
exec 5stack.cfg" ] || fail "server.cfg is: $(cat "$game/cfg/server.cfg")"
[ "$(cat "$game/cfg/5stack.cfg")" = "sv_gravity 600" ] || fail "5stack.cfg is: $(cat "$game/cfg/5stack.cfg")"
[ -e "$own/cfg/5stack.cfg" ] && fail "the panel's cvars were kept in the server's own folder"

echo "CS:S lets the panel say who may join and moderate a community server"
[ "$(cat "$game/addons/sourcemod/plugins/fivestack_access.smx")" = "access" ] || fail "the access plugin is missing"
[ "$(cat "$game/addons/sourcemod/plugins/fivestack_community.smx")" = "community" ] || fail "the community plugin is missing"
[ -e "$game/addons/sourcemod/plugins/basebans.smx" ] && fail "bans can be made in the game"
[ -e "$own/addons/sourcemod/plugins/basebans.smx" ] || fail "the server's own basebans.smx was deleted"
[ -e "$game/addons/sourcemod/plugins/basecomm.smx" ] || fail "another SourceMod plugin is missing"

echo "CS:S starts a restricted server closed, and only that one"
[ -e "$game/addons/sourcemod/data/5stack-restricted" ] && fail "an open server starts closed"
run_setup setup-csgo.sh GAME_ID=232330 SERVER_TYPE=Custom ACCESS_RESTRICTED=true
[ -f "$game/addons/sourcemod/data/5stack-restricted" ] || fail "a restricted server starts open"

echo "CS:S runs a match with the match plugin, a community server without it"
put "$work/opt/match-css/fivestack_match.smx" "match"
put "$work/opt/teams-sourcemod/fivestack_teams.smx" "teams"
[ -e "$game/addons/sourcemod/plugins/fivestack_teams.smx" ] && fail "a community server has the teams plugin"
[ -e "$game/addons/sourcemod/plugins/fivestack_match.smx" ] && fail "a community server has the match plugin"
run_setup setup-csgo.sh GAME_ID=232330 SERVER_TYPE=Ranked
[ "$(cat "$game/addons/sourcemod/plugins/fivestack_match.smx")" = "match" ] || fail "the match plugin is missing"
[ "$(cat "$game/addons/sourcemod/plugins/fivestack_teams.smx")" = "teams" ] || fail "the teams plugin is missing"
[ -e "$game/addons/sourcemod/plugins/fivestack_access.smx" ] && fail "a match has the access plugin"
[ -e "$game/addons/sourcemod/plugins/fivestack_community.smx" ] && fail "a match has the community plugin"
cmp -s "$game/cfg/server.cfg" "$REPO_DIR/shared/cfg/css/ranked.server.cfg" || fail "server.cfg is: $(cat "$game/cfg/server.cfg")"

sandbox cs16
put "$work/base/hlds_linux" "valve"
put "$work/base/engine_i486.so" "valve"
put "$work/base/libsteam_api.so" "valve"
put "$work/base/valve/dlls/director.so" "valve"
put "$work/base/valve/halflife.wad" "valve"
put "$work/base/cstrike/liblist.gam" 'game "Counter-Strike"
gamedll "dlls\mp.dll"
gamedll_linux "dlls/cs.so"
secure "1"'
put "$work/base/cstrike/server.cfg" "valve"
put "$work/base/cstrike/dlls/cs.so" "valve"
put "$work/base/cstrike/models/player/gign/gign.mdl" "valve"
put "$work/opt/cs16-rehlds/hlds_linux" "rehlds"
put "$work/opt/cs16-rehlds/engine_i486.so" "rehlds"
put "$work/opt/cs16-rehlds/valve/dlls/director.so" "rehlds"
put "$work/opt/cs16-regamedll/dlls/cs.so" "regamedll"
put "$work/opt/cs16-regamedll/game.cfg" "mp_timelimit 20"
put "$work/opt/cs16-regamedll/game_init.cfg" 'bot_enable "0"'
put "$work/opt/match-cs16/fivestack_match.amxx" "match"
put "$work/opt/access-amxmodx/fivestack_access.amxx" "access"
put "$work/opt/community-amxmodx/fivestack_community.amxx" "community"
mod="$work/opt/cs16-addons/addons"
put "$mod/metamod/metamod_i386.so"
put "$mod/metamod/plugins.ini"
put "$mod/amxmodx/configs/users.ini"
put "$mod/amxmodx/configs/plugins.ini"
put "$mod/amxmodx/plugins/admin.amxx"
put "$node/addons/amxmodx/plugins/wanted.amxx"
put "$node/addons/amxmodx/plugins/unwanted.amxx"
put "$node/addons/amxmodx/configs/wanted.ini" "shipped"
put "$node/addons/amxmodx/configs/plugins-wanted.ini" "wanted.amxx"
put "$node/addons/sourcemod/plugins/other-game.smx"
put "$node/.5stack-plugins/index" "wanted${tab}1.0.0${tab}addons/amxmodx/plugins/wanted.amxx
wanted${tab}1.0.0${tab}addons/amxmodx/configs/wanted.ini
wanted${tab}1.0.0${tab}addons/amxmodx/configs/plugins-wanted.ini
wanted${tab}1.0.0${tab}cfg/amxmodx/wanted.cfg
unwanted${tab}1.0.0${tab}addons/amxmodx/plugins/unwanted.amxx"
put "$node/cfg/amxmodx/wanted.cfg" "shipped"
put "$own/models/player/custom/custom.mdl" "own"
put "$own/addons/amxmodx/configs/users.ini" "my admins"
base_before="$(snapshot "$work/base")"
node_before="$(snapshot "$node")"
printf "127.0.0.1 localhost\n203.0.113.7 %s\n" "$(hostname)" > "$work/hosts"
run_setup setup-cs16.sh GAME_ID=90 SERVER_TYPE=Custom
configs="$game/addons/amxmodx/configs"

echo "CS 1.6 cannot show players the node's own address"
[ "$(grep -iw -- "$(hostname)" "$work/hosts" | head -n 1)" = "127.0.1.1 $(hostname)" ] || fail "the hosts file is: $(cat "$work/hosts")"
grep -qx "127.0.0.1 localhost" "$work/hosts" || fail "the hosts file lost its other lines"
: > "$work/hosts-empty"
run_setup setup-cs16.sh GAME_ID=90 SERVER_TYPE=Custom HOSTS_FILE="$work/hosts-empty"
[ -s "$work/hosts-empty" ] && fail "wrote a hosts file without localhost"
run_setup setup-cs16.sh GAME_ID=90 SERVER_TYPE=Custom

echo "CS 1.6 runs ReHLDS and ReGameDLL over Valve's files"
for file in hlds_linux engine_i486.so valve/dlls/director.so; do
  [ "$(cat "$work/instance/$file")" = "rehlds" ] || fail "$file is not ReHLDS's"
done
[ "$(cat "$game/dlls/cs.so")" = "regamedll" ] || fail "cs.so is not ReGameDLL's"
[ -x "$work/instance/hlds_linux" ] || fail "hlds_linux cannot run"
[ -e "$work/instance/libsteam_api.so" ] && [ -e "$work/instance/valve/halflife.wad" ] || fail "Valve's other files are missing"

echo "CS 1.6 loads Metamod in place of the game library, and stays VAC secured"
grep -qx 'gamedll_linux "addons/metamod/metamod_i386.so"' "$game/liblist.gam" || fail "liblist.gam is: $(cat "$game/liblist.gam")"
grep -qx 'secure "1"' "$game/liblist.gam" || fail "liblist.gam lost its other lines"

echo "CS 1.6 gets our server.cfg, then keeps the server's own"
cmp -s "$game/server.cfg" "$REPO_DIR/shared/cfg/cs16/public.server.cfg" || fail "server.cfg is: $(cat "$game/server.cfg")"

echo "CS 1.6 runs its server.cfg on every map, after ReGameDLL's defaults"
[ "$(cat "$game/game.cfg")" = "mp_timelimit 20
exec server.cfg" ] || fail "game.cfg is: $(cat "$game/game.cfg")"

echo "CS 1.6 can have bots, and has none until a server asks for them"
[ "$(tail -n 1 "$game/game_init.cfg")" = 'bot_enable "1"' ] || fail "game_init.cfg is: $(cat "$game/game_init.cfg")"
cmp -s "$game/BotProfile.db" "$REPO_DIR/shared/cfg/cs16/BotProfile.db" || fail "the bots have no profiles"
grep -rq "bot_quota" "$game/server.cfg" "$game/game_init.cfg" && fail "bots join on their own"

echo "CS 1.6 has the server's own models beside the game's"
[ "$(cat "$game/models/player/custom/custom.mdl")" = "own" ] || fail "the server's own model is missing"
[ "$(cat "$game/models/player/gign/gign.mdl")" = "valve" ] || fail "the game's model is missing"
[ -e "$own/models/player/gign" ] && fail "the game's models were linked into the server's own folder"

echo "CS 1.6 loads the AMX Mod X plugins the server asked for"
[ -e "$game/addons/amxmodx/plugins/wanted.amxx" ] || fail "wanted.amxx is missing"
[ -e "$game/addons/amxmodx/plugins/unwanted.amxx" ] && fail "unwanted.amxx is there"
[ "$(cat "$game/addons/amxmodx/plugins/fivestack_access.amxx")" = "access" ] || fail "the access plugin is missing"
[ "$(cat "$game/addons/amxmodx/plugins/fivestack_community.amxx")" = "community" ] || fail "the community plugin is missing"
[ "$(grep -v '^;' "$configs/plugins-5stack.ini")" = "fivestack_access.amxx
fivestack_community.amxx
wanted.amxx" ] || fail "plugins-5stack.ini is: $(cat "$configs/plugins-5stack.ini")"
[ -e "$configs/plugins-wanted.ini" ] && fail "the plugin's own list would load it twice"
[ -e "$game/addons/sourcemod" ] && fail "a SourceMod plugin was linked"

echo "CS 1.6 follows the node for a plugin's cfg/amxmodx, as SourceMod does for cfg/sourcemod"
[ "$(cat "$game/cfg/amxmodx/wanted.cfg")" = "shipped" ] || fail "cfg/amxmodx/wanted.cfg is missing"
[ -e "$own/cfg/amxmodx/wanted.cfg" ] && fail "cfg/amxmodx/wanted.cfg was copied, so a plugin update would not reach it"

echo "CS 1.6 keeps its configs in the server's own folder"
[ -L "$configs" ] || fail "configs is not a link"
[ "$(cat "$configs/users.ini")" = "my admins" ] || fail "users.ini was replaced"
[ -e "$own/addons/amxmodx/configs/plugins.ini" ] || fail "the stock plugins.ini is missing"
[ "$(cat "$configs/wanted.ini")" = "shipped" ] || fail "the plugin's config is missing"

echo "CS 1.6 writes the panel's plugin settings, and gives the file back when they are cleared"
panel="$(printf '{"addons/amxmodx/configs/wanted.ini":"from the panel\\n"}' | base64 -w0)"
run_setup setup-cs16.sh GAME_ID=90 PLUGIN_CONFIGS="$panel"
[ "$(cat "$configs/wanted.ini")" = "from the panel" ] || fail "wanted.ini is: $(cat "$configs/wanted.ini")"
run_setup setup-cs16.sh GAME_ID=90
[ "$(cat "$configs/wanted.ini")" = "shipped" ] || fail "wanted.ini did not come back: $(cat "$configs/wanted.ini")"

echo "CS 1.6 runs the panel's cvars from its server.cfg, also from one the server brought"
[ -f "$game/5stack.cfg" ] && [ ! -s "$game/5stack.cfg" ] || fail "there is no empty 5stack.cfg"
echo "sv_gravity 400" > "$own/server.cfg"
panel="$(printf '{"5stack.cfg":"sv_gravity 600\\n"}' | base64 -w0)"
run_setup setup-cs16.sh GAME_ID=90 PLUGIN_CONFIGS="$panel"
[ "$(cat "$game/server.cfg")" = "sv_gravity 400
exec 5stack.cfg" ] || fail "server.cfg is: $(cat "$game/server.cfg")"
[ "$(cat "$game/5stack.cfg")" = "sv_gravity 600" ] || fail "5stack.cfg is: $(cat "$game/5stack.cfg")"

echo "CS 1.6 keeps what its bots learned about a map, and the server's own profiles"
put "$own/maps/my_map.bsp"
put "$own/BotProfile.db" "own"
run_setup setup-cs16.sh GAME_ID=90
[ "$(cat "$game/BotProfile.db")" = "own" ] || fail "the server's own profiles were replaced"
[ -e "$own/maps/my_map.nav" ] && fail "the server has a navigation file before any bot"
echo "learned" > "$game/maps/my_map.nav"
[ "$(cat "$own/maps/my_map.nav")" = "learned" ] || fail "what the bots learned is not in the server's own folder"
rm -f "$own/BotProfile.db"
run_setup setup-cs16.sh GAME_ID=90
[ "$(cat "$game/maps/my_map.nav")" = "learned" ] || fail "the bots learn the map again"
rm -f "$own/maps"/my_map.*

echo "CS 1.6 drops a plugin from its list once the server stops asking for it"
run_setup setup-cs16.sh GAME_ID=90 ENABLED_PLUGINS=""
grep -q "wanted" "$configs/plugins-5stack.ini" && fail "plugins-5stack.ini still lists it"

echo "CS 1.6 starts a restricted server closed, and only that one"
data="$game/addons/amxmodx/data"
put "$own/addons/amxmodx/data/5stack-restricted"
put "$own/addons/amxmodx/data/5stack-access.txt" "old 1 0"
run_setup setup-cs16.sh GAME_ID=90
for file in 5stack-restricted 5stack-access.txt; do
  if [ -e "$data/$file" ] || [ -L "$data/$file" ]; then
    fail "an open server starts with $file"
  fi
done
run_setup setup-cs16.sh GAME_ID=90 ACCESS_RESTRICTED=true
[ -f "$data/5stack-restricted" ] && [ ! -L "$data/5stack-restricted" ] || fail "a restricted server starts open"
[ -e "$data/5stack-access.txt" ] && fail "a restricted server starts with a list the panel did not send"
grep -q '"/5stack-restricted"' "$REPO_DIR/apps/access-amxmodx/fivestack_access.sma" || fail "the access plugin reads another file"
rm -f "$own/addons/amxmodx/data"/5stack-*

echo "CS 1.6 says so when the release has no files for it"
mv "$work/opt/cs16-rehlds/hlds_linux" "$work/hlds_linux"
before="$failures"
run_setup setup-cs16.sh GAME_ID=90 2> /dev/null
[ "$failures" -gt "$before" ] && failures="$before" || fail "it started without them"
grep -q "has no CS 1.6 files" "$work/out" || fail "it says: $(cat "$work/out")"
mv "$work/hlds_linux" "$work/opt/cs16-rehlds/hlds_linux"
run_setup setup-cs16.sh GAME_ID=90

echo "CS 1.6 runs a match with one plugin, and writes nothing to the shared folder"
own_before="$(snapshot "$own")"
run_setup setup-cs16.sh GAME_ID=90 SERVER_TYPE=Ranked
grep -q 'bot_enable "1"' "$game/game_init.cfg" && fail "a match can have bots"
configs="$game/addons/amxmodx/configs"
[ -e "$game/addons/amxmodx/plugins/fivestack_access.amxx" ] && fail "a match has the access plugin"
[ -e "$game/addons/amxmodx/plugins/fivestack_community.amxx" ] && fail "a match has the community plugin"
[ "$(cat "$configs/plugins.ini")" = "fivestack_match.amxx" ] || fail "plugins.ini is: $(cat "$configs/plugins.ini")"
[ "$(cat "$game/addons/amxmodx/plugins/fivestack_match.amxx")" = "match" ] || fail "the match plugin is missing"
ls "$configs"/plugins-*.ini > /dev/null 2>&1 && fail "a match loads other plugins: $(ls "$configs"/plugins-*.ini)"
cmp -s "$game/server.cfg" "$REPO_DIR/shared/cfg/cs16/ranked.server.cfg" || fail "server.cfg is: $(cat "$game/server.cfg")"
[ "$(tail -n 1 "$game/game.cfg")" = "exec server.cfg" ] || fail "game.cfg does not run server.cfg"
[ "$own_before" = "$(snapshot "$own")" ] || fail "the shared folder was changed"

[ "$base_before" = "$(snapshot "$work/base")" ] || fail "the CS 1.6 install was changed"
[ "$node_before" = "$(snapshot "$node")" ] || fail "the node's plugins were changed"

if [ "$failures" -gt 0 ]; then
  echo "$failures failure(s)" >&2
  exit 1
fi

echo "all passed"
