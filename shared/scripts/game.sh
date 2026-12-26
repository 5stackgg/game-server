#!/bin/bash

# What differs between the games a server can run, by its Steam app id.
#   GAME_NAME    as shown in the logs
#   GAME_DIR     the game's folder in its install
#   GAME_BRANCH  the Steam branch installed when the node pins none
#   GAME_32BIT   the server's binary is 32-bit
#   GAME_MOD     the plugin framework's folder, for a game that has just one
GAME_BRANCH="public"
GAME_32BIT="true"
GAME_MOD="addons/sourcemod"

case "${GAME_ID:-}" in
  740)
    GAME_NAME="CS:GO"
    GAME_DIR="csgo"
    ;;
  232330)
    GAME_NAME="CS:S"
    GAME_DIR="cstrike"
    ;;
  90)
    GAME_NAME="CS 1.6"
    GAME_DIR="cstrike"
    # ReHLDS replaces the engine from before the 25th anniversary update.
    GAME_BRANCH="steam_legacy"
    GAME_MOD="addons/amxmodx"
    ;;
  *)
    GAME_NAME="CS2"
    GAME_DIR="game/csgo"
    GAME_32BIT="false"
    GAME_MOD=""
    ;;
esac
