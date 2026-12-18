#!/bin/bash

# On the node's demos volume (/opt/5stack/demos) because it is the one volume
# both match and dedicated servers mount, and it outlives the container. The
# demo uploader only ever touches .dem files.
CRASH_REPORTS_DIR="/opt/demos/.crash-reports"

# Per server, so a crash loop cannot fill the demos volume.
CRASH_REPORTS_KEPT=10

CONSOLE_TAIL_LINES=2000

# Secrets shorter than this, in bytes, are left in a report: scrubbing them
# would blank bytes that only happen to match.
SECRET_MIN_LENGTH=6

# Where the engine's crash handler writes minidumps, inside the container.
MINIDUMP_DIR="/tmp/dumps"

# SwiftlyS2 takes the crash signals over from the engine's handler and writes
# its own dump here instead, under the instance, in a folder per start and
# beside what it could read out of it. This is the container's own disk and
# goes when the container does.
SWIFTLY_CRASH_DIR="game/csgo/addons/swiftlys2/dumps/crashreport"

CONSOLE_PIPE_DIR="/tmp"

# Runs the server and, when it crashes, saves a report before the container
# exits and takes /tmp with it. SIGUSR1 is how the panel stops a server.
run_server() {
  local started_at
  started_at="$(date -u +%s)"

  # Read up front: steam.inf is in the node's shared install, which a game
  # update can replace underneath a running server.
  local game_version
  game_version="$(game_version)"

  local console_pipe
  console_pipe="$(mktemp -u "${CONSOLE_PIPE_DIR}/console.XXXXXX")"
  mkfifo "$console_pipe"

  local console_file="${console_pipe}.log"
  local map_file="${console_pipe}.map"

  console_tail "$console_file" "$map_file" < "$console_pipe" &
  local console_pid=$!

  trap 'echo "Received signal to stop the match"; exit 0' SIGUSR1

  # setsid puts the server in its own process group, so anything it leaves
  # behind holding the console can be stopped once it exits. The engine's
  # stdout is block buffered into a pipe, so without stdbuf a crash loses the
  # last few KB of console, which is where the cause is. CS:GO's srcds_linux
  # is 32-bit and cannot preload the 64-bit libstdbuf.
  if [ "${GAME_ID}" = "740" ]; then
    setsid "$@" > "$console_pipe" 2>&1 &
  else
    setsid stdbuf -oL "$@" > "$console_pipe" 2>&1 &
  fi
  local server_pid=$!

  wait "$server_pid"
  local status=$?

  # A stop that lands while the report is being written still gets its clean
  # exit, but not before the report is saved.
  local stop_requested=""
  trap 'stop_requested=1' SIGUSR1

  kill -TERM -- "-${server_pid}" 2> /dev/null
  await_console_tail "$console_pid"
  rm -f "$console_pipe"

  if server_crashed "$status"; then
    write_crash_report "$status" "$started_at" "$game_version" "$console_file" "$map_file"
  fi

  if [ -n "$stop_requested" ]; then
    echo "Received signal to stop the match"
    return 0
  fi

  return "$status"
}

# Passes the console through to the container log a line at a time, keeping
# the last lines and the map, which are written once the console closes. mawk
# holds lines back until its read buffer fills without -W interactive. exec,
# so the pid run_server waits on and kills is mawk's own.
console_tail() {
  local console_file="$1"
  local map_file="$2"

  exec mawk -W interactive -v keep="$CONSOLE_TAIL_LINES" -v console_file="$console_file" -v map_file="$map_file" '
    { print; ring[NR % keep] = $0 }
    /^Host activate: (Loading|Changelevel) \(/ {
      map = $0
      sub(/^[^(]*\(/, "", map)
      sub(/\).*$/, "", map)
    }
    END {
      first = NR > keep ? NR - keep + 1 : 1
      for (line = first; line <= NR; line++) {
        print ring[line % keep] > console_file
      }
      if (map != "") {
        print map > map_file
      }
    }
  '
}

# Bounded: a child that left the server's process group can hold the console
# open past its exit, and the container must still stop. The console is then
# lost, which the report records.
await_console_tail() {
  local console_pid="$1"
  local waited=0

  while kill -0 "$console_pid" 2> /dev/null; do
    if [ "$waited" -ge 50 ]; then
      kill "$console_pid" 2> /dev/null
      return 1
    fi

    sleep 0.1
    waited=$((waited + 1))
  done

  wait "$console_pid" 2> /dev/null
}

server_crashed() {
  local status="$1"

  [ "$status" -ne 0 ] || compgen -G "${MINIDUMP_DIR}/*" > /dev/null
}

# Keyed by SERVER_ID so a report traces back to the server that crashed. A
# match server's id is an on-demand slot that is reused, so the match is
# recorded alongside it.
write_crash_report() (
  local status="$1"
  local started_at="$2"
  local game_version="$3"
  local console_file="$4"
  local map_file="$5"

  local crashed_at
  crashed_at="$(date -u +%s)"

  local server="${SERVER_ID:-unknown}"
  local report
  report="$(date -u -d "@${crashed_at}" +%Y%m%dT%H%M%SZ)"
  local report_dir="${CRASH_REPORTS_DIR}/${server}/${report}"
  local unfinished=".${report}"

  if ! enter_crash_reports "$server" || ! remove_unfinished_reports || [ -e "$report" ] || [ -L "$report" ] ||
    ! mkdir -- "$unfinished" || ! enter_report_folder "$unfinished"; then
    echo "---Server exited with status ${status}; unable to save a crash report to ${report_dir}---"
    return 1
  fi

  local console_saved=false
  if [ -f "$console_file" ] && mv -T -- "$console_file" console.log; then
    console_saved=true
  fi

  local map=""
  if [ -f "$map_file" ]; then
    map="$(cat "$map_file")"
    rm -f "$map_file"
  fi

  local minidumps=0
  local dump
  for dump in "${MINIDUMP_DIR}"/*; do
    if [ -f "$dump" ] && mv -T -- "$dump" "${dump##*/}"; then
      minidumps=$((minidumps + 1))
    fi
  done

  local swiftly_file
  for swiftly_file in "${INSTANCE_SERVER_DIR}/${SWIFTLY_CRASH_DIR}"/*/*; do
    if [ -f "$swiftly_file" ] && mv -T -- "$swiftly_file" "${swiftly_file##*/}"; then
      case "$swiftly_file" in
        *.dmp) minidumps=$((minidumps + 1)) ;;
      esac
    fi
  done

  set -o noclobber
  {
    echo "server_id=${SERVER_ID:-}"
    echo "match_id=${MATCH_ID:-}"
    echo "server_type=${SERVER_TYPE:-}"
    echo "host=$(hostname)"
    echo "exit_status=${status}"
    echo "started_at=$(date -u -d "@${started_at}" +%Y-%m-%dT%H:%M:%SZ)"
    echo "crashed_at=$(date -u -d "@${crashed_at}" +%Y-%m-%dT%H:%M:%SZ)"
    echo "map=${map}"
    echo "image=${GAME_SERVER_IMAGE:-}"
    echo "image_version=${RELEASE_VERSION:-}"
    echo "game_id=${GAME_ID:-}"
    echo "game_version=${game_version}"
    echo "enabled_plugins=${ENABLED_PLUGINS:-}"
    echo "launch_params=$(redact_launch_params "${EXTRA_GAME_PARAMS:-}")"
    echo "minidumps=${minidumps}"
    echo "console_saved=${console_saved}"
  } > crash.txt

  if ! scrub_secrets; then
    enter_crash_reports "$server" && rm -rf -- "$unfinished"
    echo "---Server exited with status ${status}; unable to scrub secrets out of a crash report, so none was saved to ${report_dir}---"
    return 1
  fi

  if ! enter_crash_reports "$server" || [ -e "$report" ] || [ -L "$report" ] || ! mv -T -- "$unfinished" "$report"; then
    echo "---Server exited with status ${status}; unable to save a crash report to ${report_dir}---"
    return 1
  fi

  prune_crash_reports "${CRASH_REPORTS_DIR}/${server}"

  echo "---Server exited with status ${status}; crash report saved to ${report_dir}---"
)

game_version() {
  local steam_inf

  for steam_inf in "${INSTANCE_SERVER_DIR}/game/csgo/steam.inf" "${INSTANCE_SERVER_DIR}/csgo/steam.inf"; do
    if [ -f "$steam_inf" ]; then
      sed -n 's/^PatchVersion=//p' "$steam_inf" | tr -d '\r'
      return
    fi
  done
}

redact_launch_params() {
  local launch_words launch_secrets

  read_launch_params "$1"
  printf '%s' "${launch_words[*]}"
}

# Split as server.sh splits EXTRA_GAME_PARAMS. The engine gives a + command
# every word up to the next + or - argument, so a secret followed by another
# argument has no value, and a quoted one runs to its closing quote.
read_launch_params() {
  local words=()
  local value=()
  local word
  local state=""

  launch_words=()
  launch_secrets=()

  read -rd '' -a words <<< "$1"

  for word in "${words[@]}"; do
    case "$state" in
      first)
        if [[ "$word" != [+-]* ]]; then
          launch_words+=("<redacted>")
          value=("$word")
          state="$(launch_value_state "$word")"
          continue
        fi
        ;;
      quoted)
        value+=("$word")
        if [[ "$word" == *\" ]]; then
          state=rest
        fi
        continue
        ;;
      rest)
        if [[ "$word" != [+-]* ]]; then
          value+=("$word")
          continue
        fi
        add_launch_secret "${value[@]}"
        ;;
    esac

    state=""

    if [[ "$word" == *=?* ]] && secret_launch_param "${word%%=*}"; then
      launch_words+=("${word%%=*}=<redacted>")
      value=("${word#*=}")
      state="$(launch_value_state "${word#*=}")"
      continue
    fi

    launch_words+=("$word")

    if secret_launch_param "${word%%=*}"; then
      state=first
    fi
  done

  if [ "$state" = quoted ] || [ "$state" = rest ]; then
    add_launch_secret "${value[@]}"
  fi
}

launch_value_state() {
  if [[ "$1" == \"* && "$1" != ?*\" ]]; then
    echo quoted
  else
    echo rest
  fi
}

# Each word as the server's command line holds it, and the whole value as the
# engine joins it, with and without its quotes.
add_launch_secret() {
  local joined="$*"

  launch_secrets+=("$@" "$joined")
  joined="${joined#\"}"
  launch_secrets+=("${joined%\"}")
}

secret_launch_param() {
  case "${1,,}" in
    [+-]*password* | [+-]*token* | [+-]*key* | [+-]*secret* | [+-]*steamaccount*) return 0 ;;
  esac

  return 1
}

secret_values() {
  local launch_words launch_secrets
  local name

  read_launch_params "${EXTRA_GAME_PARAMS:-}"
  printf '%s\0' "${launch_secrets[@]}"

  for name in $(compgen -e); do
    case "${name^^}" in
      *PASSWORD* | *TOKEN* | *KEY* | *SECRET*) printf '%s\0' "${!name-}" ;;
    esac
  done
}

# A minidump holds the server's command line and environment whole, so every
# file of the report has each secret overwritten by as many Xs, which keeps a
# dump's layout. Secrets are found by value, and at any length by the name in
# front of them: a launch argument, a console command or RCON echo, an
# environment variable, or the token in the server log's address.
scrub_secrets() {
  secret_values | perl -e '
    use strict;
    use Fcntl qw(O_RDONLY O_RDWR O_NOFOLLOW);
    use IO::Handle;

    my $min = shift @ARGV;
    my %seen;
    my @secrets = do { local $/ = "\0"; binmode STDIN; map { chomp; $_ } <STDIN> };
    @secrets = grep { length($_) >= $min && !$seen{$_}++ } @secrets;

    my $name = qr/[A-Za-z0-9_]*(?:password|token|key|secret|steamaccount)[A-Za-z0-9_]*(?![A-Za-z0-9_])/i;
    my @named = (
      qr/(?<![A-Za-z0-9_])[+-]$name\0(?![+-]|<redacted>)(?|"([^"]*)"(?=\0)|([^\0]*)(?=\0))/,
      qr/(?<![A-Za-z0-9_])[+-]$name(?:[ \t]+(?![+-])|=)(?!<redacted>)(?|"([^"\0\n]*)"|([^\s\0"]+))/,
      qr/(?<![A-Za-z0-9_+-])"?(?=[A-Za-z0-9]*_)$name"?(?:[ \t]*=[ \t]*|[ \t]+)(?!<redacted>)(?|"([^"\0\n]*)"|([^\s\0";]+))/,
      qr/(?<![A-Za-z0-9_+-])$name=(?!<redacted>)([^\0\n]*)/,
      qr{/matches/server-log/[^/\s"\0]+/[^/\s"\0]+/([^/\s"\0]+)},
    );
    my $failed = 0;

    opendir(my $dir, ".") or exit 1;
    for my $entry (readdir $dir) {
      next if -l $entry || !-f _;
      my $file;
      if (!sysopen($file, $entry, O_RDWR | O_NOFOLLOW) || !-f $file) {
        $failed = 1;
        next;
      }

      my $data = "";
      my $read;
      while ($read = sysread($file, $data, 1 << 20, length $data)) {}
      if (!defined $read) {
        $failed = 1;
        next;
      }

      my @hits;
      for my $secret (@secrets) {
        my $at = 0;
        while (($at = index($data, $secret, $at)) >= 0) {
          push @hits, [$at, length $secret];
          $at++;
        }
      }
      for my $pattern (@named) {
        while ($data =~ /$pattern/g) {
          push @hits, [$-[1], $+[1] - $-[1]];
        }
      }

      if (@hits) {
        for my $hit (@hits) {
          my $value = substr($data, $hit->[0], $hit->[1]);
          $value =~ tr/\0/X/c;
          substr($data, $hit->[0], $hit->[1]) = $value;
        }
        my $written = 0;
        if (sysseek($file, 0, 0)) {
          while ($written < length $data) {
            my $wrote = syswrite($file, $data, length($data) - $written, $written);
            last if !$wrote;
            $written += $wrote;
          }
        }
        $failed = 1 if $written != length $data;
      }

      $file->sync or $failed = 1;
      close($file) or $failed = 1;
    }

    my $here;
    sysopen($here, ".", O_RDONLY) && $here->sync or $failed = 1;
    exit $failed;
  ' "$SECRET_MIN_LENGTH"
}

# A report is written under a dot-name and renamed once it is scrubbed, so one
# left by a kill mid-way is never listed, pruned as a report, or shipped.
remove_unfinished_reports() {
  local folder

  for folder in .*; do
    if [[ "$folder" =~ ^\.[0-9]{8}T[0-9]{6}Z$ ]] && [ -d "$folder" ] && [ ! -L "$folder" ]; then
      rm -rf -- "$folder" || return 1
    fi
  done
}

# Every game pod on the node shares this volume, so any folder on the way to a
# report can be a symlink planted to steer a write or a delete somewhere else.
# Each folder is entered on its own and checked to be the one it was named as;
# from inside, only relative names are used, and files go in with mv -T and
# noclobber, which replace or refuse a planted link instead of following it.
# Changes directory, so only for a subshell.
enter_crash_reports() {
  local folder

  cd -P -- "$(dirname -- "$CRASH_REPORTS_DIR")" || return 1

  for folder in "$(basename -- "$CRASH_REPORTS_DIR")" "$1"; do
    mkdir -- "$folder" 2> /dev/null
    enter_report_folder "$folder" || return 1
  done
}

enter_report_folder() {
  local folder="$1"
  local expected
  expected="$(pwd -P)"
  expected="${expected%/}/${folder}"

  if ! cd -P -- "$folder" 2> /dev/null || [ "$(pwd -P)" != "$expected" ]; then
    echo "---${expected} is a symlink or outside ${CRASH_REPORTS_DIR}; leaving its crash reports alone---"
    return 1
  fi
}

# Report directories are named by UTC time, so name order is age order. Only
# real directories with that name are reports: the volume is shared by every
# game pod on the node, and rm -rf through a symlink deletes what it points at.
prune_crash_reports() (
  local server_dir="$1"
  local reports=()
  local report

  if ! enter_crash_reports "${server_dir#"$CRASH_REPORTS_DIR"/}"; then
    return 1
  fi

  for report in *; do
    if [[ "$report" =~ ^[0-9]{8}T[0-9]{6}Z$ ]] && [ -d "$report" ] && [ ! -L "$report" ]; then
      reports+=("$report")
    fi
  done

  local excess=$((${#reports[@]} - CRASH_REPORTS_KEPT))
  local index

  for ((index = 0; index < excess; index++)); do
    rm -rf -- "${reports[$index]}"
  done
)
