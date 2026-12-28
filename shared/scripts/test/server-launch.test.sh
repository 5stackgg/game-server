#!/bin/bash
# Tests for the command line each image's server.sh starts the game server with.
# Run: bash shared/scripts/test/server-launch.test.sh

set -u

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "${SCRIPT_DIR}/../../.." && pwd)"

failures=0

fail() {
  echo "  FAIL: $1" >&2
  failures=$((failures + 1))
}

# Runs server.sh beside a crash-report.sh whose run_server only prints the
# command it was handed, one argument per line.
launch_args() {
  local server_sh="$1" game_id="$2" server_type="$3" server_port="${4:-27015}" tv_port="${5:-27020}" replay_tv_port="${6:-}" workdir
  local extra=()
  if [ -n "$replay_tv_port" ]; then
    extra=(REPLAY_TV_PORT="$replay_tv_port")
  fi
  workdir="${WORKDIR:-$(mktemp -d)}"

  cp "$server_sh" "$workdir/server.sh"
  cat > "$workdir/crash-report.sh" << 'EOF'
run_server() {
  printf '%s\n' "$@"
}
EOF
  printf '#!/bin/bash\necho "match-log ${1##*/}"\n' > "$workdir/match-log.sh"
  chmod +x "$workdir/match-log.sh"
  mkdir -p "$workdir/instance" "$workdir/steamcmd/linux64" "$workdir/steamcmd/linux32"
  if [ -n "${START_MAP:-}" ]; then
    echo "$START_MAP" > "$workdir/instance/.5stack-start-map"
  fi

  env -i PATH="$PATH" \
    GAME_ID="$game_id" \
    SERVER_TYPE="$server_type" \
    INSTANCE_SERVER_DIR="$workdir/instance" \
    CUSTOM_PLUGINS_DIR="$workdir/plugins" \
    SERVER_ID="${SERVER_ID:-server-1}" \
    STEAMCMD_DIR="$workdir/steamcmd" \
    SERVER_PORT="$server_port" \
    TV_PORT="$tv_port" \
    RCON_PASSWORD=hunter2 \
    EXTRA_GAME_PARAMS="-maxplayers 13 +map de_overpass" \
    ${extra[@]+"${extra[@]}"} \
    bash "$workdir/server.sh" 2> /dev/null | sed '1,/^---Starting Server/d'

  [ -n "${WORKDIR:-}" ] || rm -rf "$workdir"
}

has_arg() {
  printf '%s\n' "$1" | grep -qxF -- "$2"
}

count_arg() {
  printf '%s\n' "$1" | grep -cxF -- "$2"
}

arg_after() {
  printf '%s\n' "$1" | awk -v flag="$2" 'next_is { print; exit } $0 == flag { next_is = 1 }'
}

for server_sh in "$REPO_DIR/apps/counterstrikesharp/scripts/server.sh" "$REPO_DIR/apps/swiftly/scripts/server.sh"; do
  name="${server_sh#"$REPO_DIR"/}"

  for server_type in Ranked Competitive; do
    echo "$name lets a $server_type cs2 server write and load round backup files"
    args="$(launch_args "$server_sh" 730 "$server_type")"
    if ! has_arg "$args" "-allow_round_backup_files"; then
      fail "$name does not start a $server_type cs2 server with -allow_round_backup_files: $(printf '%s' "$args" | tr '\n' ' ')"
    fi
  done

  for server_type in Casual Wingman Deathmatch ArmsRace Retake Practice Custom; do
    echo "$name keeps round backup files off on a $server_type server"
    if has_arg "$(launch_args "$server_sh" 730 "$server_type")" "-allow_round_backup_files"; then
      fail "$name starts a $server_type server with -allow_round_backup_files"
    fi
  done

  echo "$name keeps the cs2-only flag off csgo"
  if has_arg "$(launch_args "$server_sh" 740 Ranked)" "-allow_round_backup_files"; then
    fail "$name starts csgo with -allow_round_backup_files"
  fi

  echo "$name starts on the map setup chose when the wanted one is missing"
  for game_id in 740 232330 90; do
    args="$(START_MAP=surf_mesa launch_args "$server_sh" "$game_id" Custom)"
    if [ "$(arg_after "$args" "+map")" != "surf_mesa" ] || [ "$(arg_after "$args" "-maxplayers")" != "13" ]; then
      fail "$name starts $game_id with: $(printf '%s' "$args" | tr '\n' ' ')"
    fi
  done

  echo "$name still passes the match's own params"
  args="$(launch_args "$server_sh" 730 Ranked)"
  if ! has_arg "$args" "de_overpass"; then
    fail "$name dropped EXTRA_GAME_PARAMS: $(printf '%s' "$args" | tr '\n' ' ')"
  fi

  echo "$name puts TV 1 of a match server on the first port of a 30000 range on 27041"
  tv1="$(arg_after "$(launch_args "$server_sh" 730 "" 30000 30001)" "+tv_port1")"
  if [ "$tv1" != "27041" ]; then
    fail "$name put TV 1 of port 30000 on '$tv1'"
  fi

  for range_start in 30000 30001 32648; do
    echo "$name gives 60 match servers from $range_start their own TV 1 ports, clear of Steam and the node ranges"
    seen=" "
    for ((slot = 0; slot < 60; slot++)); do
      port=$((range_start + slot * 2))
      tv1="$(arg_after "$(launch_args "$server_sh" 730 "" "$port" "$((port + 1))")" "+tv_port1")"
      if [ -z "$tv1" ] || [ "$tv1" -lt 27041 ] || [ "$tv1" -ge 30000 ]; then
        fail "$name put TV 1 of port $port on '$tv1'"
        break
      fi
      case "$seen" in
        *" $tv1 "*)
          fail "$name gave port $port TV 1 port $tv1, which another server on the node already has"
          break
          ;;
      esac
      seen="$seen$tv1 "
    done
  done

  echo "$name gives a Competitive server the same TV 1 port as a match server"
  args="$(launch_args "$server_sh" 730 Competitive 30010 30011)"
  if [ "$(arg_after "$args" "+tv_port1")" != "27051" ]; then
    fail "$name moved TV 1 of a Competitive server"
  fi
  if ! has_arg "$args" "-allow_round_backup_files"; then
    fail "$name dropped round backups for a Competitive server on a legacy range"
  fi

  echo "$name leaves TV 1 at its default below the node ranges"
  for port in 27015 27016 27017 27025 29998; do
    if has_arg "$(launch_args "$server_sh" 730 "" "$port" "$((port + 5))")" "+tv_port1"; then
      fail "$name set a TV 1 port for game port $port"
    fi
  done

  echo "$name puts TV 1 on the port a 20000 range server brings"
  for server_type in "" Competitive; do
    args="$(launch_args "$server_sh" 730 "$server_type" 20000 20001 20002)"
    tv1="$(arg_after "$args" "+tv_port1")"
    if [ "$tv1" != "20002" ] || [ "$(count_arg "$args" "+tv_port1")" != "1" ]; then
      fail "$name put TV 1 of a 20000 range ${server_type:-match} server on '$tv1', or set it twice"
    fi
  done
  if ! has_arg "$(launch_args "$server_sh" 730 Competitive 20000 20001 20002)" "-allow_round_backup_files"; then
    fail "$name dropped round backups for a Competitive server on a 20000 range"
  fi

  echo "$name takes the port a server brings over the legacy one"
  args="$(launch_args "$server_sh" 730 Competitive 30000 30001 30002)"
  tv1="$(arg_after "$args" "+tv_port1")"
  if [ "$tv1" != "30002" ] || [ "$(count_arg "$args" "+tv_port1")" != "1" ]; then
    fail "$name put TV 1 on '$tv1' instead of the port the server brings, or set it twice"
  fi
  if ! has_arg "$args" "-allow_round_backup_files"; then
    fail "$name dropped round backups when the server brings a TV 1 port"
  fi

  echo "$name ignores a TV 1 port that isn't a number"
  for bad in null " " "20002 +sv_cheats 1" "-1"; do
    tv1="$(arg_after "$(launch_args "$server_sh" 730 "" 30000 30001 "$bad")" "+tv_port1")"
    if [ "$tv1" != "27041" ]; then
      fail "$name took TV 1 port '$bad' on a legacy range and got '$tv1'"
    fi
    if has_arg "$(launch_args "$server_sh" 730 "" 20000 20001 "$bad")" "+tv_port1"; then
      fail "$name set TV 1 port '$bad' on a 20000 range"
    fi
  done

  echo "$name turns TV 1 on at launch for a match server with its own TV 1 port"
  for ports in "20000 20001 20002" "30000 30001"; do
    args="$(launch_args "$server_sh" 730 Ranked $ports)"
    if [ "$(arg_after "$args" "+tv_enable1")" != "1" ] || [ "$(count_arg "$args" "+tv_enable1")" != "1" ]; then
      fail "$name did not start a match server on $ports with +tv_enable1 1 once: $(printf '%s' "$args" | tr '\n' ' ')"
    fi
    if [ "$(count_arg "$args" "-addhltv1")" != "1" ]; then
      fail "$name started TV 1 on $ports without -addhltv1, so CS2 ignores tv_enable1"
    fi
    if [ "$(arg_after "$args" "-maxplayers")" != "14" ] || [ "$(count_arg "$args" "-maxplayers")" != "1" ]; then
      fail "$name gave TV 1's bot no slot of its own on $ports: $(arg_after "$args" "-maxplayers")"
    fi
  done

  echo "$name leaves TV 1 off without its own port, and off a non-match server"
  if has_arg "$(launch_args "$server_sh" 730 Ranked 27015 27020)" "+tv_enable1" ||
    has_arg "$(launch_args "$server_sh" 730 Competitive 20000 20001 20002)" "+tv_enable1" ||
    has_arg "$(launch_args "$server_sh" 730 Practice 20000 20001 20002)" "+tv_enable1" ||
    has_arg "$(launch_args "$server_sh" 740 Ranked 20000 20001 20002)" "+tv_enable1" ||
    has_arg "$(launch_args "$server_sh" 730 Ranked 27015 27020)" "-addhltv1" ||
    has_arg "$(launch_args "$server_sh" 730 Competitive 20000 20001 20002)" "-addhltv1"; then
    fail "$name turned TV 1 on where it has no port of its own or no replay camera"
  fi
  if [ "$(arg_after "$(launch_args "$server_sh" 730 Competitive 20000 20001 20002)" "-maxplayers")" != "13" ]; then
    fail "$name changed the slots of a server without TV 1"
  fi

  echo "$name leaves TV 1 alone on csgo"
  if has_arg "$(launch_args "$server_sh" 740 "" 30000 30001)" "+tv_port1" ||
    has_arg "$(launch_args "$server_sh" 740 "" 20000 20001 20002)" "+tv_port1"; then
    fail "$name set a TV 1 port on csgo"
  fi

  echo "$name starts CS:S's own server at the game's tick rate"
  args="$(launch_args "$server_sh" 232330 Custom)"
  if [ "$(basename "$(printf '%s\n' "$args" | head -n 1)")" != "srcds_linux" ] ||
    [ "$(arg_after "$args" "-game")" != "cstrike" ] ||
    has_arg "$args" "-tickrate" || has_arg "$args" "+tv_port1" || ! has_arg "$args" "de_overpass"; then
    fail "$name starts CS:S with: $(printf '%s' "$args" | tr '\n' ' ')"
  fi

  echo "$name starts CS 1.6's own server without the Source engine's options"
  args="$(launch_args "$server_sh" 90 Custom)"
  if [ "$(basename "$(printf '%s\n' "$args" | head -n 1)")" != "hlds_linux" ] ||
    [ "$(arg_after "$args" "-game")" != "cstrike" ] ||
    [ "$(arg_after "$args" "-port")" != "27015" ] ||
    [ "$(arg_after "$args" "+rcon_password")" != "hunter2" ] ||
    [ "$(arg_after "$args" "+sv_rcon_condebug")" != "0" ] ||
    [ "$(arg_after "$args" "+max_queries_sec")" != "20" ] ||
    [ "$(arg_after "$args" "+max_queries_sec_global")" != "200" ] ||
    has_arg "$args" "+tv_port" || has_arg "$args" "-usercon" || ! has_arg "$args" "de_overpass"; then
    fail "$name starts CS 1.6 with: $(printf '%s' "$args" | tr '\n' ' ')"
  fi

  for game_id in 232330 90; do
    echo "$name sends the match log of game $game_id from a Ranked server only"
    has_arg "$(launch_args "$server_sh" "$game_id" Ranked)" "match-log 5stack-match" ||
      fail "$name does not send the match log of game $game_id"
    has_arg "$(launch_args "$server_sh" "$game_id" Custom)" "match-log 5stack-match" &&
      fail "$name sends a match log from a community server of game $game_id"
  done
  for game_id in 232330 90; do
    echo "$name keeps the rounds of game $game_id over a restart, also one that empties the instance"
    kept="$(mktemp -d)"
    match_dir="$kept/instance/cstrike/5stack-match"
    WORKDIR="$kept" launch_args "$server_sh" "$game_id" Ranked > /dev/null
    echo "round 3" > "$match_dir/backup/fivestack_1_round03.txt"
    echo "http://panel" > "$match_dir/addresses/1"
    WORKDIR="$kept" launch_args "$server_sh" "$game_id" Ranked > /dev/null
    grep -qs "round 3" "$match_dir/backup/fivestack_1_round03.txt" ||
      fail "$name lost the rounds of game $game_id when it restarted"
    [ -z "$(ls "$match_dir/addresses")" ] ||
      fail "$name kept the log addresses of game $game_id"
    rm -rf "$kept/instance"
    WORKDIR="$kept" launch_args "$server_sh" "$game_id" Ranked > /dev/null
    grep -qs "round 3" "$match_dir/backup/fivestack_1_round03.txt" ||
      fail "$name lost the rounds of game $game_id with its instance"
    for server_id in . .. ../..; do
      SERVER_ID="$server_id" WORKDIR="$kept" launch_args "$server_sh" "$game_id" Ranked > /dev/null
      [ "$(readlink "$match_dir/backup")" = "$kept/plugins/.5stack-rounds/server" ] ||
        fail "$name keeps the rounds of a server called '$server_id' in $(readlink "$match_dir/backup")"
    done
    rm -rf "$kept"
  done
  for game_id in 730 740; do
    has_arg "$(launch_args "$server_sh" "$game_id" Ranked)" "match-log 5stack-match" &&
      fail "$name sends a match log for game $game_id, which sends its own"
  done

  echo "$name starts only CS2 with -dev"
  for ports in "27015 27020" "20000 20001 20002" "30000 30001"; do
    if [ "$(count_arg "$(launch_args "$server_sh" 730 Ranked $ports)" "-dev")" != "1" ]; then
      fail "$name did not start CS2 on $ports with -dev once"
    fi
  done
  # The Source engine turns sv_cheats on in developer mode.
  for game_id in 740 232330 90; do
    if has_arg "$(launch_args "$server_sh" "$game_id" Custom)" "-dev"; then
      fail "$name starts game $game_id with -dev"
    fi
  done
done

if [ "$failures" -gt 0 ]; then
  echo "$failures failure(s)" >&2
  exit 1
fi

echo "all passed"
