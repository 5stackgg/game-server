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

# Copied into the instance, not the server's own folder, where an earlier boot
# can have left public.server.cfg: its tv_enable 0 runs on every map load and
# GOTV only starts if tv_enable is on as a map loads, so no demo records.
if [ "$SERVER_TYPE" = "Ranked" ]; then
  cp "/opt/server-cfg/ranked.server.cfg" "$INSTANCE_SERVER_DIR/csgo/cfg/server.cfg"
  cp "/opt/server-cfg/5stack-rcon.cfg" "$INSTANCE_SERVER_DIR/csgo/cfg/5stack-rcon.cfg"
elif [ ! -e "/opt/custom-plugins/cfg/server.cfg" ]; then
  cp "/opt/server-cfg/public.server.cfg" "/opt/custom-plugins/cfg/server.cfg"
fi

if [ ! -d "/opt/custom-plugins/addons/sourcemod/configs" ]; then
  mkdir -p "/opt/custom-plugins/addons/sourcemod/configs"
fi

if [ -d "${INSTANCE_SERVER_DIR}/csgo/addons/sourcemod/configs" ]; then
  if [ "$(ls -A "${INSTANCE_SERVER_DIR}/csgo/addons/sourcemod/configs")" ]; then
    cp -r "${INSTANCE_SERVER_DIR}/csgo/addons/sourcemod/configs/." "/opt/custom-plugins/addons/sourcemod/configs"
  fi
  rm -rf "${INSTANCE_SERVER_DIR}/csgo/addons/sourcemod/configs"
fi

ln -s "/opt/custom-plugins/addons/sourcemod/configs" "${INSTANCE_SERVER_DIR}/csgo/addons/sourcemod/configs"

create_symlinks "/opt/custom-plugins" "${INSTANCE_SERVER_DIR}/csgo"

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