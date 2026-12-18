#!/bin/bash
# RCON_ONLY boots CS2 with no plugin loader: runs each image's gameinfo.gi step
# from setup.sh against Valve's file and checks which loader lines it leaves.
# Run: bash shared/scripts/test/rcon-only.test.sh

set -u

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "${SCRIPT_DIR}/../../.." && pwd)"
SW_SETUP="$REPO_DIR/apps/swiftly/scripts/setup.sh"
CSS_SETUP="$REPO_DIR/apps/counterstrikesharp/scripts/setup.sh"

failures=0

fail() {
  echo "  FAIL: $1" >&2
  failures=$((failures + 1))
}

assert_equals() {
  if [ "$1" != "$2" ]; then
    fail "$3 (expected '$2', got '$1')"
  fi
}

sw_step="$(sed -n '/^gameinfo_path=/,/^place_metamod_loader "\$gameinfo_path"/p' "$SW_SETUP")"
css_step="$(sed -n '/^gameinfo_path=/,/^fi$/p' "$CSS_SETUP")"

if [ -z "$sw_step" ] || ! grep -q '^place_metamod_loader' <<< "$sw_step"; then
  fail "the SwiftlyS2 setup.sh gameinfo.gi step was not found"
fi
if [ -z "$css_step" ] || ! grep -q 'csgo/addons/metamod' <<< "$css_step"; then
  fail "the CounterStrikeSharp setup.sh gameinfo.gi step was not found"
fi

# Runs one image's step on a fresh copy of Valve's gameinfo.gi (CRLF, no
# loader lines), with only the given variables set, and prints the loaders
# it ends up with.
loaders() {
  local step="$1"
  shift
  local workdir
  workdir="$(mktemp -d)"
  mkdir -p "$workdir/game/csgo"
  printf '"GameInfo"\r\n{\r\n\tFileSystem\r\n\t{\r\n\t\tSearchPaths\r\n\t\t{\r\n\t\t\tGame_LowViolence\tcsgo_lv\r\n\t\t\tGame\tcsgo\r\n\t\t}\r\n\t}\r\n}\r\n' \
    > "$workdir/game/csgo/gameinfo.gi"
  printf '%s\n' "$step" > "$workdir/step.sh"
  env -i PATH="$PATH" INSTANCE_SERVER_DIR="$workdir" "$@" \
    bash -c 'source "$1"; source "$2"' _ "$REPO_DIR/shared/scripts/util.sh" "$workdir/step.sh" > /dev/null 2>&1
  grep -o 'csgo/addons/[a-z0-9]*' "$workdir/game/csgo/gameinfo.gi" | sed 's|csgo/addons/||' | sort | tr '\n' ' '
  rm -rf "$workdir"
}

echo "SwiftlyS2 loads its loader without RCON_ONLY"
assert_equals "$(loaders "$sw_step" RCON_ONLY=false)" "swiftlys2 " "SwiftlyS2 did not add its loader"
assert_equals "$(loaders "$sw_step" RCON_ONLY=false ENABLE_METAMOD=true)" "metamod swiftlys2 " \
  "SwiftlyS2 did not add Metamod when asked"

echo "SwiftlyS2 adds no loader with RCON_ONLY, whatever else asks for Metamod"
assert_equals "$(loaders "$sw_step" RCON_ONLY=true)" "" "RCON_ONLY still loaded a plugin"
assert_equals "$(loaders "$sw_step" RCON_ONLY=true ENABLE_METAMOD=true)" "" "RCON_ONLY still loaded Metamod"
assert_equals "$(loaders "$sw_step" RCON_ONLY=true ENABLE_CSS_COMPAT=true)" "" \
  "RCON_ONLY still loaded Metamod for CSS compatibility"

echo "CounterStrikeSharp loads Metamod without RCON_ONLY, and nothing with it"
assert_equals "$(loaders "$css_step" RCON_ONLY=false)" "metamod " "CounterStrikeSharp did not add Metamod"
assert_equals "$(loaders "$css_step" RCON_ONLY=true)" "" "RCON_ONLY still loaded Metamod"

if [ "$failures" -gt 0 ]; then
  echo "$failures assertion(s) failed" >&2
  exit 1
fi

echo "all RCON_ONLY tests passed"
