#!/bin/bash
# Tests that the secrets on a game server's launch line stay out of its crash
# reports and container log.
# Run: bash shared/scripts/test/launch-secrets.test.sh

set -u

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "${SCRIPT_DIR}/../../.." && pwd)"
source "${SCRIPT_DIR}/../crash-report.sh"

failures=0
workdir=""

LAUNCH_PARAMS="-maxplayers_override 13 +tv_enable 1 +sv_hibernate_when_empty 0 +sv_setsteamaccount ABC123 +map de_inferno +game_type 0 +game_mode 1 +sv_password hunter2 +tv_password tvpass1 +rcon_password rconpass1"
SECRETS=(ABC123 hunter2 tvpass1 rconpass1)

fail() {
  echo "  FAIL: $1" >&2
  failures=$((failures + 1))
}

assert_equals() {
  if [ "$1" != "$2" ]; then
    fail "$3 (expected '$2', got '$1')"
  fi
}

assert_contains() {
  case "$1" in
    *"$2"*) ;;
    *) fail "$3 (missing '$2')" ;;
  esac
}

assert_no_secrets() {
  local text="$1"
  local where="$2"
  shift 2
  local secret

  for secret in "$@"; do
    case "$text" in
      *"$secret"*) fail "$secret reached $where" ;;
    esac
  done
}

setup() {
  workdir="$(mktemp -d)"

  CRASH_REPORTS_DIR="$workdir/reports"
  MINIDUMP_DIR="$workdir/dumps"
  CONSOLE_PIPE_DIR="$workdir"
  INSTANCE_SERVER_DIR="$workdir/instance"

  mkdir -p "$MINIDUMP_DIR" "$INSTANCE_SERVER_DIR"
  export SERVER_ID="5df7aa6c-13ef-410f-9230-95e791aef48e"
}

teardown() {
  rm -rf "$workdir"
}

reported_launch_params() {
  EXTRA_GAME_PARAMS="$1" write_crash_report 1 "$(date -u +%s)" "" "$workdir/none" "$workdir/none" > /dev/null
  sed -n '/^launch_params=/,/^minidumps=/{/^minidumps=/d;s/^launch_params=//;p;}' "$CRASH_REPORTS_DIR"/*/*/crash.txt
  rm -rf "$CRASH_REPORTS_DIR"
}

# Runs an image's server.sh as the container does, with the real crash reporter
# keeping its reports in the workdir, and a game server that crashes at once.
crash_through_server_sh() {
  local server_sh="$1"
  local game_id="$2"
  local binary

  cp "$server_sh" "$workdir/server.sh"
  cat > "$workdir/crash-report.sh" << EOF
source "$REPO_DIR/shared/scripts/crash-report.sh"
CRASH_REPORTS_DIR="$workdir/reports"
MINIDUMP_DIR="$workdir/dumps"
CONSOLE_PIPE_DIR="$workdir"
EOF
  mkdir -p "$INSTANCE_SERVER_DIR/game/bin/linuxsteamrt64" "$workdir/steamcmd/linux64"
  for binary in srcds_linux game/bin/linuxsteamrt64/cs2; do
    cat > "$INSTANCE_SERVER_DIR/$binary" << EOF
#!/bin/bash
printf '%s\n' "\$@" > "$workdir/launched"
echo "Initializing Steam libraries for secure Internet server"
exit 1
EOF
    chmod +x "$INSTANCE_SERVER_DIR/$binary"
  done

  env -i PATH="$PATH" \
    GAME_ID="$game_id" \
    SERVER_ID="$SERVER_ID" \
    SERVER_TYPE=Ranked \
    INSTANCE_SERVER_DIR="$INSTANCE_SERVER_DIR" \
    STEAMCMD_DIR="$workdir/steamcmd" \
    SERVER_PORT=27015 \
    TV_PORT=27020 \
    RCON_PASSWORD=rconpass1 \
    EXTRA_GAME_PARAMS="$LAUNCH_PARAMS" \
    bash "$workdir/server.sh" 2>&1
}

arg_after() {
  awk -v flag="$2" 'next_is { print; exit } $0 == flag { next_is = 1 }' "$1"
}

for server_sh in "$REPO_DIR/apps/counterstrikesharp/scripts/server.sh" "$REPO_DIR/apps/swiftly/scripts/server.sh"; do
  name="${server_sh#"$REPO_DIR"/}"

  for game_id in 740 730; do
    echo "$name keeps the Steam token and passwords out of a $game_id crash report and the container log"
    setup
    output="$(crash_through_server_sh "$server_sh" "$game_id")"
    assert_equals "$(arg_after "$workdir/launched" "+sv_setsteamaccount")" "ABC123" \
      "the server was not started with its Steam token"
    assert_equals "$(arg_after "$workdir/launched" "+rcon_password")" "rconpass1" \
      "the server was not started with its RCON password"
    report="$(cat "$CRASH_REPORTS_DIR/$SERVER_ID"/*/* 2> /dev/null)"
    assert_contains "$report" "launch_params=" "no crash report was saved"
    assert_contains "$report" "+sv_setsteamaccount <redacted> +map de_inferno" \
      "the report does not show where the Steam token was"
    assert_no_secrets "$report" "the crash report" "${SECRETS[@]}"
    assert_no_secrets "$output" "the container log" "${SECRETS[@]}"
    teardown
  done
done

echo "the crash report keeps every launch param but the secrets"
setup
assert_equals "$(reported_launch_params "$LAUNCH_PARAMS")" \
  "-maxplayers_override 13 +tv_enable 1 +sv_hibernate_when_empty 0 +sv_setsteamaccount <redacted> +map de_inferno +game_type 0 +game_mode 1 +sv_password <redacted> +tv_password <redacted> +rcon_password <redacted>" \
  "the launch params were not redacted to just their secrets"
teardown

echo "the crash report redacts a secret whatever the case of its name"
setup
launch_params="$(reported_launch_params "+SV_SetSteamAccount ABC123 +Sv_Password hunter2 +map de_inferno")"
assert_no_secrets "$launch_params" "the crash report" ABC123 hunter2
assert_contains "$launch_params" "+map de_inferno" "the map was redacted too"
teardown

echo "the crash report redacts a secret split from its name by a tab or a newline"
setup
launch_params="$(reported_launch_params "$(printf '+sv_setsteamaccount\tABC123 +sv_password\nhunter2 +map de_inferno')")"
assert_no_secrets "$launch_params" "the crash report" ABC123 hunter2
assert_contains "$launch_params" "+map de_inferno" "the map was redacted too"
teardown

echo "the crash report redacts all of a quoted secret with spaces in it"
setup
assert_equals "$(reported_launch_params '+sv_password "hunter 2 xyzzy" +map de_inferno')" \
  "+sv_password <redacted> +map de_inferno" "a quoted secret was not redacted whole"
teardown

echo "the crash report redacts a secret that starts like a flag"
setup
assert_equals "$(reported_launch_params "+sv_password -hunter2 -tickrate 128")" \
  "+sv_password <redacted> -tickrate 128" "a secret starting with - was not redacted"
assert_equals "$(reported_launch_params "+sv_setsteamaccount +ABC123 +map de_inferno")" \
  "+sv_setsteamaccount <redacted> +map de_inferno" "a secret starting with + was not redacted"
teardown

echo "the crash report redacts any token, key or secret by its name"
setup
launch_params="$(reported_launch_params "-authkey webkey1 +sv_login_token logintoken1 +plugin_api_key apikey1 +sv_secret secret1 +map de_inferno")"
assert_no_secrets "$launch_params" "the crash report" webkey1 logintoken1 apikey1 secret1
assert_contains "$launch_params" "+map de_inferno" "the map was redacted too"
teardown

if [ "$failures" -gt 0 ]; then
  echo "$failures failure(s)" >&2
  exit 1
fi

echo "all launch secret tests passed"
