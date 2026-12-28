#!/bin/bash
# Tests for match-log.sh, which sends the log of a CS:S or CS 1.6 match to the panel.
# Run: bash shared/scripts/test/match-log.test.sh

set -u

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "${SCRIPT_DIR}/../../.." && pwd)"

failures=0

fail() {
  echo "  FAIL: $1" >&2
  failures=$((failures + 1))
}

work="$(mktemp -d)"
match="$work/match"
mkdir -p "$match/log" "$match/addresses" "$match/backup" "$work/got"
echo 200 > "$work/answer"

cat > "$work/panel.py" << 'EOP'
import http.server, os, sys

work = sys.argv[1]


class Panel(http.server.BaseHTTPRequestHandler):
    def do_POST(self):
        body = self.rfile.read(int(self.headers["Content-Length"]))
        answer = int(open(work + "/answer").read())
        name = self.path.strip("/").replace("/", "-")
        with open(work + "/got/" + name + ".requests", "a") as out:
            out.write("%d %s %s\n" % (answer, self.headers["x-logbytes-beginoffset"], self.headers["x-timestamp"]))
        if answer == 200:
            with open(work + "/got/" + name, "ab") as out:
                out.write(body)
        self.send_response(answer)
        self.end_headers()

    def log_message(self, *args):
        pass


server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Panel)
with open(work + "/port.new", "w") as out:
    out.write(str(server.server_port))
os.rename(work + "/port.new", work + "/port")
server.serve_forever()
EOP
python3 -I "$work/panel.py" "$work" &
panel=$!
sender=""
cleanup() {
  [ -n "$sender" ] && kill -- "-$sender" 2> /dev/null
  kill "$panel" 2> /dev/null
  rm -rf "$work"
}
trap cleanup EXIT

wait_for() {
  local try
  for ((try = 0; try < 100; try++)); do
    eval "$1" && return 0
    sleep 0.1
  done
  return 1
}

wait_for '[ -e "$work/port" ]' || { echo "the fake panel did not start" >&2; exit 1; }
port="$(cat "$work/port")"

setsid bash "$REPO_DIR/shared/scripts/match-log.sh" "$match" &
sender=$!

echo "a map's log is sent from its first line"
printf 'Loading map "de_dust2"\nbefore the address\n' > "$match/log/1.log"
echo "log/1.log" > "$match/logs"
echo "http://127.0.0.1:$port/one" > "$match/addresses/1"
wait_for 'cmp -s "$match/log/1.log" "$work/got/one"' || fail "the panel got: $(cat "$work/got/one" 2>&1)"
grep -qE '^200 0 [0-9]{2}/[0-9]{2}/[0-9]{4} - [0-9:]{8}\.[0-9]{3}$' "$work/got/one.requests" || fail "the request was: $(cat "$work/got/one.requests")"

echo "a line is sent once it is whole, with its place in bytes"
printf 'Šime says hi' >> "$match/log/1.log"
sleep 0.6
grep -q "says hi" "$work/got/one" && fail "half a line was sent"
printf ' there\nnext\n' >> "$match/log/1.log"
wait_for 'cmp -s "$match/log/1.log" "$work/got/one"' || fail "the panel got: $(cat "$work/got/one")"
size="$(wc -c < "$match/log/1.log")"
printf 'last\n' >> "$match/log/1.log"
wait_for 'grep -q "^200 $size " "$work/got/one.requests"' || fail "no request began at byte $size: $(cat "$work/got/one.requests")"

echo "lines the panel could not take are sent again"
for answer in 500 404; do
  echo "$answer" > "$work/answer"
  printf 'while it answered %s\n' "$answer" >> "$match/log/1.log"
  wait_for 'grep -q "^$answer " "$work/got/one.requests"' || fail "nothing was sent while the panel answered $answer"
  echo 200 > "$work/answer"
  wait_for 'cmp -s "$match/log/1.log" "$work/got/one"' || fail "the panel got: $(cat "$work/got/one")"
done

echo "a second address gets the whole log beside the first"
echo "http://127.0.0.1:$port/two" > "$match/addresses/2"
wait_for 'cmp -s "$match/log/1.log" "$work/got/two"' || fail "the second address got: $(cat "$work/got/two" 2>&1)"

echo "the next map's log follows the last line of this one, from byte 0"
for ((line = 0; line < 20000; line++)); do echo "a long log, line $line of many of them"; done >> "$match/log/1.log"
printf 'Loading map "de_nuke"\n' > "$match/log/2.log"
echo "log/2.log" >> "$match/logs"
for name in one two; do
  wait_for 'cat "$match/log/1.log" "$match/log/2.log" | cmp -s - "$work/got/$name"' || fail "address $name missed lines at the map change"
  [ "$(tail -n 1 "$work/got/$name.requests" | cut -d' ' -f2)" = 0 ] || fail "the new map did not begin at byte 0 for $name"
done

echo "an address the panel is done with is dropped"
echo 410 > "$work/answer"
printf 'after the match\n' >> "$match/log/2.log"
wait_for '[ ! -e "$match/addresses/1" ] && [ ! -e "$match/addresses/2" ]' || fail "still there: $(ls "$match/addresses")"

echo "a sender that died is replaced"
echo 200 > "$work/answer"
echo "http://127.0.0.1:$port/three" > "$match/addresses/3"
wait_for 'cmp -s "$match/log/2.log" "$work/got/three"' || fail "the third address got: $(cat "$work/got/three" 2>&1)"
pkill -P "$sender" 2> /dev/null
rm -f "$work/got/three"
wait_for 'cmp -s "$match/log/2.log" "$work/got/three"' || fail "nothing was sent after the sender died"

echo "the rounds of a match stay while it goes on, also over a restart"
restart() {
  kill -- "-$sender" 2> /dev/null
  wait "$sender" 2> /dev/null
  rm -f "$match/addresses"/*
  setsid bash "$REPO_DIR/shared/scripts/match-log.sh" "$match" &
  sender=$!
}
address() {
  rm -f "$work/got/$1-$2"
  echo "http://127.0.0.1:$port/$1/$2" > "$match/addresses/$3"
  wait_for '[ -s "$work/got/'"$1-$2"'" ]' || fail "nothing was sent to $1/$2"
}
restart
echo "of a match before" > "$match/backup/fivestack_0_round01.txt"
address match-1 token 4
[ ! -e "$match/backup/fivestack_0_round01.txt" ] || fail "the rounds of an unknown match were kept"
echo "round 3" > "$match/backup/fivestack_1_round03.txt"
address match-1 token 5
restart
address match-1 token 6
[ -e "$match/backup/fivestack_1_round03.txt" ] || fail "the rounds of the match that goes on are gone"

echo "the rounds of a match go before another one"
address match-2 token 7
[ ! -e "$match/backup/fivestack_1_round03.txt" ] || fail "the rounds of the last match are still there"

echo "the last match's address does not take the new one's rounds"
echo "round 1" > "$match/backup/fivestack_2_round01.txt"
rm -f "$match/addresses/7"
sleep 1
address match-2 token 8
[ -e "$match/backup/fivestack_2_round01.txt" ] || fail "the rounds of the match being played are gone"

if [ "$failures" -gt 0 ]; then
  echo "$failures failure(s)" >&2
  exit 1
fi
echo "all passed"
