#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
# ERM-501 provider comparison: two local control planes (native relay and
# cncnet-private) plus the pinned CnCNet tunnel container, all on loopback,
# then the adapter's comparison tests. Synthetic clients; no game.
#
#   BINDERY_CORE=/path/to/bindery-core deploy/provider-comparison/run.sh
#
# Needs docker, go, dotnet 8, curl.
set -euo pipefail
repo="$(cd "$(dirname "$0")/../.." && pwd)"
core="${BINDERY_CORE:?set BINDERY_CORE to a bindery-core checkout}"
image="$(sed -n 's/^ *image: \(ghcr.io\/cncnet\/.*@sha256:[0-9a-f]\{64\}\)$/\1/p' "$repo/UPSTREAM-REVISIONS.yaml")"
[ -n "$image" ] || { echo "no pinned tunnel image in UPSTREAM-REVISIONS.yaml" >&2; exit 1; }
work="$(mktemp -d)"
tunnel="bindery-comparison-tunnel-$$"
pids=()
cleanup() {
  for pid in "${pids[@]}"; do kill "$pid" 2>/dev/null || true; done
  docker rm -f "$tunnel" >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT

v2="${TUNNEL_V2_PORT:-53100}" native_http="${NATIVE_HTTP_PORT:-53110}"
native_udp="${NATIVE_UDP_PORT:-53111}" cncnet_http="${CNCNET_HTTP_PORT:-53120}"
docker run -d --name "$tunnel" -p "127.0.0.1:$v2:50000/tcp" -p "127.0.0.1:$v2:50000/udp" \
  --entrypoint /app/cncnet-server "$image" --name comparison --no-master-announce \
  --max-clients 16 --tunnel-v2-enabled --tunnel-v2-port 50000 >/dev/null

(cd "$core" && go build -o "$work/control-plane" ./cmd/bindery-external-runtime)
revision="$(git -C "$core" rev-parse HEAD)"
dirty=""
[ -z "$(git -C "$core" status --porcelain)" ] || dirty=" with uncommitted changes (not evidence for that commit)"
start() { # http-port provider relay-endpoint
  BINDERY_EXTERNAL_RUNTIME_ADDR="127.0.0.1:$1" BINDERY_RELAY_PROVIDER="$2" \
  BINDERY_RELAY_ENDPOINT="$3" BINDERY_RELAY_ADDR="127.0.0.1:${3##*:}" BINDERY_BUILD_REVISION="$revision" \
  BINDERY_STATE_PATH="$work/$2.json" "$work/control-plane" >"$work/$2.log" 2>&1 &
  pids+=($!)
}
start "$native_http" bindery-native "127.0.0.1:$native_udp"
start "$cncnet_http" cncnet-private "127.0.0.1:$v2"
for url in "http://127.0.0.1:$native_http/v1/sessions/none" "http://127.0.0.1:$cncnet_http/v1/sessions/none" "http://127.0.0.1:$v2/status"; do
  curl -s -o /dev/null --retry 60 --retry-delay 1 --retry-max-time 60 --retry-all-errors "$url" || {
    echo "$url did not answer within 60s" >&2; docker logs --tail 20 "$tunnel" >&2; tail -n 20 "$work"/*.log >&2; exit 1; }
done
# A dead control plane here means a port was already taken.
for pid in "${pids[@]}"; do kill -0 "$pid"; done

echo "tunnel image: $image"
echo "control plane: bindery-core $revision$dirty"
BINDERY_COMPARISON_NATIVE_URL="http://127.0.0.1:$native_http" \
BINDERY_COMPARISON_CNCNET_URL="http://127.0.0.1:$cncnet_http" \
BINDERY_COMPARISON_TUNNEL_V2="http://127.0.0.1:$v2" \
  dotnet test "$repo/tests/Bindery.Ra2.Adapter.Tests/Bindery.Ra2.Adapter.Tests.csproj" \
  -p:EnableWindowsTargeting=true --filter FullyQualifiedName~ProviderComparisonTests --logger "console;verbosity=normal"
