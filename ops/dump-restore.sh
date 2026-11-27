#!/usr/bin/env bash
# The data half of './demo dump' and './demo restore'. Started by ./demo, which exports VGF_HOME, PGBIN and LC_ALL. Do not run directly.
#   dump [file]              the demo database as one pg_dump file (custom format, compressed) and a .json next to it: build hash, newest migration,
#                            factory time, lockstep days. Default file: $VGF_HOME/dumps/provingline-<hash>-<factory days>d.dump. The demo keeps running.
#   restore <file> --yes     replaces the demo database with the file: stops the demo, deletes $VGF_HOME/pg, gateway and factorysim (as reset does),
#                            makes an empty database with the roles, pg_restore, marks the data as lockstep history (so no live line runs on it),
#                            then './demo start --no-line', which applies any migration newer than the file and checks it as on every start.
#   restore release:<tag> --yes   the same with the .dump asset of a GitHub release of this repository (gh, signed in). Saved under $VGF_HOME/dumps.
# Why a file and not a refill: refilling 20 factory days takes about 3 hours (scripts/demo-busy.sh 20, 2026-11-21); restoring takes minutes.
# Bash 3.2 compatible.
set -u

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
: "${VGF_HOME:?./demo dump 또는 ./demo restore 로 실행하세요}"
: "${PGBIN:?./demo dump 또는 ./demo restore 로 실행하세요}"
PG_PORT=55440
DUMPS="$VGF_HOME/dumps"
LOGS="$VGF_HOME/logs"
psql_() { "$PGBIN/psql" -h 127.0.0.1 -p "$PG_PORT" -U provingline -X -qAt -v ON_ERROR_STOP=1 "$@"; }
fail() { echo "[오류] $*" >&2; exit 1; }

cmd_dump() {
  "$PGBIN/pg_isready" -h 127.0.0.1 -p "$PG_PORT" >/dev/null 2>&1 || fail "데모 PostgreSQL이 꺼져 있습니다. './demo start --no-line' 으로 켠 뒤 다시 실행하세요."
  local hash ts days newest file
  hash="$(git -C "$ROOT" rev-parse --short HEAD 2>/dev/null || echo unknown)"
  ts="$(psql_ -d provingline -c "SELECT coalesce(max(factory_at)::bigint, 0) FROM audit.txn_log")" || fail "데모 DB를 읽지 못했습니다. './demo start --no-line' 으로 켰는지 확인하세요."
  days=$((ts / 86400))
  newest="$(psql_ -d provingline -c "SELECT max(version) FROM ops.schema_migrations" 2>/dev/null || true)"
  file="${1:-$DUMPS/provingline-$hash-${days}d.dump}"
  mkdir -p "$(dirname "$file")"
  echo "dump: 데모 DB를 $file 에 씁니다 (공장 ${days}일, 빌드 $hash)."
  "$PGBIN/pg_dump" -h 127.0.0.1 -p "$PG_PORT" -U provingline -d provingline -Fc -Z 6 -f "$file.part" || { rm -f "$file.part"; fail "pg_dump가 실패했습니다. 위 메시지를 확인하세요."; }
  mv "$file.part" "$file"
  local history=""
  [ -f "$VGF_HOME/factorysim/lockstep-history" ] && history="$(tr -d '\n' < "$VGF_HOME/factorysim/lockstep-history")"
  printf '{"buildHash":"%s","newestMigration":"%s","factoryTsMax":%s,"factoryDays":%s,"lockstepHistory":"%s","made":"%s","bytes":%s}\n' \
    "$hash" "$newest" "$ts" "$days" "$history" "$(date '+%Y-%m-%dT%H:%M:%S%z')" "$(wc -c < "$file" | tr -d ' ')" > "$file.json"
  echo "dump: 끝. $(du -h "$file" | cut -f1). 다른 컴퓨터에서는 './demo restore <파일> --yes' 로 복원합니다."
  echo "      깃허브 릴리스에 올리려면: gh release create <tag> \"$file\" \"$file.json\" (저장소가 비공개면 받는 쪽도 gh 로그인이 필요합니다)"
}

fetch_release() { # tag -> prints the local .dump path
  local tag="$1" dir="$DUMPS/release-$1"
  command -v gh >/dev/null 2>&1 || fail "gh(GitHub CLI)가 없습니다. 'brew install gh' 후 'gh auth login' 을 하거나, 파일을 직접 받아 './demo restore <파일> --yes' 로 복원하세요."
  mkdir -p "$dir"
  if ! ls "$dir"/*.dump >/dev/null 2>&1; then
    echo "restore: 릴리스 $tag 에서 덤프를 받습니다." >&2
    (cd "$ROOT" && gh release download "$tag" --pattern '*.dump' --pattern '*.dump.json' --dir "$dir" --clobber) >&2 \
      || fail "릴리스 $tag 를 받지 못했습니다. 'gh release list' 로 이름을 확인하고, 비공개 저장소면 'gh auth login' 을 먼저 하세요."
  fi
  ls "$dir"/*.dump | head -1
}

cmd_restore() {
  local src="" yes=0 a
  for a in "$@"; do case "$a" in --yes) yes=1 ;; *) src="$a" ;; esac; done
  [ -n "$src" ] || fail "복원할 파일을 주세요. 예: './demo restore ~/vgf/dumps/provingline-abc1234-20d.dump --yes' 또는 './demo restore release:demo-data-20d --yes'"
  local file
  case "$src" in
    release:*) file="$(fetch_release "${src#release:}")" || exit 1 ;;
    *) file="$src" ;;
  esac
  [ -f "$file" ] || fail "파일이 없습니다: $file"
  "$PGBIN/pg_restore" -l "$file" >/dev/null 2>&1 || fail "pg_dump 파일이 아니거나 깨졌습니다: $file ('./demo dump' 로 만든 파일을 쓰세요)"
  echo "restore: $file"
  [ -f "$file.json" ] && echo "         $(cat "$file.json")"
  echo "restore: 지금 데모 데이터를 지우고 이 파일로 바꿉니다: $VGF_HOME/pg, $VGF_HOME/gateway, $VGF_HOME/factorysim (빌드, 로그, 체크포인트, 덤프는 남습니다)"
  [ "$yes" -eq 1 ] || fail "아직 아무것도 지우지 않았습니다. 바꾸려면 끝에 --yes 를 붙여 다시 실행하세요."

  "$ROOT/demo" stop >/dev/null || fail "데모를 끄지 못했습니다. './demo stop' 을 직접 실행해 메시지를 확인하세요."
  rm -rf "$VGF_HOME/pg" "$VGF_HOME/gateway" "$VGF_HOME/factorysim" "$VGF_HOME/pgsock" "$VGF_HOME/pc.sock"
  mkdir -p "$LOGS"
  "$ROOT/ops/pg-init.sh" init || fail "PostgreSQL 데이터 폴더를 만들지 못했습니다."
  # PostgreSQL alone, the way process-compose starts it, only while the file goes in.
  "$PGBIN/pg_ctl" -D "$VGF_HOME/pg" -l "$LOGS/postgres-restore.log" -w -t 60 \
    -o "-p $PG_PORT -k $VGF_HOME/pgsock -c listen_addresses=127.0.0.1" start >/dev/null || fail "PostgreSQL을 켜지 못했습니다. $LOGS/postgres-restore.log 를 확인하세요."
  local ok=1 started; started=$(date +%s)
  VGF_PG_PORT="$PG_PORT" "$ROOT/ops/pg-init.sh" createdb \
    && psql_ -d provingline -f "$ROOT/db/bootstrap/roles.sql" >/dev/null \
    && "$PGBIN/pg_restore" -h 127.0.0.1 -p "$PG_PORT" -U provingline -d provingline --exit-on-error -j 4 "$file" \
    && psql_ -d provingline -c "ANALYZE" >/dev/null \
    || ok=0
  # pg_restore brings no planner statistics, and autovacuum never analyzes a partitioned parent (wip.cell_results): without this ANALYZE the
  # first cause-candidate query after a restore ran into the statement timeout (2026-11-28).
  "$PGBIN/pg_ctl" -D "$VGF_HOME/pg" -w -m fast stop >/dev/null
  [ "$ok" -eq 1 ] || fail "복원에 실패했습니다. 데모 DB가 비었거나 반쯤 들어간 상태이니 './demo restore <파일> --yes' 를 다시 하거나 './demo reset --yes' 로 지우세요."
  echo "restore: 데이터를 넣었습니다 ($(( $(date +%s) - started ))초)."
  # The history was made by lockstep (scripts/demo-busy.sh): no live line may run on it (RestoreDrop.LockstepPath; ./demo start refuses without --no-line).
  mkdir -p "$VGF_HOME/factorysim"
  printf 'lockstep (restored from %s)\n' "$(basename "$file")" > "$VGF_HOME/factorysim/lockstep-history"
  "$ROOT/demo" start --no-line || fail "복원은 끝났지만 데모가 시작하지 못했습니다. 위 메시지를 확인하세요."
  echo "restore: 끝. 운영 화면은 http://localhost:5181 입니다."
}

case "${1:-}" in
  dump) shift; cmd_dump "$@" ;;
  restore) shift; cmd_restore "$@" ;;
  *) fail "사용법: ./demo dump [파일] 또는 ./demo restore <파일|release:태그> --yes" ;;
esac
