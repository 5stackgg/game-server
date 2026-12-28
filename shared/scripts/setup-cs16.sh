#!/bin/bash

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "${SCRIPT_DIR}/util.sh"
export GAME_ID=90
source "${SCRIPT_DIR}/game.sh"

echo "---Setup ${GAME_NAME} (${GAME_ID})---"

game="${INSTANCE_SERVER_DIR}/${GAME_DIR}"
own="/opt/custom-plugins"
node="${NODE_PLUGINS_DIR:-/opt/node-plugins}"

if [ ! -e /opt/cs16-rehlds/hlds_linux ] || [ ! -e /opt/access-amxmodx/fivestack_access.amxx ]; then
  echo "This game server release has no CS 1.6 files. Update the game server plugin." >&2
  exit 1
fi

mkdir -p "$game" "$own/${GAME_MOD}/configs" "$own/${GAME_MOD}/data/vault"

# ReHLDS and ReGameDLL replace Valve's engine and game library, and Metamod
# loads AMX Mod X. Copied first: nothing below replaces a file already there.
cp -R /opt/cs16-rehlds/. "$INSTANCE_SERVER_DIR"
cp -R /opt/cs16-regamedll/. "$game"
cp -R /opt/cs16-addons/. "$game"
chmod +x "$INSTANCE_SERVER_DIR/hlds_linux"

sed 's#^gamedll_linux .*#gamedll_linux "addons/metamod/metamod_i386.so"#' \
  "$BASE_SERVER_DIR/${GAME_DIR}/liblist.gam" > "$game/liblist.gam"

# ReGameDLL runs its game.cfg on every map, the engine its server.cfg only on
# the first: without this a map change undoes the server's own cvars.
echo "exec server.cfg" >> "$game/game.cfg"

# "status" tells players the address the machine's name leads to, which can be
# the node's own, hidden behind a player tunnel. Kubernetes mounts the file, so
# it is written in place.
hosts="${HOSTS_FILE:-/etc/hosts}"
if others="$(cat "$hosts")" && [ -n "$others" ]; then
  printf '127.0.1.1 %s\n%s\n' "$(hostname)" "$others" > "$hosts"
else
  echo "could not read $hosts, left as it is"
fi

# A match is run by one plugin and the panel. Its files stay in the instance:
# the servers a match can be given share the node's folder.
if [ "$SERVER_TYPE" = "Ranked" ]; then
  cp "/opt/server-cfg/cs16/ranked.server.cfg" "$game/server.cfg"
  cp "/opt/match-cs16/fivestack_match.amxx" "$game/${GAME_MOD}/plugins/"
  echo "fivestack_match.amxx" > "$game/${GAME_MOD}/configs/plugins.ini"
  cp -rsn "$own/." "$game"
  rm -f "$game/${GAME_MOD}/configs"/plugins-*.ini
  cp -rsn "$BASE_SERVER_DIR/." "$INSTANCE_SERVER_DIR"
  exit 0
fi

# Who may join and moderate, from the panel. After the game's admin plugin,
# which it adds to. The other one tells the panel about chat and stats.
cp "/opt/access-amxmodx/fivestack_access.amxx" "/opt/community-amxmodx/fivestack_community.amxx" "$game/${GAME_MOD}/plugins/"

if [ ! -e "$own/server.cfg" ]; then
  cp "/opt/server-cfg/cs16/public.server.cfg" "$own/server.cfg"
fi

# The game decides at start whether it can have bots, and has no profiles for
# them. None join until the server sets a bot_quota.
echo 'bot_enable "1"' >> "$game/game_init.cfg"
if [ ! -e "$own/BotProfile.db" ]; then
  cp "/opt/server-cfg/cs16/BotProfile.db" "$game/BotProfile.db"
fi

# Only what is missing, so the server keeps its edits (admins, plugins).
cp -rn "$game/${GAME_MOD}/configs/." "$own/${GAME_MOD}/configs"

sync_game_maps "$own"
maps="$(playable_game_maps "$own")"
set_start_map "$own" "$maps"
if [ -n "$maps" ]; then
  # The game reads on from the top after its start map, which is the first here.
  { sed 1d <<< "$maps"; head -n 1 <<< "$maps"; } > "$game/mapcycle.txt"
fi

# Real directories with linked files, unlike create_symlinks: a server's own
# models or sounds share their folders with the game's.
cp -rsn "$own/." "$game"

# The access plugin lets in nobody but the panel's list, and nobody at all until
# it has it. After the server's own files, which can hold copies of these two.
rm -f "$game/${GAME_MOD}/data/5stack-restricted" "$game/${GAME_MOD}/data/5stack-access.txt"
if [ "$ACCESS_RESTRICTED" = "true" ]; then
  mkdir -p "$game/${GAME_MOD}/data"
  touch "$game/${GAME_MOD}/data/5stack-restricted"
fi

# These two outlive the pod.
for dir in configs data/vault; do
  rm -rf "${game:?}/${GAME_MOD}/${dir}"
  ln -s "$own/${GAME_MOD}/${dir}" "$game/${GAME_MOD}/${dir}"
done

restore_sourcemod_configs "$own"
copy_sourcemod_configs "$node" "$own"
link_sourcemod_plugins "$node" "$game"
set_aside_sourcemod_configs "$node" "$own" "$game"
ensure_panel_cfg "$own/server.cfg" "$game/5stack.cfg"
write_plugin_configs "$game"

# AMX Mod X loads only the plugins an ini file lists.
{
  echo "; Written by 5stack on every start: the plugins chosen in the panel"
  echo "fivestack_access.amxx"
  echo "fivestack_community.amxx"
  for plugin in "$game/${GAME_MOD}/plugins"/*.amxx; do
    if [ "$plugin" -ef "$node/${GAME_MOD}/plugins/${plugin##*/}" ]; then
      echo "${plugin##*/}"
    fi
  done
} > "$own/${GAME_MOD}/configs/plugins-5stack.ini"

cp -rsn "$BASE_SERVER_DIR/." "$INSTANCE_SERVER_DIR"

# The first bot on a map makes the game learn it, which holds the server up. The
# file it saves lands in the server's own folder, so it does that once.
mkdir -p "$own/maps"
for map in "$game/maps"/*.bsp; do
  [ -e "$map" ] || continue
  nav="${map##*/}"
  nav="${nav%.bsp}.nav"
  if [ ! -e "$game/maps/$nav" ] && [ ! -L "$game/maps/$nav" ]; then
    ln -s "$own/maps/$nav" "$game/maps/$nav"
  fi
done
