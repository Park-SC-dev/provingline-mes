#!/usr/bin/env bash
# Fills the demo database with a busy line, so the Console has something to show. Usage: scripts/demo-busy.sh [factory_days=5]
# It runs the existing lockstep host (the one ./demo checkpoint save and the Sim.Tests rig use: real MES rules, the line1 scenario, one thread, no OPC UA) on the demo
# database for N factory days. Lockstep does not wait for the wall clock: line1-ci does 72 factory hours in about 70 real seconds.
# Steps: ./demo reset --yes (the demo data is wiped), ./demo start --no-line (PostgreSQL, Plant.Api, Ops.Console; the live simulator and the Gateway stay off, because
# a live simulator on a database that already holds a lockstep history would disagree with it), lockstep, then the numbers. The stack is left running: open http://localhost:5181
# Takes minutes for several days: scripts/demo-busy.sh 5 > /tmp/demo-busy.log 2>&1 &
set -u
root="$(cd "$(dirname "$0")/.." && pwd)"
days="${1:-5}"
case "$days" in ''|*[!0-9]*) echo "[오류] 공장 일수는 숫자로 쓰세요. 예: scripts/demo-busy.sh 5" >&2; exit 2 ;; esac
export VGF_HOME="${VGF_HOME:-$HOME/vgf}"
if [ -z "${DOTNET_ROOT:-}" ]; then # .NET 10: dotnet@10 first, like ./demo
  if [ -x /opt/homebrew/opt/dotnet@10/libexec/dotnet ]; then DOTNET_ROOT=/opt/homebrew/opt/dotnet@10/libexec; else DOTNET_ROOT=/opt/homebrew/opt/dotnet/libexec; fi
fi
export DOTNET_ROOT
export PGBIN="${PGBIN:-/opt/homebrew/opt/postgresql@18/bin}"
export LC_ALL=en_US.UTF-8
export VGF_SCENARIO=line1
# Plant.Api's live Q-time watch stays off while lockstep writes: lockstep runs the same watch from its own kernel tick, and two watchers on one database would only race.
export QTimeWatch__IntervalSeconds=0
# Plant.Api's live WMS dock (supplier trucks, ASN, incoming inspection) stays off too: lockstep makes the same WMS calls from its own kernel events (LockstepFactory).
export Wms__Dock__Enabled=false
psql_() { "$PGBIN/psql" -h 127.0.0.1 -p 55440 -U provingline -d provingline -v ON_ERROR_STOP=1 "$@"; }

echo "demo-busy: 시작 $(date '+%H:%M:%S'), 공장 ${days}일 (scenario line1)"
"$root/demo" reset --yes >/dev/null || exit 1
"$root/demo" start --no-line || exit 1

hash="$(git -C "$root" rev-parse --short HEAD 2>/dev/null || echo unknown)"
"$DOTNET_ROOT/dotnet" publish "$root/src/Plant.Checkpoint/Plant.Checkpoint.csproj" -c Release -o "$VGF_HOME/publish/Plant.Checkpoint" -p:SourceRevisionId="$hash" --nologo -v q >"$VGF_HOME/logs/publish-Plant.Checkpoint.log" 2>&1 \
  || { echo "[오류] Plant.Checkpoint publish 실패. $VGF_HOME/logs/publish-Plant.Checkpoint.log 를 확인하세요." >&2; exit 1; }

"$DOTNET_ROOT/dotnet" "$VGF_HOME/publish/Plant.Checkpoint/Plant.Checkpoint.dll" busy --db provingline --scenario line1 --days "$days" || { echo "[오류] lockstep 실패. 위 메시지를 확인하세요." >&2; exit 1; }
# Marks the history so no fresh live line runs on it (RestoreDrop.LockstepPath; ./demo start refuses without --no-line, FactorySim refuses too).
mkdir -p "$VGF_HOME/factorysim" && printf 'lockstep %s days\n' "$days" > "$VGF_HOME/factorysim/lockstep-history"

echo "== 숫자 (정확: MES 표에서 직접 셈)"
psql_ -Atc "SELECT 'factory_ts_max=' || max(factory_at)::bigint || ' (' || round(max(factory_at)::bigint / 3600.0, 1) || 'h)' FROM audit.txn_log"
psql_ -Atc "SELECT 'txn ' || txn_kind || ' ' || coalesce(response_json->>'decision','-') || ' ' || count(*) FROM audit.txn_log GROUP BY txn_kind, response_json->>'decision' ORDER BY 1"
psql_ -Atc "SELECT 'trays_shipped=' || count(*) FROM audit.txn_log WHERE txn_kind = 'Ship'"
psql_ -Atc "SELECT 'active_holds=' || count(*) FROM qual.holds WHERE status = 'active'"
echo "== WIP by step (ui.v_wip_by_step)"
psql_ -c "SELECT op_code, name_ko, open_lots, qty, running_lots FROM ui.v_wip_by_step"
echo "== equipment status"
psql_ -Atc "SELECT status_code || ' ' || count(*) FROM ui.v_equipment_board GROUP BY status_code ORDER BY 1"
echo "== invariants (violations or not checked)"
psql_ -c "SELECT * FROM ops.run_invariants() WHERE violations IS DISTINCT FROM 0"
echo "demo-busy: 끝 $(date '+%H:%M:%S'). Console: http://localhost:5181"
