#!/usr/bin/env bash
# Measures the handshake round trip on the published Release binaries of ./demo start, at the default 60x, real time.
# Each run starts from ./demo reset --yes (it wipes ~/vgf data), lets the stacker do its cycles, and keeps the ledger, the counters and a load sample every 30 s.
# Usage: scripts/measure-roundtrip.sh <out-folder> [runs=3] [cycles=1000]
# One cycle is about 2.2 s, so three runs of 1,000 take about two hours. Nothing else should run on the machine; load.log records what did.
# FACTORYSIM_FEED_GAP_MS=1000 in the environment puts an idle gap between units, for a Track-in that does not follow right behind a Track-out.
set -u
root="$(cd "$(dirname "$0")/.." && pwd)"
out="${1:?사용법: scripts/measure-roundtrip.sh <out-folder> [runs] [cycles]}"
runs="${2:-3}"
cycles="${3:-1000}"
home="${VGF_HOME:-$HOME/vgf}"
pgbin="${PGBIN:-/opt/homebrew/opt/postgresql@18/bin}"
mkdir -p "$out"

ejects() { if [ -f "$home/factorysim/ledger.jsonl" ]; then grep -c '"kind":"eject"' "$home/factorysim/ledger.jsonl"; else echo 0; fi; }

sample() { # run file
  while :; do
    { date '+%H:%M:%S'; uptime; ps -Ao %cpu,comm -r | sed -n 2,7p | cut -c1-70; } >>"$1"
    sleep 30
  done
}

for run in $(seq 1 "$runs"); do
  echo "run $run/$runs: 시작 $(date '+%H:%M:%S')"
  "$root/demo" reset --yes >/dev/null 2>&1
  FACTORYSIM_MAX_UNITS="$cycles" "$root/demo" start >"$out/start-$run.log" 2>&1 || { echo "[오류] ./demo start 실패. $out/start-$run.log 를 확인하세요." >&2; exit 1; }
  sample "$out/load-$run.log" &
  sampler=$!
  limit=$(( cycles * 6 + cycles * ${FACTORYSIM_FEED_GAP_MS:-0} / 1000 ))
  waited=0
  until [ "$(ejects)" -ge "$cycles" ] && curl -s --max-time 3 http://localhost:5182/status | grep -q '"spoolDepth":0'; do
    sleep 5
    waited=$(( waited + 5 ))
    if [ "$waited" -gt "$limit" ]; then
      kill "$sampler" 2>/dev/null
      echo "[오류] run $run 이 ${limit}초 안에 끝나지 않았습니다. 끝낸 사이클 $(ejects)." >&2
      exit 1
    fi
  done
  kill "$sampler" 2>/dev/null; wait "$sampler" 2>/dev/null
  cp "$home/factorysim/ledger.jsonl" "$out/ledger-$run.jsonl"
  curl -s --max-time 3 http://localhost:5182/status >"$out/gateway-$run.json"
  curl -s --max-time 3 http://localhost:5184/counters >"$out/sim-$run.json"
  curl -s --max-time 3 http://localhost:5180/health >"$out/health-$run.json"
  "$pgbin/psql" -h 127.0.0.1 -p 55440 -U provingline -d provingline -Atc \
    "select txn_kind, response_json->>'decision', count(*) from audit.txn_log where source_kind = 'EQP' group by 1, 2 order by 1, 2" >"$out/ledger-counts-$run.txt"
  echo "run $run/$runs: 끝 $(date '+%H:%M:%S')"
done
"$root/demo" stop >/dev/null 2>&1
"$(dirname "$0")/roundtrip-stats.py" "$out"/ledger-*.jsonl >"$out/stats.json"
echo "결과: $out/stats.json"
