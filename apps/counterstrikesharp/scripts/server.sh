#!/bin/bash

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "${SCRIPT_DIR}/crash-report.sh"

echo "---Prepare Server---"
mkdir -p /root/.steam/sdk64
cp -R "${STEAMCMD_DIR}/linux64/"* "/root/.steam/sdk64/"
if [ "${GAME_ID}" = "232330" ] || [ "${GAME_ID}" = "90" ]; then
    mkdir -p /root/.steam/sdk32
    cp -R "${STEAMCMD_DIR}/linux32/"* "/root/.steam/sdk32/"
fi

echo "---Starting Server...--"
cd ${INSTANCE_SERVER_DIR}

# Written by setup when the server has no file for the map it was to start on.
if [ -s .5stack-start-map ]; then
    EXTRA_GAME_PARAMS="$(sed -E "s/(^| )\+map [^ ]+/\1+map $(cat .5stack-start-map)/" <<< "${EXTRA_GAME_PARAMS}")"
fi

# The match plugin's log, sent to the panel the way CS:GO sends its own.
if [ "${SERVER_TYPE}" = "Ranked" ] && { [ "${GAME_ID}" = "232330" ] || [ "${GAME_ID}" = "90" ]; }; then
    match_dir="${INSTANCE_SERVER_DIR}/cstrike/5stack-match"
    # A server that crashed comes back with an empty instance, so the rounds its
    # match can go on from are in its own folder. match-log.sh clears them.
    server_id="${SERVER_ID//[^A-Za-z0-9-]/}"
    rounds_dir="${CUSTOM_PLUGINS_DIR:-/opt/custom-plugins}/.5stack-rounds/${server_id:-server}"
    rm -rf "${match_dir}"
    mkdir -p "${match_dir}/log" "${match_dir}/addresses" "${rounds_dir}"
    ln -s "${rounds_dir}" "${match_dir}/backup"
    "${SCRIPT_DIR}/match-log.sh" "${match_dir}" &
fi

# What players write and their numbers, sent to the panel for the older games.
if [ "${SERVER_TYPE}" != "Ranked" ] && [ -n "${SERVER_API_PASSWORD}" ]; then
    community_dir=""
    case "${GAME_ID}" in
        740) [ "${OLDER_GAMES}" = "true" ] && community_dir="${INSTANCE_SERVER_DIR}/csgo/5stack-community" ;;
        232330 | 90) community_dir="${INSTANCE_SERVER_DIR}/cstrike/5stack-community" ;;
    esac
    if [ -n "${community_dir}" ]; then
        # What the last run left waiting still goes, but who played long ago
        # must not count as playing now.
        mkdir -p "${community_dir}"
        rm -f "${community_dir}/part.ini"
        find "${community_dir}" -name '*-roster.ini' -mmin +10 -delete
        "${SCRIPT_DIR}/community-report.sh" "${community_dir}" &
    fi
fi

# HLTV is a separate program there, so the server takes no TV port.
# Its console otherwise prints every RCON message, password included.
# It ignores an address that sent it more than 3 packets a second, taken over a
# minute, until that minute is over: a match's RCON goes past that by itself.
if [ "${GAME_ID}" = "90" ]; then
    export LD_LIBRARY_PATH="${INSTANCE_SERVER_DIR}:${LD_LIBRARY_PATH}"
    run_server "${INSTANCE_SERVER_DIR}/hlds_linux" -game cstrike -ip 0.0.0.0 -port ${SERVER_PORT} +sv_rcon_condebug 0 +max_queries_sec 20 +max_queries_sec_global 200 +rcon_password ${RCON_PASSWORD} ${EXTRA_GAME_PARAMS}
    exit $?
fi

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
elif [ "${GAME_ID}" = "232330" ]; then
    SERVER_BINARY="${INSTANCE_SERVER_DIR}/srcds_linux"
    GAME_ARGS="-game cstrike -console"
else
    SERVER_BINARY="${INSTANCE_SERVER_DIR}/game/bin/linuxsteamrt64/cs2"
    GAME_ARGS="-dev"
    # Servers on a node share its network, and TV 1 defaults to 27021 on every one of them.
    # A node server brings its own TV 1 port. One on a legacy range (30000 and up) gets one between Steam's 27015-27040 and the ranges.
    if [[ "${REPLAY_TV_PORT:-}" =~ ^[0-9]+$ ]]; then
        GAME_ARGS="${GAME_ARGS} +tv_port1 ${REPLAY_TV_PORT}"
    elif [ "${SERVER_PORT:-0}" -ge 30000 ]; then
        GAME_ARGS="${GAME_ARGS} +tv_port1 $(( 27041 + (SERVER_PORT - 30000) % 2959 ))"
    fi
    # TV 1 carries the replay camera's undelayed broadcast. CS2 starts a TV only when a map loads, so it must be on at launch,
    # and CS2 ignores tv_enable1 unless the server was started with -addhltv1.
    if [ "${SERVER_TYPE}" = "Ranked" ] && [[ "${GAME_ARGS}" == *"+tv_port1 "* ]]; then
        GAME_ARGS="${GAME_ARGS} -addhltv1 +tv_enable1 1"
        # TV 1's bot takes a player slot like TV 0's, and the api's -maxplayers counts only one TV.
        maxplayers_re=' -maxplayers ([0-9]+) '
        if [[ " ${EXTRA_GAME_PARAMS} " =~ ${maxplayers_re} ]]; then
            EXTRA_GAME_PARAMS="${EXTRA_GAME_PARAMS/-maxplayers ${BASH_REMATCH[1]}/-maxplayers $(( BASH_REMATCH[1] + 1 ))}"
        fi
    fi
    case "${SERVER_TYPE}" in
        Ranked|Competitive)
            GAME_ARGS="${GAME_ARGS} -allow_round_backup_files"
            ;;
    esac
fi

run_server "${SERVER_BINARY}" ${GAME_ARGS} -ip 0.0.0.0 -port ${SERVER_PORT} +tv_port ${TV_PORT} -dedicated -usercon +rcon_password ${RCON_PASSWORD} ${EXTRA_GAME_PARAMS}