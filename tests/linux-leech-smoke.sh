#!/usr/bin/env bash
set -euo pipefail

mango=$(realpath "${1:?Pass the path to the published Mango executable}")
state=$(mktemp -d)
host=
fixture=
cleanup() {
    if [[ -n "$host" ]]; then
        kill "$host" 2>/dev/null || true
        wait "$host" 2>/dev/null || true
    fi
    if [[ -n "$fixture" ]]; then
        kill "$fixture" 2>/dev/null || true
        wait "$fixture" 2>/dev/null || true
    fi
    rm -rf -- "$state"
}
trap cleanup EXIT

# A long TMPDIR must not prevent the host and control command from connecting.
export TMPDIR="$state/$(printf '%0100d' 0)"
mkdir "$TMPDIR"
start_mango() {
    "$mango" --data-dir "$state/data" --port 0 --peer-port 55381 &
    host=$!
    for (( attempt = 0; attempt < 100; attempt++ )); do
        if url=$("$mango" --data-dir "$state/data" --url 2>/dev/null); then break; fi
        kill -0 "$host"
        sleep 0.1
    done
    origin=${url%%/#session=*}
    session=${url##*#session=}
}
stop_mango() {
    "$mango" --data-dir "$state/data" --quit
    wait "$host"
    host=
}
local_api() {
    curl -fsS -H "Authorization: Bearer $session" -H 'Content-Type: application/json' "$@"
}
start_mango
[[ "$origin" == http://127.0.0.1:* && -n "$session" ]]
[[ $(stat -c %a "$state/data") == 700 ]]
[[ $(stat -c %a "$state/data/network.json") == 600 ]]
[[ $(curl -sS -o /dev/null -w '%{http_code}' "$origin/api/local/settings") == 401 ]]
settings=$(curl -fsS -H "Authorization: Bearer $session" "$origin/api/local/settings")
[[ "$settings" == *'"role":"leech"'* ]]
[[ $(curl -fsS -H "Authorization: Bearer $session" "$origin/api/local/providers") == *'"endpoints":[]'* ]]

if "$mango" --data-dir "$state/data" --join 100.64.0.10 71823744-3100-4a7d-a610-4fc993d1928b </dev/null; then
    echo 'Joining while the host is running unexpectedly succeeded.' >&2
    exit 1
fi
if "$mango" --data-dir "$state/data" --pair invalid-pairing-code </dev/null; then
    echo 'An invalid pairing code unexpectedly succeeded.' >&2
    exit 1
fi

python3 - "$state/fixture-port" <<'PY' &
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import sys

class Provider(BaseHTTPRequestHandler):
    loaded = False
    instance = 'fd162678-a33e-4c18-a660-5faa945a231f'

    def reply(self, body, status=200):
        self.send_response(status)
        self.send_header('Content-Type', 'application/json')
        self.end_headers()
        self.wfile.write(json.dumps(body).encode())

    def do_GET(self):
        if self.headers.get('Authorization') != 'Bearer fixture-token':
            return self.reply({}, 401)
        if self.path != '/api/v1/models':
            return self.reply({}, 404)
        instances = [{'id': self.instance, 'busy': False,
                      'config': {'context_length': 2048, 'parallel': 3}}] if Provider.loaded else []
        self.reply({'version': 'fixture', 'max_loaded_models': 1, 'loads_settled': True, 'models': [
            {'key': 'fixture-embeddings', 'type': 'embedding', 'max_context_length': 2048,
             'embedding_dimensions': 3, 'loaded_instances': instances}]})

    def do_POST(self):
        if self.headers.get('Authorization') != 'Bearer fixture-token':
            return self.reply({}, 401)
        if self.headers.get('Transfer-Encoding') == 'chunked':
            chunks = []
            while size := int(self.rfile.readline().split(b';', 1)[0], 16):
                chunks.append(self.rfile.read(size))
                self.rfile.readline()
            self.rfile.readline()
            body = json.loads(b''.join(chunks))
        else:
            body = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
        if self.path == '/api/v1/models/load' and body.get('model') == 'fixture-embeddings':
            Provider.loaded = True
            self.reply({'instance_id': self.instance, 'status': 'loaded'})
        elif self.path == '/api/v1/models/unload' and body.get('instance_id') == self.instance:
            Provider.loaded = False
            self.reply({'instance_id': self.instance})
        elif self.path == '/v1/embeddings' and Provider.loaded and body.get('model') == self.instance:
            self.reply({'object': 'list', 'model': self.instance, 'data': [
                {'object': 'embedding', 'index': 0, 'embedding': [0.125, 0.25, 0.5]}],
                'usage': {'prompt_tokens': 4, 'total_tokens': 4}})
        else:
            self.reply({}, 404)

    def log_message(self, *_):
        pass

server = ThreadingHTTPServer(('127.0.0.1', 0), Provider)
Path(sys.argv[1]).write_text(str(server.server_port))
server.serve_forever()
PY
fixture=$!
for (( attempt = 0; attempt < 100; attempt++ )); do
    [[ -s "$state/fixture-port" ]] && break
    kill -0 "$fixture"
    sleep 0.1
done
fixture_origin="http://127.0.0.1:$(<"$state/fixture-port")"
endpoint=$(local_api -X PUT --data "{\"profile\":\"generic\",\"mode\":\"managed\",\"address\":\"$fixture_origin\",\"token\":\"fixture-token\"}" \
    "$origin/api/local/providers")
[[ "$endpoint" == *'"online":true'* && "$endpoint" == *'"canLoad":true'* && "$endpoint" == *'"canUnload":true'* ]]
[[ $(stat -c %a "$state/data/providers.json") == 600 ]]
[[ $(local_api "$origin/v1/models") == *'"data":[]'* ]]

printf '%s\n' '{"changes":{"role":"contributor"},"expected":{"role":"leech"}}' |
    "$mango" admin --data-dir "$state/data" settings patch --stdin >/dev/null
embedding='{"model":"fixture-embeddings","input":"portable Mango smoke check"}'
response=$(local_api --max-time 15 --data "$embedding" "$origin/v1/embeddings")
python3 -c 'import json,sys; r=json.load(sys.stdin); assert r["model"] == "fixture-embeddings" and r["data"][0]["embedding"] == [0.125, 0.25, 0.5]' <<< "$response"
[[ $(local_api "$origin/api/local/providers") == *'"slots":3'* ]]

stop_mango
start_mango
[[ $(local_api "$origin/api/local/settings") == *'"role":"contributor"'* ]]
[[ $(local_api --max-time 15 --data "$embedding" "$origin/v1/embeddings") == *'"embedding":[0.125,0.25,0.5]'* ]]
local_api -X PATCH --data '{"changes":{"role":"leech"},"expected":{"role":"contributor"}}' "$origin/api/local/settings" >/dev/null
[[ $(local_api "$origin/v1/models") == *'"data":[]'* ]]
stop_mango
[[ ! -e "$state/data/startup-error.txt" ]]
echo 'Linux headless default, managed embeddings and role persistence checks passed.'
