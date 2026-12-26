#!/bin/bash

case "${GAME_ID}" in
  740 | 232330 | 90)
    SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
    SETUP_SCRIPT="setup-csgo.sh"
    [ "${GAME_ID}" = "90" ] && SETUP_SCRIPT="setup-cs16.sh"
    bash "${SCRIPT_DIR}/${SETUP_SCRIPT}"
    exit $?
    ;;
esac

# A practice server runs the practice plugin instead of the match plugin, and
# that plugin only ships in the SwiftlyS2 image. Booted here it would have no
# 5stack plugin deciding who may join, so it refuses to start rather than come
# up open.
if [ "${INSTALL_UTILITY_PRACTICE_PLUGIN:-false}" = "true" ] || [ "$SERVER_TYPE" = "Practice" ]; then
  echo "---Utility Practice: practice servers need the SwiftlyS2 image (game-server-sw); refusing to start---" >&2
  exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "${SCRIPT_DIR}/util.sh"

echo "---Setup Non Synlinkable Files and Directories---"

make_directories=(
  "game/csgo/cfg"
  "game/csgo/addons"
  "game/csgo/maps/soundcache"
  "game/csgo/logs"
  "game/bin/linuxsteamrt64"
)

create_directories "$INSTANCE_SERVER_DIR" "${make_directories[@]}"

cp -R "$BASE_SERVER_DIR/game/csgo/cfg" "$INSTANCE_SERVER_DIR/game/csgo"
rm "$INSTANCE_SERVER_DIR/game/csgo/cfg/server.cfg"

if base_server_writable && [ ! -d "$BASE_SERVER_DIR/game/bin/linuxsteamrt64/steamapps" ]; then
    mkdir -p "$BASE_SERVER_DIR/game/bin/linuxsteamrt64/steamapps"
fi

for file in "$BASE_SERVER_DIR/game/bin/linuxsteamrt64"/*; do
    if [ -f "$file" ]; then
        cp "$file" "$INSTANCE_SERVER_DIR/game/bin/linuxsteamrt64/"
    elif [ -d "$file" ]; then
        if [[ "$file" != *"steamapps"* ]]; then
            cp -R "$file" "$INSTANCE_SERVER_DIR/game/bin/linuxsteamrt64/"
        fi
    fi
done

echo "---Install Addons---"
cp -r "/opt/addons" "${INSTANCE_SERVER_DIR}/game/csgo"

echo "---Create Symbolic Links---"

if [ "$SERVER_TYPE" = "Ranked" ]; then
  cp "/opt/server-cfg/ranked.server.cfg" "$INSTANCE_SERVER_DIR/game/csgo/cfg/server.cfg"
  # Never a match server: it is started for its match and stopped after it.
  if [ "$HIBERNATE_WHEN_EMPTY" = "true" ] && [ -z "$MATCH_ID" ]; then
    sed -i 's/^sv_hibernate_when_empty.*/sv_hibernate_when_empty 1/' "$INSTANCE_SERVER_DIR/game/csgo/cfg/server.cfg"
  fi
  cp "/opt/server-cfg/5stack.competitive.cfg" "$INSTANCE_SERVER_DIR/game/csgo/cfg"
  cp "/opt/server-cfg/5stack.duel.cfg" "$INSTANCE_SERVER_DIR/game/csgo/cfg"
  cp "/opt/server-cfg/5stack.knife.cfg" "$INSTANCE_SERVER_DIR/game/csgo/cfg"
  cp "/opt/server-cfg/5stack.lan.cfg" "$INSTANCE_SERVER_DIR/game/csgo/cfg"
  cp "/opt/server-cfg/5stack.rush.cfg" "$INSTANCE_SERVER_DIR/game/csgo/cfg"
  cp "/opt/server-cfg/5stack.warmup.cfg" "$INSTANCE_SERVER_DIR/game/csgo/cfg"
  cp "/opt/server-cfg/5stack.wingman.cfg" "$INSTANCE_SERVER_DIR/game/csgo/cfg"
fi

if [ ! -d "/opt/custom-plugins/addons/counterstrikesharp/configs" ]; then
  mkdir -p "/opt/custom-plugins/addons/counterstrikesharp/configs"
fi

if [ -d "${INSTANCE_SERVER_DIR}/game/csgo/addons/counterstrikesharp/configs" ]; then
  if [ "$(ls -A "${INSTANCE_SERVER_DIR}/game/csgo/addons/counterstrikesharp/configs")" ]; then
    cp -r "${INSTANCE_SERVER_DIR}/game/csgo/addons/counterstrikesharp/configs/." "/opt/custom-plugins/addons/counterstrikesharp/configs"
  fi
  rm -rf "${INSTANCE_SERVER_DIR}/game/csgo/addons/counterstrikesharp/configs"
fi

ln -s "/opt/custom-plugins/addons/counterstrikesharp/configs" "${INSTANCE_SERVER_DIR}/game/csgo/addons/counterstrikesharp/configs"

# Public-server treatment: every installed custom plugin gets symlinked in,
# which is what "load on every match" is meant to gate.
if [ "$SERVER_TYPE" != "Ranked" ]; then
  if [ ! -d "/opt/custom-plugins" ]; then
    mkdir -p "/opt/custom-plugins"
  fi

  if [ ! -d "/opt/custom-plugins/maps" ]; then
    mkdir -p "/opt/custom-plugins/maps"
  fi

  if [ ! -e "/opt/custom-plugins/maps/mg_public.txt" ]; then
    cp "/opt/server-cfg/mg_public.txt" "/opt/custom-plugins/maps/mg_public.txt"
  fi

  if [ ! -d "/opt/custom-plugins/cfg" ]; then
    mkdir -p "/opt/custom-plugins/cfg"
  fi

  if [ ! -e "/opt/custom-plugins/cfg/server.cfg" ]; then
    cp "/opt/server-cfg/public.server.cfg" "/opt/custom-plugins/cfg/server.cfg"
  fi

  ensure_p2p_ice_disabled "/opt/custom-plugins/cfg/server.cfg"

  if [ ! -e "/opt/custom-plugins/addons/counterstrikesharp/configs/core.json" ]; then
    cp "/opt/server-cfg/core.json" "/opt/custom-plugins/addons/counterstrikesharp/configs/core.json"
  fi

  link_plugins "/opt/custom-plugins" "${INSTANCE_SERVER_DIR}/game/csgo"

  # Only mounted for a dedicated server, whose /opt/custom-plugins is its own
  # directory rather than the node's. Linked second so anything the server
  # carries itself wins over the node-wide copy.
  link_plugins "/opt/node-plugins" "${INSTANCE_SERVER_DIR}/game/csgo"
fi

if [ "${AUTOLOAD_PLUGINS:-false}" = "true" ]; then
  echo "---Install Custom Plugins---"
  link_plugins "/opt/custom-plugins" "${INSTANCE_SERVER_DIR}/game/csgo"

  # Only mounted for a dedicated server, whose /opt/custom-plugins is its own
  # directory rather than the node's. Linked second so anything the server
  # carries itself wins over the node-wide copy.
  link_plugins "/opt/node-plugins" "${INSTANCE_SERVER_DIR}/game/csgo"


  if [ -e "/opt/custom-plugins/addons/counterstrikesharp/gamedata/gamedata.json" ]; then
    echo "---Install Custom Gamedata---"
    rm "${INSTANCE_SERVER_DIR}/game/csgo/addons/counterstrikesharp/gamedata/gamedata.json"  
    cp "/opt/custom-plugins/addons/counterstrikesharp/gamedata/gamedata.json" "${INSTANCE_SERVER_DIR}/game/csgo/addons/counterstrikesharp/gamedata/gamedata.json"
  fi
fi

create_symlinks "$BASE_SERVER_DIR" "$INSTANCE_SERVER_DIR"
private_steamapps "$INSTANCE_SERVER_DIR/game/bin/linuxsteamrt64/steamapps"

if [ "${INSTALL_5STACK_PLUGIN:-false}" = "true" ]; then
  echo "---Install 5Stack---"
  if [ "${DEV_SWAPPED}" == "1" ]; then
    # css and sw dev builds share the dev volume; each uses its own subfolder
    mkdir -p "/opt/dev/css"
    ln -s "/opt/dev/css" "${INSTANCE_SERVER_DIR}/game/csgo/addons/counterstrikesharp/plugins/FiveStack"
  else
    ln -s "/opt/mod" "${INSTANCE_SERVER_DIR}/game/csgo/addons/counterstrikesharp/plugins/FiveStack"
  fi
fi

# A community server's sanctions: it runs no match plugin, so without this a
# mute or gag set in the panel never reaches it.
if [ "${INSTALL_PLAYER_MANAGEMENT_PLUGIN:-false}" = "true" ]; then
  echo "---Install Player Management---"
  PLAYER_MANAGEMENT_PLUGIN_DIR="${INSTANCE_SERVER_DIR}/game/csgo/addons/counterstrikesharp/plugins/PlayerManagement"
  if [ ! -e "$PLAYER_MANAGEMENT_PLUGIN_DIR" ]; then
    ln -s "/opt/player-management" "$PLAYER_MANAGEMENT_PLUGIN_DIR"
  else
    echo "---Player Management: plugin dir already present, skipping /opt/player-management symlink---"
  fi
fi

if [ ! -e "$INSTANCE_SERVER_DIR/game/csgo/addons/counterstrikesharp/configs/core.json" ]; then
    cp "/opt/server-cfg/core.json" "$INSTANCE_SERVER_DIR/game/csgo/addons/counterstrikesharp/configs"
fi

# Elo ranks and any plugin the panel says needs it both land here: the
# framework refuses the calls they make while this is true, and it can only be
# changed before the server starts.
if [ "$SHOW_ELO_RANKS" = "true" ] || [ "$DISABLE_SERVER_GUIDELINES" = "true" ]; then
    echo "---Disabling CS2 Server Guidelines---"
    core_json="$INSTANCE_SERVER_DIR/game/csgo/addons/counterstrikesharp/configs/core.json"
    sed -i --follow-symlinks 's/"FollowCS2ServerGuidelines"[[:space:]]*:[[:space:]]*true/"FollowCS2ServerGuidelines": false/' "$core_json"
fi

# Workshop addons are served by AddonsManager, which is a SwiftlyS2 plugin and
# only ships in that image. Said out loud so a missing model is not a mystery.
if [ -n "${WORKSHOP_ADDONS:-}" ]; then
    echo "---Workshop Addons: ${WORKSHOP_ADDONS} need AddonsManager, which only the SwiftlyS2 image ships; players will not get them---"
fi

echo "---Check Metamod Install---"
gameinfo_path="${INSTANCE_SERVER_DIR}/game/csgo/gameinfo.gi"
new_line="                        Game    csgo/addons/metamod"

if [ "$RCON_ONLY" = "true" ]; then
    echo "---RCON only: no plugin loads, 5Stack runs the match over RCON---"
elif ! grep -qFx "$new_line" "$gameinfo_path"; then
    echo "---Adding Metamod Loader ---"
    line_number=$(awk '/Game_LowViolence/{print NR; exit}' "$gameinfo_path")
    sed -i "${line_number}a\\$new_line" "$gameinfo_path"
fi

if [ "$STEAM_RELAY" = "true" ]; then
  echo "---Enable Steam Relay---"
  enable_steam_relay "${INSTANCE_SERVER_DIR}/game/csgo/gameinfo_branchspecific.gi"
fi

write_plugin_configs "${INSTANCE_SERVER_DIR}/game/csgo"
