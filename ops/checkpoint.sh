#!/usr/bin/env bash
# The process half of ./demo checkpoint. Started by ./demo, which exports VGF_HOME, DOTNET_ROOT, PGBIN and LC_ALL. Do not run directly.
# Plant.Checkpoint does the data half with the same classes the tests run: it checks, writes and replaces. This file only stops and starts programs around it.
#   save <name> [--units N] [--until S] [--seed N]   runs lockstep on a database of its own, stops at factory time S, saves. A running live line is not touched: live mode does not save.
#   restore <name> --yes                             checkpoint.md section 5, for live mode. Replaces the live database, spool and ledger, so it asks for --yes as reset does.
#                                                    Ends with the line waiting at its factory_ts, paused, and startable only if the cross-check passed.
#   check <name>                                     the cross-check of step 8 again, on the paused line. Only a pass lets start run the line.
#   start                                            the start button of section 5 step 9. FactorySim refuses it without a passed cross-check of the state it loaded.
#   replay <name> [--until S]                        restores into a side database and goes on in lockstep. Prints the hash of what followed and leaves the lines in the log folder.
# Bash 3.2 compatible.
set -u

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
: "${VGF_HOME:?./demo checkpoint 로 실행하세요}"
PUBLISH="$VGF_HOME/publish"
LOGS="$VGF_HOME/logs"
CHECKPOINTS="$VGF_HOME/checkpoints"
MIGRATIONS="$ROOT/db/migrations"
PG_PORT=55440
LIVE_DB=provingline
WORK_DB=vgf_ckpt_work
REPLAY_DB=vgf_ckpt_replay
SIM_URL=http://localhost:5184
dotnet="$DOTNET_ROOT/dotnet"
pg_started_here=0

say() { echo "$*"; }
err() { echo "[오류] $*" >&2; }

build_hash() { git -C "$ROOT" rev-parse --short HEAD 2>/dev/null || echo unknown; }
tool() { "$dotnet" "$PUBLISH/Plant.Checkpoint/Plant.Checkpoint.dll" "$@"; }
psql_admin() { "$PGBIN/psql" -h 127.0.0.1 -p "$PG_PORT" -U provingline -d postgres -q -v ON_ERROR_STOP=1 "$@"; }
admin_conn() { echo "Host=127.0.0.1;Port=$PG_PORT;Username=provingline;Database=$1"; }

publish_tools() {
  local hash svc; hash="$(build_hash)"
  mkdir -p "$PUBLISH" "$LOGS" "$CHECKPOINTS"
  for svc in Plant.Checkpoint Plant.Migrator; do
    if ! "$dotnet" publish "$ROOT/src/$svc/$svc.csproj" -c Release -o "$PUBLISH/$svc" -p:SourceRevisionId="$hash" --nologo -v q >"$LOGS/publish-$svc.log" 2>&1; then
      err "$svc publish에 실패했습니다. $LOGS/publish-$svc.log 를 확인하세요."
      exit 1
    fi
  done
}

# PostgreSQL may already be up as part of a running stack. If it is not, it is started for this command only and stopped again on the way out.
pg_up() {
  "$PGBIN/pg_isready" -h 127.0.0.1 -p "$PG_PORT" >/dev/null 2>&1 && return 0
  "$ROOT/ops/pg-init.sh" init >/dev/null || { err "PostgreSQL 데이터 폴더를 만들지 못했습니다."; exit 1; }
  if ! "$PGBIN/pg_ctl" -D "$VGF_HOME/pg" -w -t 60 -l "$LOGS/postgres-checkpoint.log" -o "-p $PG_PORT -k $VGF_HOME/pgsock -c listen_addresses=127.0.0.1" start >/dev/null; then
    err "PostgreSQL을 시작하지 못했습니다. $LOGS/postgres-checkpoint.log 를 확인하세요."
    exit 1
  fi
  pg_started_here=1
}

pg_down() {
  [ "$pg_started_here" -eq 1 ] || return 0
  "$PGBIN/pg_ctl" -D "$VGF_HOME/pg" -w -m fast stop >/dev/null
  pg_started_here=0
}
trap pg_down EXIT

roles() {
  "$dotnet" "$PUBLISH/Plant.Migrator/Plant.Migrator.dll" bootstrap "$(admin_conn postgres)" "$ROOT/db/bootstrap/roles.sql" >/dev/null \
    || { err "역할을 만들지 못했습니다. 위 메시지를 확인하세요."; exit 1; }
}

cmd_save() {
  local name="${1:?사용법: ./demo checkpoint save <이름> [--units N] [--until 공장초] [--seed N]}"; shift
  publish_tools
  pg_up
  roles
  psql_admin -c "DROP DATABASE IF EXISTS $WORK_DB" -c "CREATE DATABASE $WORK_DB" || { err "작업용 데이터베이스를 만들지 못했습니다."; exit 1; }
  local rc=0
  "$dotnet" "$PUBLISH/Plant.Migrator/Plant.Migrator.dll" migrate "$(admin_conn "$WORK_DB")" "$MIGRATIONS" >/dev/null \
    && "$PGBIN/psql" -h 127.0.0.1 -p "$PG_PORT" -U provingline -d "$WORK_DB" -q -v ON_ERROR_STOP=1 -f "$ROOT/db/seed/stacker-only.sql" >/dev/null \
    && tool save --name "$name" --root "$CHECKPOINTS" --migrations "$MIGRATIONS" --db "$WORK_DB" "$@" || rc=$?
  psql_admin -c "DROP DATABASE IF EXISTS $WORK_DB WITH (FORCE)" >/dev/null 2>&1
  return "$rc"
}

cmd_restore() {
  local name="${1:?사용법: ./demo checkpoint restore <이름> --yes}" yes=0 a
  shift
  for a in "$@"; do [ "$a" = "--yes" ] && yes=1; done
  if [ "$yes" -ne 1 ]; then
    say "restore: 체크포인트 '$name' 으로 아래를 바꿉니다. 지금 라인의 기록은 돌아오지 않습니다:"
    say "  PostgreSQL 데이터베이스 $LIVE_DB"
    say "  $VGF_HOME/gateway/spool.db  (Gateway 스풀)"
    say "  $VGF_HOME/factorysim  (독립 원장, 유지 메모리)"
    err "아직 아무것도 바꾸지 않았습니다. 복원하려면 './demo checkpoint restore $name --yes' 로 다시 실행하세요."
    return 1
  fi
  publish_tools
  # A bundle that cannot be restored must not cost anybody a running line, so it is looked at before anything stops. The restore itself checks again.
  tool verify --name "$name" --root "$CHECKPOINTS" --migrations "$MIGRATIONS" || return 1

  "$ROOT/demo" stop || return 1
  if pgrep -f "$VGF_HOME/(publish|pg)" >/dev/null 2>&1; then
    err "남은 프로세스가 있어 복원하지 않습니다: $(pgrep -fl "$VGF_HOME/(publish|pg)" | head -5)"
    return 1
  fi

  pg_up
  roles
  tool restore --name "$name" --root "$CHECKPOINTS" --migrations "$MIGRATIONS" --db "$LIVE_DB" --home "$VGF_HOME" || return 1
  pg_down

  "$ROOT/demo" start || { err "복원한 공장을 시작하지 못했습니다. 위 메시지를 확인하세요."; return 1; }
  cmd_check "$name"
}

# A failed check leaves the line paused and its start refused (FactorySim asks for the pass this writes), so nothing runs on a restore that failed.
# The stack stays up on purpose: the disagreement can be looked at. './demo stop' ends it.
cmd_check() {
  local name="${1:?사용법: ./demo checkpoint check <이름>}"
  [ -f "$PUBLISH/Plant.Checkpoint/Plant.Checkpoint.dll" ] || publish_tools
  if ! tool crosscheck --name "$name" --root "$CHECKPOINTS" --db "$LIVE_DB" --home "$VGF_HOME" --sim-url "$SIM_URL"; then
    err "교차 검사에 실패해 복원 실패로 처리합니다. 시작은 막혀 있습니다. 끄려면 './demo stop', 다시 하려면 체크포인트를 새로 만들어 복원하세요."
    return 1
  fi
  say "준비 완료: 공장이 저장된 시각에서 기다립니다. 시작하려면 './demo checkpoint start' 를 실행하세요."
}

cmd_start() {
  local body
  body="$(curl -s --max-time 3 -X POST "$SIM_URL/control/start")"
  case "$body" in
    *'"paused":false'*) say "시작했습니다." ;;
    *'"reason"'*) err "시작하지 않았습니다: $(printf '%s' "$body" | python3 -c 'import json,sys; print(json.load(sys.stdin)["reason"])')"; return 1 ;;
    *) err "시뮬레이터가 답하지 않습니다. './demo checkpoint restore <이름> --yes' 를 먼저 실행하세요."; return 1 ;;
  esac
}

cmd_replay() {
  local name="${1:?사용법: ./demo checkpoint replay <이름> [--until 공장초]}"; shift
  publish_tools
  pg_up
  roles
  tool replay --name "$name" --root "$CHECKPOINTS" --migrations "$MIGRATIONS" --db "$REPLAY_DB" --lines "$LOGS/replay-$name.lines" "$@"
}

case "${1:-}" in
  save)    shift; cmd_save "$@" ;;
  restore) shift; cmd_restore "$@" ;;
  check)   shift; cmd_check "$@" ;;
  start)   cmd_start ;;
  replay)  shift; cmd_replay "$@" ;;
  *)
    echo "사용법: ./demo checkpoint save|restore|check|start|replay 중 하나를 실행하세요." >&2
    exit 2 ;;
esac
