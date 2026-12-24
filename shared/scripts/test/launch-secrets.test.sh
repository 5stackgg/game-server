#!/bin/bash
# Tests that a crash report never carries a secret the game server was started
# with, in its own record, the console or a minidump.
# Run: bash shared/scripts/test/launch-secrets.test.sh

set -u

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "${SCRIPT_DIR}/../../.." && pwd)"
source "${SCRIPT_DIR}/../crash-report.sh"

failures=0
workdir=""
report_dir=""

LAUNCH_PARAMS="-maxplayers_override 13 +tv_enable 1 +sv_hibernate_when_empty 0 +sv_setsteamaccount ABC123 +map de_inferno +game_type 0 +game_mode 1 +sv_password hunter2 +tv_password tvpass1 +rcon_password rconpass1"
SECRETS=(ABC123 hunter2 tvpass1 rconpass1 apipass1 dbpassword1)
DUMP="d5e1c3a2-0000-0000-0000-000000000000.dmp"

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

assert_report_clean() {
  local secret
  local file

  if [ ! -f "$report_dir/crash.txt" ]; then
    fail "no crash report was saved"
    return
  fi

  for secret in "$@"; do
    for file in "$report_dir"/*; do
      if grep -qaF -- "$secret" "$file"; then
        fail "$secret reached the report's ${file##*/}"
      fi
    done
  done
}

assert_holds() {
  local file="$1"
  shift
  local secret

  for secret in "$@"; do
    if ! grep -qaF -- "$secret" "$file"; then
      fail "the minidump as the server wrote it does not hold $secret, so the test proves nothing"
    fi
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

only_report() {
  local reports=("$CRASH_REPORTS_DIR/$SERVER_ID"/*/)
  echo "${reports[0]%/}"
}

report_for() {
  local params="$1"
  local words=()

  read -rd '' -a words <<< "$params"
  {
    printf 'MDMP\0'
    printf '%s\0' /opt/instance/game/bin/linuxsteamrt64/cs2 "${words[@]}"
    printf '%s\0' "$params"
  } > "$MINIDUMP_DIR/$DUMP"
  EXTRA_GAME_PARAMS="$params" write_crash_report 1 "$(date -u +%s)" "" "$workdir/none" "$workdir/none" > /dev/null
  report_dir="$(only_report)"
}

reported_launch_params() {
  sed -n '/^launch_params=/,/^minidumps=/{/^minidumps=/d;s/^launch_params=//;p;}' "$report_dir/crash.txt"
}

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
  mkdir -p "$INSTANCE_SERVER_DIR/game/bin/linuxsteamrt64" "$workdir/steamcmd/linux64" "$workdir/steamcmd/linux32"
  for binary in srcds_linux hlds_linux game/bin/linuxsteamrt64/cs2; do
    cat > "$INSTANCE_SERVER_DIR/$binary" << EOF
#!/bin/bash
printf '%s\n' "\$@" > "$workdir/launched"
echo "Initializing with command line: \$*"
{ printf 'MDMP'; cat /proc/\$\$/cmdline /proc/\$\$/environ; } > "$workdir/dumps/$DUMP"
cp "$workdir/dumps/$DUMP" "$workdir/dump-as-written"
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
    SERVER_API_PASSWORD=apipass1 \
    PLUGIN_DATABASE_PASSWORD_RANKS=dbpassword1 \
    EXTRA_GAME_PARAMS="$LAUNCH_PARAMS" \
    bash "$workdir/server.sh" 2>&1
}

arg_after() {
  awk -v flag="$2" 'next_is { print; exit } $0 == flag { next_is = 1 }' "$1"
}

for server_sh in "$REPO_DIR/apps/counterstrikesharp/scripts/server.sh" "$REPO_DIR/apps/swiftly/scripts/server.sh"; do
  name="${server_sh#"$REPO_DIR"/}"

  for game_id in 740 232330 90 730; do
    echo "$name keeps the Steam token and passwords out of a $game_id crash report"
    setup
    output="$(crash_through_server_sh "$server_sh" "$game_id")"
    assert_equals "$(arg_after "$workdir/launched" "+sv_setsteamaccount")" "ABC123" \
      "the server was not started with its Steam token"
    assert_equals "$(arg_after "$workdir/launched" "+rcon_password")" "rconpass1" \
      "the server was not started with its RCON password"
    assert_holds "$workdir/dump-as-written" "${SECRETS[@]}"
    report_dir="$(only_report)"
    assert_contains "$(cat "$report_dir/crash.txt" 2> /dev/null)" "+sv_setsteamaccount <redacted> +map de_inferno" \
      "the report does not show where the Steam token was"
    assert_contains "$(cat "$report_dir/console.log" 2> /dev/null)" "Initializing with command line: " \
      "the console was not saved"
    assert_equals "$(wc -c < "$report_dir/$DUMP" 2> /dev/null)" "$(wc -c < "$workdir/dump-as-written")" \
      "scrubbing changed the minidump's size"
    assert_equals "$(head -c 4 "$report_dir/$DUMP" 2> /dev/null)" "MDMP" "scrubbing broke the minidump's header"
    assert_report_clean "${SECRETS[@]}"
    assert_no_secrets "$(printf '%s\n' "$output" | grep -v '^Initializing with command line: ')" \
      "what the scripts print" "${SECRETS[@]}"
    teardown
  done
done

echo "the crash report keeps every launch param but the secrets"
setup
report_for "$LAUNCH_PARAMS"
assert_equals "$(reported_launch_params)" \
  "-maxplayers_override 13 +tv_enable 1 +sv_hibernate_when_empty 0 +sv_setsteamaccount <redacted> +map de_inferno +game_type 0 +game_mode 1 +sv_password <redacted> +tv_password <redacted> +rcon_password <redacted>" \
  "the launch params were not redacted to just their secrets"
assert_report_clean ABC123 hunter2 tvpass1 rconpass1
teardown

echo "the crash report redacts a secret whatever the case of its name"
setup
report_for "+SV_SetSteamAccount ABC123 +Sv_Password hunter2 +map de_inferno"
assert_contains "$(reported_launch_params)" "+map de_inferno" "the map was redacted too"
assert_report_clean ABC123 hunter2
teardown

echo "the crash report redacts a secret split from its name by a tab or a newline"
setup
report_for "$(printf '+sv_setsteamaccount\tABC123 +sv_password\nhunter2 +map de_inferno')"
assert_contains "$(reported_launch_params)" "+map de_inferno" "the map was redacted too"
assert_report_clean ABC123 hunter2
teardown

echo "the crash report redacts all of a quoted secret with spaces in it"
setup
report_for '+sv_password "hunter2 xyzzy1" +map de_inferno'
assert_equals "$(reported_launch_params)" "+sv_password <redacted> +map de_inferno" \
  "a quoted secret was not redacted whole"
assert_report_clean hunter2 xyzzy1
teardown

echo "the crash report redacts all of a quoted secret with a flag-like word in it"
setup
report_for '+sv_password "hunter2 -xyzzy1" +map de_inferno'
assert_equals "$(reported_launch_params)" "+sv_password <redacted> +map de_inferno" \
  "a quoted secret holding ' -word' was not redacted whole"
assert_report_clean hunter2 xyzzy1
teardown

echo "the crash report redacts a secret given as name=value"
setup
report_for "+sv_password=hunter2 +sv_setsteamaccount=ABC123 +map de_inferno"
assert_equals "$(reported_launch_params)" "+sv_password=<redacted> +sv_setsteamaccount=<redacted> +map de_inferno" \
  "a name=value secret was not redacted"
assert_report_clean hunter2 ABC123
teardown

echo "the crash report takes a secret followed by another argument as empty"
setup
report_for "+sv_password +map de_inferno -tickrate 128"
assert_equals "$(reported_launch_params)" "+sv_password +map de_inferno -tickrate 128" \
  "the argument after an empty secret was redacted"
assert_contains "$(tr '\0' '\n' < "$report_dir/$DUMP")" $'/cs2\n+sv_password\n+map\nde_inferno\n' \
  "the argument after an empty secret was scrubbed out of the minidump"
teardown

echo "the crash report leaves the argument after a word that only holds a secret's name"
setup
report_for "+map de_monkey +game_type 0"
assert_equals "$(reported_launch_params)" "+map de_monkey +game_type 0" "the argument after de_monkey was redacted"
assert_contains "$(tr '\0' '\n' < "$report_dir/$DUMP")" $'\n+map de_monkey +game_type 0' \
  "the argument after de_monkey was scrubbed out of the minidump"
teardown

echo "the crash report redacts any token, key or secret by its name"
setup
report_for "-authkey webkey1 +sv_login_token logintoken1 +plugin_api_key apikey1 +sv_secret secret1 +map de_inferno"
assert_contains "$(reported_launch_params)" "+map de_inferno" "the map was redacted too"
assert_report_clean webkey1 logintoken1 apikey1 secret1
teardown

echo "the crash report scrubs the environment's secrets out of every file, byte for byte"
setup
export RCON_PASSWORD=rconpass1 SERVER_API_PASSWORD=apipass1 PLUGIN_DATABASE_PASSWORD_RANKS=dbpassword1
export STEAM_WEB_API_KEY=steamkey1 SOME_TOKEN=sometoken1 PLUGIN_SECRET=pluginsecret1
env_secrets=(rconpass1 apipass1 dbpassword1 steamkey1 sometoken1 pluginsecret1)
{
  printf 'MDMP'
  env | tr '\n' '\0'
} > "$MINIDUMP_DIR/$DUMP"
size="$(wc -c < "$MINIDUMP_DIR/$DUMP")"
printf 'rcon_password rconpass1\napi apipass1\n' > "$workdir/console"
EXTRA_GAME_PARAMS="+map de_inferno" write_crash_report 1 "$(date -u +%s)" "" "$workdir/console" "$workdir/none" > /dev/null
report_dir="$(only_report)"
assert_report_clean "${env_secrets[@]}"
assert_equals "$(wc -c < "$report_dir/$DUMP")" "$size" "scrubbing changed the minidump's size"
assert_contains "$(cat "$report_dir/console.log")" "rcon_password XXXXXXXXX" \
  "a secret was not overwritten by as many Xs"
assert_contains "$(tr '\0' '\n' < "$report_dir/$DUMP")" "SERVER_ID=$SERVER_ID" "scrubbing blanked what is not a secret"
unset RCON_PASSWORD SERVER_API_PASSWORD PLUGIN_DATABASE_PASSWORD_RANKS STEAM_WEB_API_KEY SOME_TOKEN PLUGIN_SECRET
teardown

echo "the crash report leaves values too short to scrub safely"
setup
export RCON_PASSWORD=12345
printf 'listening on port 12345\n' > "$workdir/console"
EXTRA_GAME_PARAMS="+sv_password abc +map de_inferno" write_crash_report 1 "$(date -u +%s)" "" "$workdir/console" "$workdir/none" > /dev/null
report_dir="$(only_report)"
assert_equals "$(cat "$report_dir/console.log")" "listening on port 12345" "a short value blanked bytes that only matched it"
assert_equals "$(reported_launch_params)" "+sv_password <redacted> +map de_inferno" "a short secret was not redacted by its name"
unset RCON_PASSWORD
teardown

echo "the crash report scrubs secrets of any length by the name in front of them"
setup
export RCON_PASSWORD=r SERVER_API_PASSWORD=a
params="+sv_password p +tv_password t +rcon_password r +sv_setsteamaccount=g +map de_inferno"
{
  printf 'MDMP'
  printf '%s\0' /opt/instance/srcds_linux -game csgo +sv_password p +tv_password t +rcon_password r +sv_setsteamaccount=g +map de_inferno
  printf 'RCON_PASSWORD=r\0SERVER_API_PASSWORD=a\0EXTRA_GAME_PARAMS=%s\0SERVER_TYPE=Ranked\0' "$params"
} > "$MINIDUMP_DIR/$DUMP"
cat > "$workdir/console" << 'EOF'
command line arguments:
-game csgo +sv_password p +tv_password t +rcon_password r +sv_setsteamaccount=g +map de_inferno
L 12/18/2026 - 19:20:35: rcon from "10.0.2.1:47805": command "mp_teamname_1 "Team 1";sv_password "p";tv_password "t";bot_kick"
L 12/18/2026 - 19:20:36: rcon from "10.0.2.1:47805": command "rcon_password r;sv_setsteamaccount g"
L 12/18/2026 - 19:20:37: "sv_password" = "p"
EOF
EXTRA_GAME_PARAMS="$params" write_crash_report 1 "$(date -u +%s)" "" "$workdir/console" "$workdir/none" > /dev/null
report_dir="$(only_report)"
dump="$(tr '\0' '\n' < "$report_dir/$DUMP" 2> /dev/null)"
console="$(cat "$report_dir/console.log" 2> /dev/null)"
for blanked in $'+sv_password\nX\n' $'+tv_password\nX\n' $'+rcon_password\nX\n' $'+sv_setsteamaccount=X\n' \
  $'\nRCON_PASSWORD=X\n' $'\nSERVER_API_PASSWORD=X\n' \
  "EXTRA_GAME_PARAMS=+sv_password X +tv_password X +rcon_password X +sv_setsteamaccount=X +map de_inferno"; do
  assert_contains "$dump" "$blanked" "a short secret was not scrubbed out of the minidump"
done
assert_contains "$dump" "+map"$'\n'"de_inferno" "scrubbing blanked an argument that is not a secret"
for blanked in "+sv_password X +tv_password X +rcon_password X +sv_setsteamaccount=X +map de_inferno" \
  'sv_password "X";tv_password "X";bot_kick' 'command "rcon_password X;sv_setsteamaccount X"' '"sv_password" = "X"'; do
  assert_contains "$console" "$blanked" "a short secret was not scrubbed out of the console"
done
assert_contains "$console" 'mp_teamname_1 "Team 1"' "scrubbing blanked a command that is not a secret"
unset RCON_PASSWORD SERVER_API_PASSWORD
teardown

echo "the crash report scrubs a whole environment secret, whatever its name or value holds"
setup
printf 'MDMP\0TOKEN=ab cd\0APIKEY=k1\0RCON_PASSWORD=x;y\0SERVER_API_PASSWORD=a"b\0SERVER_TYPE=Ranked\0' > "$MINIDUMP_DIR/$DUMP"
EXTRA_GAME_PARAMS="+map de_inferno" write_crash_report 1 "$(date -u +%s)" "" "$workdir/none" "$workdir/none" > /dev/null
report_dir="$(only_report)"
assert_contains "$(tr '\0' '\n' < "$report_dir/$DUMP" 2> /dev/null)" \
  $'\nTOKEN=XXXXX\nAPIKEY=XX\nRCON_PASSWORD=XXX\nSERVER_API_PASSWORD=XXX\nSERVER_TYPE=Ranked' \
  "an environment secret was not scrubbed whole"
teardown

echo "the crash report scrubs the token out of the server log's address"
setup
printf 'rcon from "10.0.2.1:1": command "log on;logaddress_add_http "https://api.example.com/matches/server-log/%s/0b2d1c6e/4f1d0c9a8b7e6d5c""\n' "$SERVER_ID" > "$workdir/console"
EXTRA_GAME_PARAMS="+map de_inferno" write_crash_report 1 "$(date -u +%s)" "" "$workdir/console" "$workdir/none" > /dev/null
report_dir="$(only_report)"
assert_contains "$(cat "$report_dir/console.log" 2> /dev/null)" \
  "https://api.example.com/matches/server-log/$SERVER_ID/0b2d1c6e/XXXXXXXXXXXXXXXX\"" \
  "the server log's token was not scrubbed"
teardown

echo "the crash report is only listed under its name once it is scrubbed"
setup
export RCON_PASSWORD=rconpass1
mkdir -p "$CRASH_REPORTS_DIR/$SERVER_ID/.20261001T100000Z"
printf 'rconpass1' > "$CRASH_REPORTS_DIR/$SERVER_ID/.20261001T100000Z/crash.txt"
printf 'MDMP rconpass1' > "$MINIDUMP_DIR/$DUMP"
perl() {
  ls -A "$CRASH_REPORTS_DIR/$SERVER_ID" > "$workdir/while-scrubbing"
  command perl "$@"
}
EXTRA_GAME_PARAMS="+map de_inferno" write_crash_report 1 "$(date -u +%s)" "" "$workdir/none" "$workdir/none" > /dev/null
unset -f perl
while_scrubbing="$(cat "$workdir/while-scrubbing" 2> /dev/null)"
if [[ ! "$while_scrubbing" =~ ^\.[0-9]{8}T[0-9]{6}Z$ ]]; then
  fail "the report was not alone under a dot-name while it was scrubbed: '$(printf '%s' "$while_scrubbing" | tr '\n' ' ')'"
fi
assert_equals "$(ls -A "$CRASH_REPORTS_DIR/$SERVER_ID" | grep -c .)" "1" "an unfinished report was left beside the report"
report_dir="$(only_report)"
assert_report_clean rconpass1
unset RCON_PASSWORD
teardown

echo "the crash report never scrubs through a symlink"
setup
export RCON_PASSWORD=rconpass1
printf 'rconpass1' > "$workdir/elsewhere"
ln -s "$workdir/elsewhere" "$MINIDUMP_DIR/linked.dmp"
EXTRA_GAME_PARAMS="+map de_inferno" write_crash_report 1 "$(date -u +%s)" "" "$workdir/none" "$workdir/none" > /dev/null
assert_equals "$(cat "$workdir/elsewhere")" "rconpass1" "scrubbing wrote through a symlink"
unset RCON_PASSWORD
teardown

echo "the crash report is not kept when a file of it cannot be scrubbed"
if [ "$(id -u)" = "0" ]; then
  echo "  skipped: root can write a read-only file"
else
  setup
  printf 'MDMP+sv_setsteamaccount ABC123' > "$MINIDUMP_DIR/$DUMP"
  chmod 0400 "$MINIDUMP_DIR/$DUMP"
  output="$(EXTRA_GAME_PARAMS="+sv_setsteamaccount ABC123 +map de_inferno" write_crash_report 1 "$(date -u +%s)" "" "$workdir/none" "$workdir/none")"
  if [ -n "$(ls -A "$CRASH_REPORTS_DIR/$SERVER_ID" 2> /dev/null)" ]; then
    fail "a report with a file that could not be scrubbed was kept"
  fi
  assert_contains "$output" "unable to scrub secrets" "the container log does not say why no report was saved"
  teardown
fi

echo "the crash report is not kept when its secrets cannot be scrubbed"
setup
perl() {
  return 1
}
printf 'MDMP+sv_setsteamaccount ABC123' > "$MINIDUMP_DIR/$DUMP"
output="$(EXTRA_GAME_PARAMS="+sv_setsteamaccount ABC123 +map de_inferno" write_crash_report 1 "$(date -u +%s)" "" "$workdir/none" "$workdir/none")"
unset -f perl
if [ -n "$(ls -A "$CRASH_REPORTS_DIR/$SERVER_ID" 2> /dev/null)" ]; then
  fail "a report that could not be scrubbed was kept"
fi
assert_contains "$output" "unable to scrub secrets" "the container log does not say why no report was saved"
teardown

if [ "$failures" -gt 0 ]; then
  echo "$failures failure(s)" >&2
  exit 1
fi

echo "all launch secret tests passed"
