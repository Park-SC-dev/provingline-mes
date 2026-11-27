#!/usr/bin/env bash
# PostgreSQL helper for the demo. Usage: pg-init.sh init|createdb  (env: VGF_HOME, VGF_PG_PORT)
# Touches only $VGF_HOME/pg. Local trust auth on 127.0.0.1 only; this is a demo database, not a secure one.
set -eu
PGBIN="${PGBIN:-/opt/homebrew/opt/postgresql@18/bin}"
VGF_HOME="${VGF_HOME:-$HOME/vgf}"
PORT="${VGF_PG_PORT:-55440}"
export LC_ALL=en_US.UTF-8

case "${1:-}" in
  init)
    if [ -f "$VGF_HOME/pg/PG_VERSION" ]; then
      echo "pg-init: 데이터 폴더가 이미 있어 초기화를 건너뜁니다 ($VGF_HOME/pg)."
      exit 0
    fi
    mkdir -p "$VGF_HOME/pg" "$VGF_HOME/pgsock"
    "$PGBIN/initdb" -D "$VGF_HOME/pg" -U provingline --auth=trust -E UTF8 --locale=en_US.UTF-8 >/dev/null
    echo "pg-init: 데이터베이스 폴더를 만들었습니다 ($VGF_HOME/pg)."
    ;;
  createdb)
    if "$PGBIN/psql" -h 127.0.0.1 -p "$PORT" -U provingline -d postgres -Atc "select 1 from pg_database where datname='provingline'" | grep -q 1; then
      exit 0
    fi
    "$PGBIN/createdb" -h 127.0.0.1 -p "$PORT" -U provingline provingline
    echo "pg-init: provingline 데이터베이스를 만들었습니다."
    ;;
  *)
    echo "사용법: pg-init.sh init|createdb 형태로 실행하세요." >&2
    exit 2
    ;;
esac
