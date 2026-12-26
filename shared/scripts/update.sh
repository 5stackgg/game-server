#!/bin/bash

# Check if SteamCMD is installed
if [ ! -f "${STEAMCMD_DIR}/steamcmd.sh" ]; then
    echo "SteamCMD not found!"
    curl -sSL -o "${STEAMCMD_DIR}/steamcmd_linux.tar.gz" http://media.steampowered.com/client/steamcmd_linux.tar.gz
    tar --directory "${STEAMCMD_DIR}" -xvzf "${STEAMCMD_DIR}/steamcmd_linux.tar.gz"
    rm "${STEAMCMD_DIR}/steamcmd_linux.tar.gz"

    # Check if installation was successful
    if [ ! -f "${STEAMCMD_DIR}/steamcmd.sh" ]; then
        echo "Failed to install SteamCMD. Exiting."
        exit 1
    fi
fi

# Update SteamCMD
echo "---Update SteamCMD---"
"${STEAMCMD_DIR}/steamcmd.sh" +login "${STEAM_USER}" "${STEAM_PASSWORD}" +quit

# shellcheck source=game.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/game.sh"

if [ -n "${BUILD_ID:-}" ] && [ -z "${BUILD_BRANCH:-}" ]; then
    echo "Pinned to build ${BUILD_ID} without its Steam branch. Update the panel, then retry. Exiting."
    exit 1
fi

# Every build a node can pin is one of Steam's branches. Steam keeps the last
# branch it installed, so leaving a pin has to name the game's own.
BRANCH="${BUILD_BRANCH:-${GAME_BRANCH}}"

# App 90 is Half-Life's server for every GoldSrc game, so it has to be told which.
APP_CONFIG=()
[ "${GAME_ID}" = "90" ] && APP_CONFIG=(+app_set_config 90 mod cstrike)

# Pins used to be downloaded beside the install, which left a stub appmanifest,
# a track file and a second copy of the depots. Dropping the stub makes steamcmd
# check the files once and adopt them.
if [ -f "${BASE_SERVER_DIR}/.5stack.build" ]; then
    rm -f "${BASE_SERVER_DIR}/.5stack.build"
    rm -rf "${BASE_SERVER_DIR}/steamapps"
    rm -rf "${STEAMCMD_DIR}/linux32/steamapps"
fi

VALIDATE_ARG=""
[ "${VALIDATE}" = "true" ] && VALIDATE_ARG="validate"

MANIFEST="${BASE_SERVER_DIR}/steamapps/appmanifest_${GAME_ID}.acf"

steam_update() {
    RESULT="unfinished"
    while IFS= read -r line || [ -n "${line}" ]; do
        printf '%s\n' "${line}"
        case "${line}" in
            *"Success! App '${GAME_ID}'"*) RESULT="installed" ;;
            *"state is 0x202"* | *"ot enough disk space"*) RESULT="no space" ;;
        esac
    done < <("${STEAMCMD_DIR}/steamcmd.sh" +force_install_dir "${BASE_SERVER_DIR}" +login anonymous "${APP_CONFIG[@]}" +app_update "${GAME_ID}" -beta "${BRANCH}" ${VALIDATE_ARG} +quit 2>&1)

    # Steam can report app 90 installed with only Half-Life's own files there.
    if [ "${GAME_ID}" = "90" ] && [ "${RESULT}" = "installed" ] && [ ! -f "${BASE_SERVER_DIR}/cstrike/liblist.gam" ]; then
        RESULT="unfinished"
    fi
}

echo "---Update Server To ${BRANCH}${BUILD_ID:+ (build ${BUILD_ID})}---"
steam_update

# App 90 can take Steam several runs before all of it is there.
if [ "${GAME_ID}" = "90" ]; then
    for _ in 1 2 3; do
        [ "${RESULT}" = "unfinished" ] && steam_update
    done
fi

# An anonymous login only gets the file lists of builds still on a Steam
# branch, so patching from a build that has left them all is refused ("Access
# Denied", state 0x6). Without its manifest, steamcmd checks the files on disk
# against the new build and downloads only what differs. If that fails too,
# the manifest goes back so the node still reports the build it has.
if [ "${RESULT}" = "unfinished" ] && [ -f "${MANIFEST}" ]; then
    echo "---Steam refused to patch the installed build, checking the install file by file---"
    mv -f "${MANIFEST}" "${MANIFEST}.kept"
    steam_update
    if [ "${RESULT}" = "installed" ]; then
        rm -f "${MANIFEST}.kept"
    else
        mv -f "${MANIFEST}.kept" "${MANIFEST}"
    fi
fi

if [ "${RESULT}" = "no space" ]; then
    FREE_GB=$(df -Pk "${BASE_SERVER_DIR}" | awk 'NR == 2 { printf "%d", $4 / 1048576 }')
    echo "Not enough disk space to update ${GAME_NAME} (${FREE_GB} GB free). Free up space on the node, then retry."
    exit 1
fi

if [ "${RESULT}" != "installed" ]; then
    echo "steamcmd did not finish the ${GAME_NAME} update. Exiting."
    exit 1
fi

if [ -n "${BUILD_ID:-}" ]; then
    INSTALLED_BUILD=$(sed -nE 's/^[[:space:]]*"buildid"[[:space:]]+"([0-9]+)".*/\1/p' "${MANIFEST}" 2>/dev/null | head -n 1)
    if [ "${INSTALLED_BUILD}" != "${BUILD_ID}" ]; then
        echo "Steam branch ${BRANCH} installed build ${INSTALLED_BUILD:-none}, not pinned build ${BUILD_ID}. Exiting."
        exit 1
    fi
fi
