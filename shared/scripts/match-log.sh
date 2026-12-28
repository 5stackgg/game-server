#!/bin/bash

# CS:S and CS 1.6 cannot send their log over HTTP the way CS:GO does
# (logaddress_add_http). The match plugin writes the log to a file for each map
# and an address to a file for each address, and this sends the one to the other
# with the headers CS:GO sends.
#   logs           a line for each map's log, the newest last
#   log/<name>     what was logged on that map
#   addresses/<n>  where to send it; removed once the panel answers 410
#   backup/<name>  the rounds of a match, which outlive a restart of the server;
#                  removed once another match has its address here

# Offsets count bytes.
export LC_ALL=C

MATCH_DIR="${1:?the folder of the match plugin}"
MAX_BODY=262144

# Sleeps without starting a process, ten times a second for days.
exec {never}<> <(:)
nap() {
  read -r -t "$1" -u "$never" || true
}

# Prints the status of the answer, or 000 without one. The address is a secret,
# so it stays off the command line.
post() {
  local address="$1" offset="$2" now="$EPOCHREALTIME" stamp
  printf -v stamp '%(%m/%d/%Y - %H:%M:%S)T.%s' "${now%.*}" "${now#*.}"
  curl -sS -o /dev/null -w '%{http_code}' --max-time 15 \
    -K <(printf 'url = "%s"\n' "$address") \
    -H "Content-Type: text/plain" -H "Expect:" \
    -H "x-timestamp: ${stamp:0:25}" -H "x-logbytes-beginoffset: ${offset}" \
    --data-binary @- 2> /dev/null
}

# The path of the log on that line of the list, once there is one.
log_at() {
  local line number=0
  while read -r line; do
    number=$((number + 1))
    if [ "$number" -eq "$1" ]; then
      echo "${MATCH_DIR}/${line}"
      return 0
    fi
  done < "${MATCH_DIR}/logs"
  return 1
}

# Sends the map being played from its first line, and every map after it.
forward() {
  local file="$1" address number log fd offset part body line status ended
  read -r address < "$file"
  number="$(wc -l < "${MATCH_DIR}/logs")"

  while log="$(log_at "$number")"; do
    exec {fd}< "$log" || return
    offset=0
    part=""
    body=""
    ended=""
    while true; do
      while [ "${#body}" -lt "$MAX_BODY" ]; do
        if IFS= read -r -u "$fd" line; then
          body+="${part}${line}"$'\n'
          part=""
        else
          part+="$line"
          break
        fi
      done

      if [ -z "$body" ]; then
        # The next map's log is listed only after this one was closed, so a last
        # look at this one sees all of it.
        [ -n "$ended" ] && break
        if [ "$(wc -l < "${MATCH_DIR}/logs")" -gt "$number" ]; then
          ended=1
        else
          nap 0.2
        fi
        [ -e "$file" ] || return
        continue
      fi
      ended=""

      status="$(printf '%s' "$body" | post "$address" "$offset")"
      case "$status" in
        410)
          rm -f "$file"
          return
          ;;
        # Taken, or too long to ever be.
        2?? | 413) ;;
        # Not taken for now: the same lines again.
        *)
          [ -e "$file" ] || return
          nap 1
          continue
          ;;
      esac
      offset=$((offset + ${#body}))
      body=""
    done
    exec {fd}<&-
    number=$((number + 1))
  done
}

# An address ends in /<match>/<token>.
keep_rounds_of() {
  local address match kept="" last="${MATCH_DIR}/backup/.match"
  # An address the last match left behind is older.
  [ "$1" -nt "$last" ] || return
  read -r address < "$1" || return
  match="${address%/*}"
  match="${match##*/}"
  [ -e "$last" ] && read -r kept < "$last"
  [ "$match" = "$kept" ] || rm -f "${MATCH_DIR}/backup"/*
  echo "$match" > "$last"
  touch -r "$1" "$last"
}

if [ "${BASH_SOURCE[0]}" != "$0" ]; then
  return 0
fi

declare -A sending
while true; do
  for file in "${MATCH_DIR}/addresses"/*; do
    [ -s "$file" ] && keep_rounds_of "$file"
    # One that stopped early starts over; the panel skips what it has.
    if [ -s "$file" ] && ! kill -0 "${sending[$file]:-none}" 2> /dev/null; then
      forward "$file" &
      sending[$file]=$!
    fi
  done
  nap 0.5
done
