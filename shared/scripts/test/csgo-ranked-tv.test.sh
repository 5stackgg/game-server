#!/bin/bash
# A Ranked CS:GO server records its demos with GOTV, which only starts if
# tv_enable is on as a map loads: runs setup-csgo.sh with the image's own cfgs
# and checks the server cfg CS:GO execs on every map load.
# Run: bash shared/scripts/test/csgo-ranked-tv.test.sh

set -u

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "${SCRIPT_DIR}/../../.." && pwd)"

failures=0

fail() {
  echo "  FAIL: $1" >&2
  failures=$((failures + 1))
}

root="$(mktemp -d)"
trap 'rm -rf "$root"' EXIT

setup() {
  local workdir="$root/$1" left="$2"
  shift 2

  mkdir -p \
    "$workdir/base/csgo/cfg" \
    "$workdir/base/bin/linuxsteamrt64" \
    "$workdir/instance" \
    "$workdir/opt/csgo-sourcemod/cfg" \
    "$workdir/opt/csgo-sourcemod/addons" \
    "$workdir/opt/csgo-metamod/addons" \
    "$workdir/opt/csgo-no-lobby-reservation/addons" \
    "$workdir/opt/server-cfg"

  cp -R "$REPO_DIR/shared/cfg/." "$workdir/opt/server-cfg"
  sed "s#/opt/#${workdir}/opt/#g" "$REPO_DIR/shared/scripts/setup-csgo.sh" > "$workdir/setup-csgo.sh"
  cp "$REPO_DIR/shared/scripts/util.sh" "$REPO_DIR/shared/scripts/game.sh" "$workdir/"

  if [ -n "$left" ]; then
    mkdir -p "$workdir/opt/custom-plugins/cfg"
    cp "$REPO_DIR/shared/cfg/$left" "$workdir/opt/custom-plugins/cfg/server.cfg"
  fi

  env -i PATH="$PATH" \
    BASE_SERVER_DIR="$workdir/base" \
    INSTANCE_SERVER_DIR="$workdir/instance" \
    "$@" \
    bash "$workdir/setup-csgo.sh" > /dev/null 2>&1
}

runs() {
  local cfg_dir="$1" file="$1/${2%.cfg}.cfg" depth="${3:-0}" line command value

  if [ "$depth" -gt 8 ] || [ ! -f "$file" ]; then
    return
  fi

  while IFS= read -r line || [ -n "$line" ]; do
    line="${line%%//*}"
    line="${line//$'\r'/}"
    line="${line//\"/}"
    read -r command value <<< "$line"

    if [ -z "$command" ]; then
      continue
    fi

    if [ "$command" = "exec" ]; then
      runs "$cfg_dir" "$value" $((depth + 1))
    else
      echo "$command $value"
    fi
  done < "$file"
}

value_after() {
  awk -v cvar="$2" '$1 == cvar { value = $2 } END { print value }' <<< "$1"
}

check_server_cfg() {
  local label="$1" cfg_dir="$root/$2/instance/csgo/cfg" hibernate_wanted="$3" commands tv hibernate

  if [ ! -f "$cfg_dir/server.cfg" ]; then
    fail "$label: the server has no server.cfg"
    return
  fi

  commands="$(runs "$cfg_dir" server.cfg)"
  tv="$(value_after "$commands" tv_enable)"
  hibernate="$(value_after "$commands" sv_hibernate_when_empty)"

  if [ "$tv" != "1" ]; then
    fail "$label: server.cfg leaves tv_enable at '$tv', not 1"
  fi

  if awk '$1 == "tv_enable" && $2 == "0"' <<< "$commands" | grep -q .; then
    fail "$label: server.cfg runs tv_enable 0"
  fi

  if [ "$hibernate" != "$hibernate_wanted" ]; then
    fail "$label: server.cfg leaves sv_hibernate_when_empty at '$hibernate', not $hibernate_wanted"
  fi
}

echo "A Ranked CS:GO server keeps GOTV on and hibernation off on every map load"
setup ranked "" SERVER_TYPE=Ranked
check_server_cfg "Ranked" ranked 0

echo "A Ranked CS:GO server keeps GOTV on when an earlier boot left it public.server.cfg"
setup ranked-after-public public.server.cfg SERVER_TYPE=Ranked
check_server_cfg "Ranked after a public boot" ranked-after-public 0

echo "A Ranked boot leaves the server's own server.cfg alone"
if ! cmp -s "$root/ranked-after-public/opt/custom-plugins/cfg/server.cfg" "$REPO_DIR/shared/cfg/public.server.cfg"; then
  fail "a Ranked boot changed the server.cfg in the server's own folder"
fi

echo "An idle Ranked CS:GO server hibernates with HIBERNATE_WHEN_EMPTY, GOTV still on"
setup ranked-idle "" SERVER_TYPE=Ranked HIBERNATE_WHEN_EMPTY=true
check_server_cfg "Ranked, idle" ranked-idle 1

echo "A Ranked CS:GO server started for a match never hibernates"
setup ranked-match "" SERVER_TYPE=Ranked HIBERNATE_WHEN_EMPTY=true MATCH_ID=0b6f6f4e-6c55-4c1b-9c2e-1d2f3a4b5c6d
check_server_cfg "Ranked, for a match" ranked-match 0

echo "A community CS:GO server still runs public.server.cfg"
setup community "" SERVER_TYPE=Casual
if ! cmp -s "$root/community/instance/csgo/cfg/server.cfg" "$REPO_DIR/shared/cfg/public.server.cfg"; then
  fail "a community CS:GO server's server.cfg is not public.server.cfg"
fi

if [ "$failures" -gt 0 ]; then
  echo "$failures failure(s)" >&2
  exit 1
fi

echo "all passed"
