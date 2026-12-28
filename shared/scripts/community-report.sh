#!/bin/bash

# The older games' community plugin cannot reach the panel by itself. It leaves
# each report as a file, named so that they sort in the order they were made,
# and this sends them on:
#   <start>-<number>-chat.ini    lines players wrote
#   <start>-<number>-roster.ini  who is on, with everybody's totals
# Their content is JSON, but the engine hands a .json file to any player who asks.

export LC_ALL=C
shopt -s nullglob

REPORT_DIR="${1:?the folder of the community plugin}"
MAX_WAITING=500
# How often one report may be refused before the ones behind it go first.
MAX_REFUSED=10
refused_file=""
refused=0

exec {never}<> <(:)
nap() {
  read -r -t "$1" -u "$never" || true
}

# The domain comes with or without its scheme, and has come with it twice.
address() {
  local domain="${API_DOMAIN%/}" scheme="https://"
  while [[ "$domain" =~ ^(https?://)(.*)$ ]]; do
    scheme="${BASH_REMATCH[1]}"
    domain="${BASH_REMATCH[2]}"
  done
  echo "${scheme}${domain}/sanctions/server/${SERVER_ID}"
}

# Prints the status of the answer, or 000 without one. The password stays off
# the command line.
post() {
  curl -sS -o /dev/null -w '%{http_code}' --max-time 15 \
    -K <(printf 'header = "Authorization: Bearer %s"\n' "$SERVER_API_PASSWORD") \
    -H "Content-Type: application/json" -H "Expect:" \
    --data-binary "@$1" "$(address)/$2" 2> /dev/null
}

# Sends what waits, oldest first. Fails when the panel does not take it for now.
send_waiting() {
  local waiting=("$REPORT_DIR"/*-*-*.ini) file next kind start i status
  local extra=$((${#waiting[@]} - MAX_WAITING))
  for i in "${!waiting[@]}"; do
    file="${waiting[$i]}"
    kind="${file##*-}"
    kind="${kind%.ini}"
    start="${file##*/}"
    start="${start%%-*}"
    if [ "$i" -lt "$extra" ]; then
      rm -f "$file"
      continue
    fi
    # Totals: a later report of the same map says all that this one does.
    if [ "$kind" = "roster" ]; then
      for next in "${waiting[@]:$((i + 1))}"; do
        if [[ "$next" == "$REPORT_DIR/$start"-*-roster.ini ]]; then
          rm -f "$file"
          continue 2
        fi
      done
    fi

    status="$(post "$file" "$kind")"
    case "$status" in
      # Taken, or never going to be.
      2?? | 400 | 413) rm -f "$file" ;;
      *)
        # Away, busy or a wrong password says nothing about this one report.
        case "$status" in
          000 | 401 | 429 | 502 | 503 | 504 | 52? | 530) ;;
          *)
            [ "$file" = "$refused_file" ] || refused=0
            refused_file="$file"
            refused=$((refused + 1))
            if [ "$refused" -ge "$MAX_REFUSED" ]; then
              echo "community report: gave up on a ${kind}, the panel answered ${status} ${refused} times"
              rm -f "$file"
              refused=0
              continue
            fi
            ;;
        esac
        echo "community report: the panel answered ${status} to ${kind}"
        return 1
        ;;
    esac
  done
}

if [ "${BASH_SOURCE[0]}" != "$0" ]; then
  return 0
fi

wait=1
while true; do
  if send_waiting; then
    wait=1
  else
    wait=$((wait * 2 > 60 ? 60 : wait * 2))
  fi
  nap "$wait"
done
