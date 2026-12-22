#!/bin/bash

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "${SCRIPT_DIR}/util.sh"

echo "---Setup CS:GO (740) - Non Synlinkable Files and Directories---"

make_directories=(
  "csgo/cfg"
  "csgo/addons"
  "csgo/maps/soundcache"
  "csgo/logs"
  "bin/linuxsteamrt64"
)

create_directories "$INSTANCE_SERVER_DIR" "${make_directories[@]}"

cp -R "$BASE_SERVER_DIR/csgo/cfg" "$INSTANCE_SERVER_DIR/csgo"
rm -f "$INSTANCE_SERVER_DIR/csgo/cfg/server.cfg"

if base_server_writable && [ ! -d "$BASE_SERVER_DIR/bin/linuxsteamrt64/steamapps" ]; then
    mkdir -p "$BASE_SERVER_DIR/bin/linuxsteamrt64/steamapps"
fi

for file in "$BASE_SERVER_DIR/bin/linuxsteamrt64"/*; do
    if [ -f "$file" ]; then
        cp "$file" "$INSTANCE_SERVER_DIR/bin/linuxsteamrt64/"
    elif [ -d "$file" ]; then
        if [[ "$file" != *"steamapps"* ]]; then
            cp -R "$file" "$INSTANCE_SERVER_DIR/bin/linuxsteamrt64/"
        fi
    fi
done

cp -R "/opt/csgo-sourcemod/cfg" "${INSTANCE_SERVER_DIR}/csgo"
cp -R "/opt/csgo-sourcemod/addons" "${INSTANCE_SERVER_DIR}/csgo"
cp -R "/opt/csgo-metamod/addons" "${INSTANCE_SERVER_DIR}/csgo"
cp -R "/opt/csgo-no-lobby-reservation/addons" "${INSTANCE_SERVER_DIR}/csgo"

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

# Into the instance, not the server's folder, where an earlier boot may have left public.server.cfg.
if [ "$SERVER_TYPE" = "Ranked" ]; then
  cp "/opt/server-cfg/ranked.server.cfg" "$INSTANCE_SERVER_DIR/csgo/cfg/server.cfg"
  if [ "$HIBERNATE_WHEN_EMPTY" = "true" ] && [ -z "$MATCH_ID" ]; then
    sed -i 's/^sv_hibernate_when_empty.*/sv_hibernate_when_empty 1/' "$INSTANCE_SERVER_DIR/csgo/cfg/server.cfg"
  fi
elif [ ! -e "/opt/custom-plugins/cfg/server.cfg" ]; then
  cp "/opt/server-cfg/public.server.cfg" "/opt/custom-plugins/cfg/server.cfg"
fi

if [ ! -d "/opt/custom-plugins/addons/sourcemod/configs" ]; then
  mkdir -p "/opt/custom-plugins/addons/sourcemod/configs"
fi

if [ -d "${INSTANCE_SERVER_DIR}/csgo/addons/sourcemod/configs" ]; then
  if [ "$(ls -A "${INSTANCE_SERVER_DIR}/csgo/addons/sourcemod/configs")" ]; then
    # Only what is missing, so the server keeps its edits (admins, databases).
    cp -rn "${INSTANCE_SERVER_DIR}/csgo/addons/sourcemod/configs/." "/opt/custom-plugins/addons/sourcemod/configs"
  fi
  rm -rf "${INSTANCE_SERVER_DIR}/csgo/addons/sourcemod/configs"
fi

ln -s "/opt/custom-plugins/addons/sourcemod/configs" "${INSTANCE_SERVER_DIR}/csgo/addons/sourcemod/configs"

create_symlinks "/opt/custom-plugins" "${INSTANCE_SERVER_DIR}/csgo"

# SourceMod plugins installed on the node, after the server's own files so
# those win. A Ranked server runs its match over RCON and loads none.
if [ "$SERVER_TYPE" != "Ranked" ]; then
  restore_sourcemod_configs "/opt/custom-plugins"
  copy_sourcemod_configs "${NODE_PLUGINS_DIR:-/opt/node-plugins}" "/opt/custom-plugins"
  link_sourcemod_plugins "${NODE_PLUGINS_DIR:-/opt/node-plugins}" "${INSTANCE_SERVER_DIR}/csgo"
  set_aside_sourcemod_configs "${NODE_PLUGINS_DIR:-/opt/node-plugins}" "/opt/custom-plugins"
  write_plugin_configs "${INSTANCE_SERVER_DIR}/csgo"
fi

# srcds_linux is 32-bit; the 64-bit loader only logs a failed dlopen. Removed
# after the server's own folder is linked in, which can hold a copy of it.
rm -f "${INSTANCE_SERVER_DIR}/csgo/addons/metamod_x64.vdf"

echo "---Create Symbolic Links---"
create_symlinks "$BASE_SERVER_DIR" "$INSTANCE_SERVER_DIR"
private_steamapps "$INSTANCE_SERVER_DIR/bin/linuxsteamrt64/steamapps"

# Update steam.inf with correct app ID (4465480), regardless of original appID
STEAM_INF="${INSTANCE_SERVER_DIR}/csgo/steam.inf"
if [ -f "$STEAM_INF" ]; then
  sed -i 's/appID=[0-9][0-9]*/appID=4465480/' "$STEAM_INF"
else
  echo "WARNING: steam.inf not found at $STEAM_INF; appID not updated." >&2
fi