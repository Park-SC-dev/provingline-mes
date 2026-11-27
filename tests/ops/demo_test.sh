#!/usr/bin/env bash
# Tests for ./demo. Runs the real lifecycle (publish, postgres, all services), so it takes a minute or two.
# Usage: tests/ops/demo_test.sh   (do not run while you are using the demo stack: it stops it first and wipes ~/vgf data with ./demo reset)
set -u
root="$(cd "$(dirname "$0")/../.." && pwd)"
demo="$root/demo"
fail=0
pass() { echo "ok   - $1"; }
bad()  { echo "FAIL - $1"; fail=1; }
check() { # description, command...
  local d="$1"; shift
  if "$@"; then pass "$d"; else bad "$d"; fi
}

"$demo" stop >/dev/null 2>&1

# 1. doctor fails with a sentence when another process holds 5180
python3 -m http.server 5180 --bind 127.0.0.1 >/dev/null 2>&1 &
squatter=$!
sleep 1
out="$("$demo" doctor 2>&1)"; rc=$?
kill "$squatter" 2>/dev/null; wait "$squatter" 2>/dev/null
check "doctor exits non-zero when 5180 is taken" test "$rc" -ne 0
check "doctor names port 5180 in its message" grep -q "5180" <<<"$out"
check "doctor says what to do next" grep -q "종료" <<<"$out"

# 1a. doctor also fails when another process holds the OPC UA port 48410
python3 -m http.server 48410 --bind 127.0.0.1 >/dev/null 2>&1 &
squatter=$!
sleep 1
out="$("$demo" doctor 2>&1)"; rc=$?
kill "$squatter" 2>/dev/null; wait "$squatter" 2>/dev/null
check "doctor exits non-zero when 48410 is taken" test "$rc" -ne 0
check "doctor names port 48410 in its message" grep -q "48410" <<<"$out"

# 1b. a healthy same-hash service left over without a managed stack is still a conflict; start must refuse
"$demo" start >/dev/null 2>&1
pkill -KILL -f 'process-compose' 2>/dev/null; rm -f "$HOME/vgf/pc.sock"; sleep 1
out="$("$demo" start 2>&1)"; rc=$?
check "start refuses stale same-hash processes" test "$rc" -ne 0
check "stale-process message says to run stop" grep -q "./demo stop" <<<"$out"
"$demo" stop >/dev/null 2>&1

# 2. doctor passes on a clean machine state
out="$("$demo" doctor 2>&1)"; rc=$?
check "doctor passes when ports are free" test "$rc" -eq 0
[ "$rc" -eq 0 ] || echo "$out"

# 3. start brings all services up with matching service name and buildHash
# From empty, so the counts below start at zero.
"$demo" reset --yes >/dev/null 2>&1
"$demo" start >/tmp/demo_start.$$ 2>&1; rc=$?
check "start succeeds" test "$rc" -eq 0
[ "$rc" -eq 0 ] || cat /tmp/demo_start.$$
rm -f /tmp/demo_start.$$
hash="$(git -C "$root" rev-parse --short HEAD)"
for pair in "5180:Plant.Api" "5181:Ops.Console" "5182:Eap.Gateway" "5184:FactorySim" "5186:OnCall"; do
  port="${pair%%:*}"; svc="${pair#*:}"
  body="$(curl -s --max-time 3 "http://localhost:$port/health")"
  check "$svc /health reports its name and build hash" bash -c "echo '$body' | grep -q '\"service\":\"$svc\"' && echo '$body' | grep -q '\"buildHash\":\"$hash\"'"
done

check "OPC UA port 48410 is listening after start" bash -c "lsof -nP -iTCP:48410 -sTCP:LISTEN >/dev/null 2>&1"

# 3b. start migrated the demo database and created the roles
psql_demo() { /opt/homebrew/opt/postgresql@18/bin/psql -h 127.0.0.1 -p 55440 -U provingline -d provingline -Atc "$1" 2>/dev/null; }
check "demo DB has 0001_foundation.sql recorded in ops.schema_migrations" test "$(psql_demo "select count(*) from ops.schema_migrations where version='0001_foundation.sql'")" = "1"
check "demo DB has qual.active_holds" test "$(psql_demo "select to_regprocedure('qual.active_holds(bigint[],bigint,smallint)') is not null")" = "t"
check "roles vgf_app and vgf_readonly exist" test "$(psql_demo "select count(*) from pg_roles where rolname in ('vgf_app','vgf_readonly')")" = "2"
check "the on-call people are seeded after the scenario" test "$(psql_demo "select count(*) from oncall.people")" = "14"
check "Ops.Console forwards the on-call API" bash -c "curl -s --max-time 3 http://localhost:5181/api/oncall/people | grep -q '\"personId\":6'"

# 3c. the line runs by itself: the stacker's cycles go through OPC UA, the Gateway and the API into the database
done_runs() { psql_demo "select count(*) from wip.step_results where run_state = 'D'"; }
for i in $(seq 1 30); do [ "$(done_runs)" -ge 2 ] 2>/dev/null && break; sleep 1; done
check "stacker cycles reach the database through the Gateway" test "$(done_runs)" -ge 2
check "every finished run has its start time from the Start event" test "$(psql_demo "select count(*) from wip.step_results where run_state = 'D' and (started_at is null or start_txn_no is null)")" = "0"
status="$(curl -s --max-time 3 http://localhost:5182/status)"
check "/status says the Gateway is connected" grep -q '"connected":true' <<<"$status"
check "/status shows the stacker's last number" grep -q '"lastSeqByEquipment":{"STK-01":' <<<"$status"
check "/status shows no dead letters" grep -q '"deadLetters":0' <<<"$status"
check "the Gateway spool lives under VGF_HOME" test -f "$HOME/vgf/gateway/spool.db"
check "the equipment keeps its own ledger under VGF_HOME" grep -q '"kind":"finish"' "$HOME/vgf/factorysim/ledger.jsonl"

# 3d. a checkpoint comes from a lockstep run of its own. The live line keeps running beside it, and is not what gets saved.
counter() { curl -s --max-time 3 http://localhost:5184/counters | python3 -c "import json,sys; print(json.load(sys.stdin)['$1'])"; }
gateway() { curl -s --max-time 3 http://localhost:5182/status | python3 -c "import json,sys; d=json.load(sys.stdin); print(d['lastSeqByEquipment'].get('STK-01',0) if '$1'=='lastSeq' else d['$1'])"; }
ck="demo-test-$$"
ckdir="$HOME/vgf/checkpoints/$ck"
live_before="$(done_runs)"
out="$("$demo" checkpoint save "$ck" --units 10 --until 900 2>&1)"; rc=$?
check "checkpoint save succeeds beside a running live line" test "$rc" -eq 0
[ "$rc" -eq 0 ] || echo "$out"
check "save reports how long the template copy took" grep -q "템플릿 복제" <<<"$out"
check "the bundle has its manifest" test -f "$ckdir/manifest.json"
check "the bundle says truth is absent instead of carrying an empty file" bash -c "! test -e '$ckdir/truth.jsonl.gz' && grep -q 'truth.jsonl.gz' '$ckdir/manifest.json'"
check "the bundle says it was made in lockstep" grep -q '"created_in_mode": "locked"' "$ckdir/manifest.json"
sleep 3
check "the live line went on during the save" test "$(done_runs)" -gt "$live_before"
out="$("$demo" checkpoint save "$ck" --units 10 --until 900 2>&1)"; rc=$?
check "save refuses a name that exists" test "$rc" -ne 0
check "save says the name exists" grep -q "이미 있습니다" <<<"$out"
out="$("$demo" checkpoint save "$ck-x" --units 2>&1)"; rc=$?
check "save refuses an option with no value" test "$rc" -ne 0
check "and names the option" grep -q -- "--units 에 값이 없습니다" <<<"$out"
check "and leaves no bundle" test ! -e "$HOME/vgf/checkpoints/$ck-x"

# 3d'. the same seed saved by a second process gives the same hash and the same state bytes: nothing in a run depends on the process it ran in
twin="$ck-twin"
"$demo" checkpoint save "$twin" --units 10 --until 900 >/dev/null 2>&1; rc=$?
check "a second save of the same seed succeeds" test "$rc" -eq 0
manifest_field() { python3 -c "import json,sys; m=json.load(open(sys.argv[1])); print(m['event_hash'] if sys.argv[2]=='hash' else m['files']['factorysim.state.json.gz']['sha256'])" "$1" "$2"; }
check "two processes give the same event hash" test "$(manifest_field "$ckdir/manifest.json" hash)" = "$(manifest_field "$HOME/vgf/checkpoints/$twin/manifest.json" hash)"
check "two processes give the same state bytes" test "$(manifest_field "$ckdir/manifest.json" state)" = "$(manifest_field "$HOME/vgf/checkpoints/$twin/manifest.json" state)"
rm -rf "$HOME/vgf/checkpoints/$twin"

# 3e. replay: the same checkpoint run on twice gives the same hash
one="$("$demo" checkpoint replay "$ck" 2>&1 | grep '^tail_hash')"
two="$("$demo" checkpoint replay "$ck" 2>&1 | grep '^tail_hash')"
check "replay prints a hash" test -n "$one"
check "two replays of one checkpoint give the same hash" test "$one" = "$two"

# 3f. a damaged bundle is refused before anything stops
bad="$ck-bad"
cp -R "$ckdir" "$HOME/vgf/checkpoints/$bad"
printf x >> "$HOME/vgf/checkpoints/$bad/postgres.dump"
out="$("$demo" checkpoint restore "$bad" --yes 2>&1)"; rc=$?
check "restore refuses a damaged bundle" test "$rc" -ne 0
check "the refusal names the file" grep -q "postgres.dump" <<<"$out"
check "the live line is still up after the refusal" test -n "$(curl -s --max-time 3 http://localhost:5184/health)"
rm -rf "$HOME/vgf/checkpoints/$bad"

# 3g. restore into live mode: stale spool rows from the running line are gone, the line waits at the saved factory time
saved_seq="$(python3 -c "
import gzip,json
s=json.load(gzip.open('$ckdir/factorysim.state.json.gz'))
print(s['equipment'][0]['machine']['seq'])")"
live_runs="$(done_runs)"
out="$("$demo" checkpoint restore "$ck" 2>&1)"; rc=$?
check "restore without --yes refuses" test "$rc" -ne 0
check "restore without --yes says what it would replace" grep -q "spool.db" <<<"$out"
check "restore without --yes leaves the live line running" test -n "$(curl -s --max-time 3 http://localhost:5184/health)"
check "restore without --yes leaves the live database alone" test "$(done_runs)" -ge "$live_runs"
out="$("$demo" checkpoint restore "$ck" --yes 2>&1)"; rc=$?
check "checkpoint restore succeeds" test "$rc" -eq 0
[ "$rc" -eq 0 ] || echo "$out"
check "restore passes its cross-check" grep -q "교차 검사 통과" <<<"$out"
check "restore says it is ready and how to start" grep -q "checkpoint start" <<<"$out"
check "the restored line waits, paused" test "$(counter paused)" = "True"
check "the machine has the saved number" test "$(counter seq)" = "$saved_seq"
check "the PLC has the saved number" test "$(counter plcSeq)" = "$saved_seq"
check "a unit is in process at the checkpoint" test "$(counter state)" = "Running"
check "the Gateway starts its gap check from the saved number" test "$(gateway lastSeq)" = "$saved_seq"
check "the restored spool has no rows from before" test "$(sqlite3 "$HOME/vgf/gateway/spool.db" 'select count(*) from spool')" = "0"
check "MES has the saved number" test "$(psql_demo "select max(seq) from audit.txn_log")" = "$saved_seq"
sleep 1
check "while paused nothing moves" test "$(counter seq)" = "$saved_seq"

# 3g'. a cross-check that fails is a failed restore: the line stays paused and nothing can start it
spool="$HOME/vgf/gateway/spool.db"
sqlite3 -cmd ".timeout 3000" "$spool" "UPDATE equipment_progress SET last_seq = last_seq + 5 WHERE equipment = 'STK-01'"
out="$("$demo" checkpoint check "$ck" 2>&1)"; rc=$?
check "a cross-check that disagrees fails" test "$rc" -ne 0
check "the failure names the Gateway number" grep -q "Gateway" <<<"$out"
out="$("$demo" checkpoint start 2>&1)"; rc=$?
check "start is refused after a failed cross-check" test "$rc" -ne 0
check "the refusal says why" grep -q "교차 검사" <<<"$out"
code="$(curl -s -o /dev/null -w '%{http_code}' --max-time 3 -X POST http://localhost:5184/control/start)"
check "a direct start request is refused too" test "$code" = "409"
check "the line is still paused" test "$(counter paused)" = "True"
sqlite3 -cmd ".timeout 3000" "$spool" "UPDATE equipment_progress SET last_seq = last_seq - 5 WHERE equipment = 'STK-01'"
out="$("$demo" checkpoint check "$ck" 2>&1)"; rc=$?
check "the cross-check passes again once the numbers agree" test "$rc" -eq 0

"$demo" checkpoint start >/dev/null 2>&1
check "the start button starts it" test "$(counter paused)" = "False"
for i in $(seq 1 60); do [ "$(done_runs)" -ge 10 ] 2>/dev/null && break; sleep 1; done
check "the restored line finishes its units through the live path" test "$(done_runs)" -eq 10
check "numbers went on from the saved one" test "$(counter seq)" -gt "$saved_seq"
check "no gap after the restore" test "$(gateway gaps)" = "0"
check "the numbering did not go backwards" test "$(gateway seqResets)" = "0"
check "nothing was quarantined after the restore" test "$(gateway quarantined)" = "0"
check "no dead letters after the restore" test "$(gateway deadLetters)" = "0"

# 3h. seq survives a stop: the numbering goes on, no reset needed
for i in $(seq 1 15); do [ "$(counter state)" = "Idle" ] && break; sleep 1; done
stopped_seq="$(counter seq)"
stopped_gaps="$(gateway gaps)"
"$demo" stop >/dev/null 2>&1
"$demo" start >/dev/null 2>&1; rc=$?
check "start after a stop needs no reset" test "$rc" -eq 0
check "the equipment number survives the stop" test "$(counter seq)" -ge "$stopped_seq"
for i in $(seq 1 15); do [ "$(done_runs)" -ge 11 ] 2>/dev/null && break; sleep 1; done
check "the line goes on after a stop with a new lot" test "$(done_runs)" -ge 11
check "the next request took a new number" test "$(counter seq)" -gt "$stopped_seq"
check "the Gateway saw no number going backwards" test "$(gateway seqResets)" = "0"
check "and no gap" test "$(gateway gaps)" = "$stopped_gaps"
check "no lot was offered twice and nothing was refused" test "$(psql_demo "select count(*) from audit.txn_log where response_json->>'decision' = 'REJECT'")" = "0"

# 3i. a restored line that restarts before it is done does not come back as a fresh line: its unit in process, waiting units and planned arrivals would be gone
"$demo" checkpoint restore "$ck" --yes >/dev/null 2>&1; rc=$?
check "a second restore succeeds" test "$rc" -eq 0
"$demo" checkpoint start >/dev/null 2>&1
sleep 1
process-compose process restart factory-sim -U -u "$HOME/vgf/pc.sock" >/dev/null 2>&1
for i in $(seq 1 20); do grep -q "복원한 라인이 일을 끝내기 전에" "$HOME/vgf/logs/factory-sim.log" 2>/dev/null && break; sleep 1; done
check "the restarted simulator refuses to start" grep -q "복원한 라인이 일을 끝내기 전에" "$HOME/vgf/logs/factory-sim.log"
check "and is not serving a fresh line" bash -c "! curl -s --max-time 2 http://localhost:5184/health | grep -q '\"status\":\"ok\"'"
# That refusal stays until the line is restored again or reset. Leave a home that starts, not one that refuses.
"$demo" reset --yes >/dev/null 2>&1
check "after a reset the home starts again" bash -c "'$demo' start >/dev/null 2>&1"
"$demo" stop >/dev/null 2>&1
rm -rf "$ckdir"

# 4. stop leaves nothing behind
"$demo" stop >/dev/null 2>&1; rc=$?
check "stop exits zero" test "$rc" -eq 0
check "no demo process remains after stop" bash -c "! pgrep -f '$HOME/vgf/(publish|pg)' >/dev/null"
for port in 5180 5181 5182 5184 5186; do
  curl -s --max-time 2 "http://localhost:$port/health" >/dev/null 2>&1; crc=$?
  check "connection to $port is refused after stop" test "$crc" -eq 7
done

curl_rc=0; lsof -nP -iTCP:48410 -sTCP:LISTEN >/dev/null 2>&1 && curl_rc=1
check "OPC UA port 48410 is closed after stop" test "$curl_rc" -eq 0

# 5. reset: dry by default, deletes only with --yes, and only inside a directory named vgf
tmp="$(mktemp -d)"; mkdir -p "$tmp/vgf/pg" "$tmp/vgf/publish" "$tmp/vgf/logs" "$tmp/vgf/gateway" "$tmp/vgf/factorysim"; echo x > "$tmp/vgf/pg/f"; echo x > "$tmp/vgf/gateway/spool.db"; echo x > "$tmp/vgf/factorysim/ledger.jsonl"; echo keep > "$tmp/outside.txt"
out="$(VGF_HOME="$tmp/vgf" "$demo" reset 2>&1)"; rc=$?
check "reset without --yes fails" test "$rc" -ne 0
check "reset without --yes lists what it would delete" grep -q "$tmp/vgf/pg" <<<"$out"
check "reset without --yes deletes nothing" test -f "$tmp/vgf/pg/f"
VGF_HOME="$tmp/vgf" "$demo" reset --yes >/dev/null 2>&1; rc=$?
check "reset --yes succeeds" test "$rc" -eq 0
check "reset --yes removes data" test ! -e "$tmp/vgf/pg"
check "reset --yes removes the Gateway spool" test ! -e "$tmp/vgf/gateway"
check "reset --yes removes the equipment ledger" test ! -e "$tmp/vgf/factorysim"
check "reset leaves files outside vgf" test -f "$tmp/outside.txt"
check "reset says checkpoints stay" grep -q "checkpoints" <<<"$out"
out="$(VGF_HOME="$tmp/other" "$demo" reset --yes 2>&1)"; rc=$?
check "reset refuses a directory not named vgf" test "$rc" -ne 0
rm -rf "$tmp"

exit "$fail"
