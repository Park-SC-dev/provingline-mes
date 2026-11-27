#!/usr/bin/env bash
# Server budget run: the whole stack of ./demo start at 60x for 30 minutes of wall clock, with a per-process CPU and memory sample every 5 s.
# Starts from ./demo reset --yes (it wipes ~/vgf data) and leaves the stack stopped. Nothing is typed into a browser: Ops.Console has no client.
# Usage: scripts/measure-budget.sh <out-folder> [seconds=1800] [interval=5]
# The tree must be clean (no uncommitted change), or the run refuses: the build hash in the report must name the code that ran.
set -u
root="$(cd "$(dirname "$0")/.." && pwd)"
out="${1:?사용법: scripts/measure-budget.sh <out-folder> [seconds] [interval]}"
seconds="${2:-1800}"
interval="${3:-5}"
if [ -n "$(git -C "$root" status --porcelain)" ]; then
  echo "[오류] 커밋하지 않은 변경이 있습니다. 측정은 깨끗한 트리에서만 합니다." >&2
  git -C "$root" status --short >&2
  exit 1
fi
mkdir -p "$out"
export FACTORYSIM_SPEED=60
unset FACTORYSIM_MAX_UNITS FACTORYSIM_FEED_GAP_MS

{
  echo "date_start=$(date '+%Y-%m-%d %H:%M:%S %z')"
  echo "build_sha=$(git -C "$root" rev-parse HEAD)"
  echo "tree_clean=yes"
  echo "factorysim_speed=$FACTORYSIM_SPEED"
  echo "machine=$(sysctl -n machdep.cpu.brand_string) cores=$(sysctl -n hw.ncpu) mem_bytes=$(sysctl -n hw.memsize)"
  echo "os=$(sw_vers -productName) $(sw_vers -productVersion)"
  echo "power=$(pmset -g batt | head -1)"
  echo "dotnet_sdk=$(dotnet --version)"
  echo "load_start=$(uptime | sed 's/.*load averages*: //')"
} >"$out/conditions.txt"

"$root/demo" reset --yes >"$out/reset.log" 2>&1
"$root/demo" start >"$out/start.log" 2>&1 || { echo "[오류] ./demo start 실패. $out/start.log 를 확인하세요." >&2; exit 1; }
echo "started_at=$(date '+%H:%M:%S')" >>"$out/conditions.txt"
curl -s --max-time 3 http://localhost:5184/counters >"$out/sim-start.json"
curl -s --max-time 3 http://localhost:5182/status >"$out/gateway-start.json"

"$root/scripts/budget-sample.py" sample "$out/samples.csv" "$seconds" "$interval"

curl -s --max-time 3 http://localhost:5184/counters >"$out/sim-end.json"
curl -s --max-time 3 http://localhost:5182/status >"$out/gateway-end.json"
curl -s --max-time 3 http://localhost:5180/health >"$out/health-end.json"
cp "$HOME/vgf/factorysim/ledger.jsonl" "$out/ledger.jsonl" 2>/dev/null && gzip -f "$out/ledger.jsonl"
"${PGBIN:-/opt/homebrew/opt/postgresql@18/bin}/psql" -h 127.0.0.1 -p 55440 -U provingline -d provingline -Atc \
  "select txn_kind, response_json->>'decision', count(*) from audit.txn_log where source_kind = 'EQP' group by 1, 2 order by 1, 2" >"$out/ledger-counts.txt" 2>/dev/null
"$root/demo" stop >"$out/stop.log" 2>&1
{
  echo "date_end=$(date '+%Y-%m-%d %H:%M:%S %z')"
  echo "load_end=$(uptime | sed 's/.*load averages*: //')"
} >>"$out/conditions.txt"
"$root/scripts/budget-sample.py" stats "$out/samples.csv" >"$out/stats.json"
echo "결과: $out/stats.json"
