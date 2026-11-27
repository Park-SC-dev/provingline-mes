#!/usr/bin/env bash
# One live run of line 1 from an EMPTY line: reset the demo data, start the whole stack (PostgreSQL, Plant.Api, Ops.Console, Eap.Gateway, FactorySim at 60x),
# let it run N factory hours, save what MES and the Gateway hold, stop. The Gateway reads every handshake machine of config/line1.json over one OPC UA server.
# Usage: scripts/m1-live-day.sh <out-folder> [factory_hours=6]     (60x: one factory hour is one real minute; 6 hours take about 6 minutes plus the first start)
# Saves into <out-folder>: invariants.txt, gateway-status.json, sim-counters.json, txn-counts.txt, reject-counts.txt, ledger.jsonl, summary.txt, start.log
# This wipes ~/vgf data (./demo reset --yes). It is not a restore: an empty line will not ship anything in 6 factory hours, and that is expected.
set -u
root="$(cd "$(dirname "$0")/.." && pwd)"
out="${1:?사용법: scripts/m1-live-day.sh <out-folder> [factory_hours=6]}"
hours="${2:-6}"
home="${VGF_HOME:-$HOME/vgf}"
pgbin="${PGBIN:-/opt/homebrew/opt/postgresql@18/bin}"
export LC_ALL=en_US.UTF-8
psql_() { "$pgbin/psql" -h 127.0.0.1 -p 55440 -U provingline -d provingline -v ON_ERROR_STOP=1 "$@"; }
mkdir -p "$out"

echo "m1-live-day: 시작 $(date '+%H:%M:%S'), 공장 ${hours}시간 (60배속)"
"$root/demo" reset --yes >"$out/reset.log" 2>&1 || { echo "[오류] ./demo reset 실패. $out/reset.log 를 확인하세요." >&2; exit 1; }
trap '"$root/demo" stop >/dev/null 2>&1' EXIT   # a failed start must not leave the stack half up
VGF_SCENARIO=line1 "$root/demo" start >"$out/start.log" 2>&1 || { echo "[오류] ./demo start 실패. $out/start.log 를 확인하세요." >&2; exit 1; }
trap - EXIT   # up: from here the normal path stops it
echo "m1-live-day: 스택이 떴습니다 $(date '+%H:%M:%S')"

target=$(( hours * 3600 ))
limit=$(( hours * 60 * 3 + 120 ))   # three times the expected real time, then give up
waited=0
until [ "$(curl -s --max-time 3 http://localhost:5184/counters | sed -n 's/.*"factoryTs":\([0-9]*\).*/\1/p')" -ge "$target" ] 2>/dev/null; do
  sleep 5
  waited=$(( waited + 5 ))
  if [ "$waited" -gt "$limit" ]; then echo "[오류] ${limit}초 안에 공장 시각이 ${target}초에 닿지 않았습니다. $home/logs/ 를 확인하세요." >&2; break; fi
done

# Saved while everything still runs: stopping first would end the Gateway's last answers mid-air.
curl -s --max-time 5 http://localhost:5182/status >"$out/gateway-status.json"
curl -s --max-time 5 http://localhost:5184/counters >"$out/sim-counters.json"
psql_ -c "SELECT * FROM ops.run_invariants()" >"$out/invariants.txt" 2>&1
psql_ -Atc "SELECT txn_kind, coalesce(response_json->>'decision', '-'), count(*) FROM audit.txn_log WHERE source_kind = 'EQP' GROUP BY 1, 2 ORDER BY 1, 2" >"$out/txn-counts.txt"
psql_ -Atc "SELECT txn_kind, coalesce(response_json->'reasons'->0->>'code', '-'), count(*) FROM audit.txn_log WHERE source_kind = 'EQP' AND response_json->>'decision' = 'REJECT' GROUP BY 1, 2 ORDER BY 3 DESC, 1, 2" >"$out/reject-counts.txt"
cp "$home/factorysim/ledger.jsonl" "$out/ledger.jsonl" 2>/dev/null
summarize() {
  python3 - "$out" <<'PY'
import json, sys, pathlib
out = pathlib.Path(sys.argv[1])
sim = json.loads((out / "sim-counters.json").read_text())
gw = json.loads((out / "gateway-status.json").read_text())
keys = ("equipmentCount", "connectedCount", "spoolDepth", "gaps", "dropped", "deadLetters", "quarantined", "heldRequests", "tornReads", "seqResets")
print(f"공장 시각(초): {sim['factoryTs']}   투입 트레이: {sim['released']}")
print("Gateway:", {k: gw[k] for k in keys})
print("Gateway 합계:", gw["totals"])
def total(name):
    n = 0
    for line in (out / name).read_text().splitlines():
        if line.strip(): n += int(line.rsplit("|", 1)[1])
    return n
print(f"거래(EQP) {total('txn-counts.txt')}건, 그중 거부 {total('reject-counts.txt')}건")
rows = [[c.strip() for c in l.split("|")] for l in (out / "invariants.txt").read_text().splitlines() if l.count("|") == 2 and not l.startswith(" invariant_id")]
bad = [r[0] + "=" + (r[1] or "검사 못 함") for r in rows if r[1] != "0"]
print(f"불변식 {len(rows)}개 중 위반 있음/검사 못 함: {bad if bad else '없음'}")
PY
}
summarize >"$out/summary.txt"
cat "$out/summary.txt"

"$root/demo" stop >>"$out/start.log" 2>&1
echo "m1-live-day: 끝 $(date '+%H:%M:%S'). 결과: $out"
