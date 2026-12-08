#!/bin/bash

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "${SCRIPT_DIR}/crash-report.sh"

echo "---Prepare Server---"
mkdir -p /root/.steam/sdk64
cp -R "${STEAMCMD_DIR}/linux64/"* "/root/.steam/sdk64/"

echo "---Starting Server...--"
cd ${INSTANCE_SERVER_DIR}

if [ "${GAME_ID}" = "740" ]; then
    # ensure 128 tickrate for 740
    case " ${EXTRA_GAME_PARAMS} " in
        *" -tickrate "*)
            ;; # already set, do nothing
        *)
            EXTRA_GAME_PARAMS="${EXTRA_GAME_PARAMS} -tickrate 128"
            ;;
    esac
    SERVER_BINARY="${INSTANCE_SERVER_DIR}/srcds_linux"
    GAME_ARGS="-game csgo"
else
    SERVER_BINARY="${INSTANCE_SERVER_DIR}/game/bin/linuxsteamrt64/cs2"
    # Every server on a node shares its network, and TV 1 defaults to 27021 on all of them.
    # Each gets its own TV 1 port below the node port ranges (30000 and up), from its game port.
    GAME_ARGS="+tv_port1 $(( 27021 + ((SERVER_PORT - 30000) % 2979 + 2979) % 2979 ))"
    case "${SERVER_TYPE}" in
        Ranked|Competitive)
            GAME_ARGS="${GAME_ARGS} -allow_round_backup_files"
            ;;
    esac
fi

run_server "${SERVER_BINARY}" ${GAME_ARGS} -ip 0.0.0.0 -port ${SERVER_PORT} +tv_port ${TV_PORT} -dedicated -dev -usercon +rcon_password ${RCON_PASSWORD} ${EXTRA_GAME_PARAMS}