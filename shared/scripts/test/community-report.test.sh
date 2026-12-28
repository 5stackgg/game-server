#!/bin/bash
# Tests for community-report.sh, which sends the chat and stats of a CS:GO, CS:S or CS 1.6 server to the panel.
# Run: bash shared/scripts/test/community-report.test.sh

set -u

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "${SCRIPT_DIR}/../../.." && pwd)"

failures=0

fail() {
  echo "  FAIL: $1" >&2
  failures=$((failures + 1))
}

work="$(mktemp -d)"
reports="$work/reports"
mkdir -p "$reports"
echo 200 > "$work/answer"
: > "$work/got"

cat > "$work/panel.py" << 'EOP'
import http.server, os, sys

work = sys.argv[1]


class Panel(http.server.BaseHTTPRequestHandler):
    def do_POST(self):
        body = self.rfile.read(int(self.headers["Content-Length"])).decode()
        answer = int(open(work + "/answer").read())
        with open(work + "/got", "a") as out:
            out.write("%s %s %s %s\n" % (answer, self.path, self.headers["Authorization"], body))
        self.send_response(answer)
        self.end_headers()

    def log_message(self, *args):
        pass


server = http.server.HTTPServer(("127.0.0.1", 0), Panel)
with open(work + "/port.new", "w") as out:
    out.write(str(server.server_port))
os.rename(work + "/port.new", work + "/port")
server.serve_forever()
EOP
python3 -I "$work/panel.py" "$work" &
panel=$!
trap 'kill "$panel" 2> /dev/null; rm -rf "$work"' EXIT
for ((try = 0; try < 100; try++)); do
  [ -e "$work/port" ] && break
  sleep 0.1
done
[ -e "$work/port" ] || { echo "the fake panel did not start" >&2; exit 1; }

export API_DOMAIN="http://127.0.0.1:$(cat "$work/port")/" SERVER_ID="some-server" SERVER_API_PASSWORD="secret"
source "$REPO_DIR/shared/scripts/community-report.sh" "$reports"

left() {
  (cd "$reports" && ls)
}

echo "community-report.sh sends chat and stats in the order they were written"
echo 'one' > "$reports/100-000000001-chat.json"
echo 'two' > "$reports/100-000000002-roster.json"
echo 'three' > "$reports/100-000000003-chat.json"
echo 'half' > "$reports/100-000000004-chat.json.new"
send_waiting || fail "it says the panel did not take them"
expected="200 /sanctions/server/some-server/chat Bearer secret one

200 /sanctions/server/some-server/roster Bearer secret two

200 /sanctions/server/some-server/chat Bearer secret three"
[ "$(cat "$work/got")" = "$expected" ] || fail "the panel got: $(cat "$work/got")"
[ "$(left)" = "100-000000004-chat.json.new" ] || fail "left behind: $(left)"
rm "$reports/100-000000004-chat.json.new"

echo "community-report.sh sends the last stats of every map, not the ones before"
: > "$work/got"
for name in 100-000000005 100-000000006 200-000000001 200-000000002; do
  echo "$name" > "$reports/$name-roster.json"
done
send_waiting
[ "$(sed -n 's/.*secret //p' "$work/got" | xargs)" = "100-000000006 200-000000002" ] || fail "the panel got: $(cat "$work/got")"
[ -z "$(left)" ] || fail "left behind: $(left)"

echo "community-report.sh keeps what the panel does not take for now"
for answer in 500 401 403 404 429; do
  echo "$answer" > "$work/answer"
  echo 'later' > "$reports/300-000000001-chat.json"
  send_waiting > /dev/null && fail "it says the panel took them with $answer"
  [ "$(left)" = "300-000000001-chat.json" ] || fail "gone after $answer"
done

echo "community-report.sh drops what the panel will never take"
for answer in 400 413; do
  echo "$answer" > "$work/answer"
  echo 'bad' > "$reports/300-000000001-chat.json"
  send_waiting || fail "it waits after $answer"
  [ -z "$(left)" ] || fail "kept after $answer"
done

echo "community-report.sh keeps no more than the newest while the panel is away"
echo 500 > "$work/answer"
for ((i = 1; i <= 503; i++)); do
  printf -v name '400-%09d-chat.json' "$i"
  echo x > "$reports/$name"
done
send_waiting > /dev/null
[ "$(left | wc -l)" = "500" ] || fail "$(left | wc -l) are waiting"
[ -e "$reports/400-000000003-chat.json" ] && fail "the oldest is still there"
[ -e "$reports/400-000000503-chat.json" ] || fail "the newest is gone"

echo "community-report.sh takes the panel's domain with and without its scheme"
for domain in api.example.com https://api.example.com https://https://api.example.com/; do
  [ "$(API_DOMAIN="$domain" address)" = "https://api.example.com/sanctions/server/some-server" ] || fail "$domain became $(API_DOMAIN="$domain" address)"
done

if [ "$failures" -gt 0 ]; then
  echo "$failures failed" >&2
  exit 1
fi
echo "All passed"
