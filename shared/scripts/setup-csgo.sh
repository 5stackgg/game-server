#!/bin/bash

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "${SCRIPT_DIR}/util.sh"
export GAME_ID="${GAME_ID:-740}"
source "${SCRIPT_DIR}/game.sh"

# CS:GO and CS:S: the same engine family, SourceMod and folder layout.
echo "---Setup ${GAME_NAME} (${GAME_ID}) - Non Synlinkable Files and Directories---"

# CS:S has its own server configs: it lacks half of the convars in CS:GO's.
SERVER_CFG_DIR="/opt/server-cfg"
[ "$GAME_ID" = "232330" ] && SERVER_CFG_DIR="/opt/server-cfg/css"

# The panel's access list, plugins and maps. A CS:GO server only has them where
# the panel says so, with its older games feature on.
PANEL_EXTRAS="false"
if [ "$SERVER_TYPE" != "Ranked" ] && { [ "$GAME_ID" != "740" ] || [ "$OLDER_GAMES" = "true" ]; }; then
  PANEL_EXTRAS="true"
fi

make_directories=(
  "${GAME_DIR}/cfg"
  "${GAME_DIR}/addons"
  "${GAME_DIR}/maps/soundcache"
  "${GAME_DIR}/logs"
)
[ "$GAME_ID" = "740" ] && make_directories+=("bin/linuxsteamrt64")

create_directories "$INSTANCE_SERVER_DIR" "${make_directories[@]}"

cp -R "$BASE_SERVER_DIR/${GAME_DIR}/cfg" "$INSTANCE_SERVER_DIR/${GAME_DIR}"
rm -f "$INSTANCE_SERVER_DIR/${GAME_DIR}/cfg/server.cfg"

if [ "$GAME_ID" = "740" ] && base_server_writable && [ ! -d "$BASE_SERVER_DIR/bin/linuxsteamrt64/steamapps" ]; then
    mkdir -p "$BASE_SERVER_DIR/bin/linuxsteamrt64/steamapps"
fi

for file in "$BASE_SERVER_DIR/bin/linuxsteamrt64"/*; do
    if [ "$GAME_ID" != "740" ]; then
        break
    elif [ -f "$file" ]; then
        cp "$file" "$INSTANCE_SERVER_DIR/bin/linuxsteamrt64/"
    elif [ -d "$file" ]; then
        if [[ "$file" != *"steamapps"* ]]; then
            cp -R "$file" "$INSTANCE_SERVER_DIR/bin/linuxsteamrt64/"
        fi
    fi
done

cp -R "/opt/csgo-sourcemod/cfg" "${INSTANCE_SERVER_DIR}/${GAME_DIR}"
cp -R "/opt/csgo-sourcemod/addons" "${INSTANCE_SERVER_DIR}/${GAME_DIR}"
cp -R "/opt/csgo-metamod/addons" "${INSTANCE_SERVER_DIR}/${GAME_DIR}"
if [ "$GAME_ID" = "740" ]; then
  cp -R "/opt/csgo-no-lobby-reservation/addons" "${INSTANCE_SERVER_DIR}/csgo"
fi

if [ ! -d "/opt/custom-plugins" ]; then
  mkdir -p "/opt/custom-plugins"
fi

if [ ! -d "/opt/custom-plugins/maps" ]; then
  mkdir -p "/opt/custom-plugins/maps"
fi

if [ "$GAME_ID" = "740" ] && [ ! -e "/opt/custom-plugins/maps/mg_public.txt" ]; then
  cp "/opt/server-cfg/mg_public.txt" "/opt/custom-plugins/maps/mg_public.txt"
fi

if [ ! -d "/opt/custom-plugins/cfg" ]; then
  mkdir -p "/opt/custom-plugins/cfg"
fi

# Into the instance, not the server's folder, where an earlier boot may have left public.server.cfg.
if [ "$SERVER_TYPE" = "Ranked" ]; then
  cp "${SERVER_CFG_DIR}/ranked.server.cfg" "$INSTANCE_SERVER_DIR/${GAME_DIR}/cfg/server.cfg"
  # Puts players on their lineup's side, which the console can't.
  cp "/opt/teams-sourcemod/fivestack_teams.smx" "$INSTANCE_SERVER_DIR/${GAME_DIR}/addons/sourcemod/plugins/"
  # CS:S has none of the commands a match is run with; this plugin adds them.
  if [ "$GAME_ID" = "232330" ]; then
    cp "/opt/match-css/fivestack_match.smx" "$INSTANCE_SERVER_DIR/${GAME_DIR}/addons/sourcemod/plugins/"
  fi
  if [ "$HIBERNATE_WHEN_EMPTY" = "true" ] && [ -z "$MATCH_ID" ]; then
    sed -i 's/^sv_hibernate_when_empty.*/sv_hibernate_when_empty 1/' "$INSTANCE_SERVER_DIR/${GAME_DIR}/cfg/server.cfg"
  fi
else
  if [ ! -e "/opt/custom-plugins/cfg/server.cfg" ]; then
    cp "${SERVER_CFG_DIR}/public.server.cfg" "/opt/custom-plugins/cfg/server.cfg"
  fi
fi

if [ "$PANEL_EXTRAS" = "true" ]; then
  # Who may join and moderate, from the panel, and chat and stats for it.
  cp "/opt/access-sourcemod/fivestack_access.smx" "/opt/community-sourcemod/fivestack_community.smx" \
    "$INSTANCE_SERVER_DIR/${GAME_DIR}/addons/sourcemod/plugins/"
fi

if [ ! -d "/opt/custom-plugins/addons/sourcemod/configs" ]; then
  mkdir -p "/opt/custom-plugins/addons/sourcemod/configs"
fi

if [ -d "${INSTANCE_SERVER_DIR}/${GAME_DIR}/addons/sourcemod/configs" ]; then
  if [ "$(ls -A "${INSTANCE_SERVER_DIR}/${GAME_DIR}/addons/sourcemod/configs")" ]; then
    # Only what is missing, so the server keeps its edits (admins, databases).
    cp -rn "${INSTANCE_SERVER_DIR}/${GAME_DIR}/addons/sourcemod/configs/." "/opt/custom-plugins/addons/sourcemod/configs"
  fi
  rm -rf "${INSTANCE_SERVER_DIR}/${GAME_DIR}/addons/sourcemod/configs"
fi

ln -s "/opt/custom-plugins/addons/sourcemod/configs" "${INSTANCE_SERVER_DIR}/${GAME_DIR}/addons/sourcemod/configs"

# Plugins keep what players earned here, such as surf records.
if [ "$PANEL_EXTRAS" = "true" ]; then
  mkdir -p "/opt/custom-plugins/addons/sourcemod/data/sqlite" "${INSTANCE_SERVER_DIR}/${GAME_DIR}/addons/sourcemod/data"
  rm -rf "${INSTANCE_SERVER_DIR}/${GAME_DIR}/addons/sourcemod/data/sqlite"
  ln -s "/opt/custom-plugins/addons/sourcemod/data/sqlite" "${INSTANCE_SERVER_DIR}/${GAME_DIR}/addons/sourcemod/data/sqlite"
fi

# Without the extras these two only take away what an earlier boot with them left.
if [ "$SERVER_TYPE" != "Ranked" ]; then
  restore_sourcemod_configs "/opt/custom-plugins"
  sync_game_maps "/opt/custom-plugins"
fi

if [ "$PANEL_EXTRAS" = "true" ]; then
  # Before the server's own files are linked, so new copies are linked with them.
  copy_sourcemod_configs "${NODE_PLUGINS_DIR:-/opt/node-plugins}" "/opt/custom-plugins"
  maps="$(playable_game_maps "/opt/custom-plugins")"
  set_start_map "/opt/custom-plugins" "$maps"
  # Into the instance, where they win over the server's own.
  if [ -n "$maps" ]; then
    rm -f "${INSTANCE_SERVER_DIR}/${GAME_DIR}/cfg/mapcycle.txt"
    printf '%s\n' "$maps" > "${INSTANCE_SERVER_DIR}/${GAME_DIR}/cfg/mapcycle.txt"
    if [ "$GAME_ID" = "740" ]; then
      {
        printf '"mapgroup"\n{\n    "name" "mg_public"\n    "maps"\n    {\n'
        sed 's/.*/        "&" ""/' <<< "$maps"
        printf '    }\n}\n'
      } > "${INSTANCE_SERVER_DIR}/${GAME_DIR}/maps/mg_public.txt"
    fi
  fi
fi

create_symlinks "/opt/custom-plugins" "${INSTANCE_SERVER_DIR}/${GAME_DIR}"

# SourceMod plugins installed on the node, after the server's own files so
# those win. A Ranked server runs its match over RCON and loads none.
if [ "$PANEL_EXTRAS" = "true" ]; then
  link_sourcemod_plugins "${NODE_PLUGINS_DIR:-/opt/node-plugins}" "${INSTANCE_SERVER_DIR}/${GAME_DIR}"
  # Bans are made on the panel. The server's own folder can hold a copy as well.
  rm -f "${INSTANCE_SERVER_DIR}/${GAME_DIR}/addons/sourcemod/plugins/basebans.smx"
  set_aside_sourcemod_configs "${NODE_PLUGINS_DIR:-/opt/node-plugins}" "/opt/custom-plugins" "${INSTANCE_SERVER_DIR}/${GAME_DIR}"
  if [ "$GAME_ID" = "232330" ]; then
    ensure_panel_cfg "/opt/custom-plugins/cfg/server.cfg" "${INSTANCE_SERVER_DIR}/${GAME_DIR}/cfg/5stack.cfg"
  fi
  write_plugin_configs "${INSTANCE_SERVER_DIR}/${GAME_DIR}"
  if [ "$GAME_ID" = "740" ]; then
    keep_own_mode_cfgs "${INSTANCE_SERVER_DIR}/${GAME_DIR}" "/opt/custom-plugins"
  fi
fi

# The access plugin lets in nobody but the panel's list, and nobody at all until
# it has it. After the server's own files, which can hold a copy of the marker.
if [ "$PANEL_EXTRAS" = "true" ]; then
  marker="${INSTANCE_SERVER_DIR}/${GAME_DIR}/addons/sourcemod/data/5stack-restricted"
  rm -f "$marker"
  if [ "$ACCESS_RESTRICTED" = "true" ]; then
    touch "$marker"
  fi
fi

# SourceMod refuses to change skins, gloves and knives while this is on, and
# turning it off can get the server's token banned, so the panel decides. After
# everything that can write the file, which outlives a restart: the marker takes
# back the panel's own "no" on a server the panel no longer decides for.
core_cfg="${INSTANCE_SERVER_DIR}/${GAME_DIR}/addons/sourcemod/configs/core.cfg"
guidelines_off="$(dirname "$core_cfg")/.5stack-guidelines-off"
if [ "$GAME_ID" = "740" ] && { [ "$PANEL_EXTRAS" = "true" ] || [ -e "$guidelines_off" ]; }; then
  guidelines="yes"
  rm -f "$guidelines_off"
  if [ "$PANEL_EXTRAS" = "true" ] && [ "$DISABLE_SERVER_GUIDELINES" = "true" ]; then
    guidelines="no"
    touch "$guidelines_off"
  fi
  sed -i --follow-symlinks -E '/^[[:space:]]*"?FollowCSGOServerGuidelines("|[[:space:]])/Id' "$core_cfg"
  sed -i --follow-symlinks "0,/{/s//{\n\t\"FollowCSGOServerGuidelines\"\t\"${guidelines}\"/" "$core_cfg"
fi

# srcds_linux is 32-bit; the 64-bit loader only logs a failed dlopen. Removed
# after the server's own folder is linked in, which can hold a copy of it.
rm -f "${INSTANCE_SERVER_DIR}/${GAME_DIR}/addons/metamod_x64.vdf"

echo "---Create Symbolic Links---"
create_symlinks "$BASE_SERVER_DIR" "$INSTANCE_SERVER_DIR"

if [ "$GAME_ID" != "740" ]; then
  exit 0
fi

private_steamapps "$INSTANCE_SERVER_DIR/bin/linuxsteamrt64/steamapps"

# Update steam.inf with correct app ID (4465480), regardless of original appID
STEAM_INF="${INSTANCE_SERVER_DIR}/csgo/steam.inf"
if [ -f "$STEAM_INF" ]; then
  sed -i 's/appID=[0-9][0-9]*/appID=4465480/' "$STEAM_INF"
else
  echo "WARNING: steam.inf not found at $STEAM_INF; appID not updated." >&2
fi
