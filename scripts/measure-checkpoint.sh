#!/usr/bin/env bash
# Measures what a checkpoint costs: the database copy by each method, pg_dump and pg_restore, the size of the bundle, and a whole restore into live mode.
# Needs ./demo start. It ends with ./demo checkpoint restore, so what was in the live line is replaced. Copies go to throw-away databases.
# Usage: scripts/measure-checkpoint.sh <report-folder> [runs, default 20] [units, default 2000]
set -u
root="$(cd "$(dirname "$0")/.." && pwd)"
report="${1:?사용법: scripts/measure-checkpoint.sh <폴더> [횟수] [물건 수]}"
runs="${2:-20}"
units="${3:-2000}"
pgbin="${PGBIN:-/opt/homebrew/opt/postgresql@18/bin}"
home="${VGF_HOME:-$HOME/vgf}"
name="measure-$$"
target=vgf_measure_copy
export LC_ALL=en_US.UTF-8
mkdir -p "$report"
out="$report/times.tsv"
: > "$out"

psql_timed() { # method-label, sql...   prints milliseconds of the last statement
  local label="$1"; shift
  local args=() s
  for s in "$@"; do args+=(-c "$s"); done
  "$pgbin/psql" -h 127.0.0.1 -p 55440 -U provingline -d postgres -q -v ON_ERROR_STOP=1 -c '\timing on' "${args[@]}" 2>&1 \
    | awk -v label="$label" '/^Time:/ { ms = $2 } END { if (ms == "") exit 1; print label "\t" ms }' >>"$out"
}

now_ms() { python3 -c 'import time; print(int(time.time() * 1000))'; }

conditions() { # label
  echo "== $1 $(date '+%Y-%m-%d %H:%M:%S %Z')"
  uptime
}
{
  echo "commit $(git -C "$root" rev-parse --short HEAD), runs $runs, units $units"
  sysctl -n machdep.cpu.brand_string
  sw_vers -productVersion
  "$pgbin/postgres" --version
  diskutil info "$(df "$home" | tail -1 | awk '{print $1}')" 2>/dev/null | grep -E 'File System Personality|Solid State'
  "$pgbin/psql" -h 127.0.0.1 -p 55440 -U provingline -d postgres -Atc "SELECT 'fsync=' || current_setting('fsync') || ' shared_buffers=' || current_setting('shared_buffers')"
  conditions start
} >"$report/conditions.txt"

"$root/demo" checkpoint save "$name" --units "$units" --until 999999999 | tee "$report/save.txt" || exit 1
bundle="$home/checkpoints/$name"
template="$(python3 -c "
import json
m = json.load(open('$bundle/manifest.json'))
print('vgf_ckpt_' + m['name'].replace('-', '_') + '_' + m['files']['postgres.dump']['sha256'][:8])")"
"$pgbin/psql" -h 127.0.0.1 -p 55440 -U provingline -d postgres -Atc "SELECT pg_database_size('$template')" >"$report/database-bytes.txt"
du -sk "$bundle" >"$report/bundle-kb.txt"
ls -l "$bundle" >"$report/bundle-files.txt"

for i in $(seq 1 "$runs"); do
  psql_timed clone "SET file_copy_method = clone" "CREATE DATABASE $target TEMPLATE $template STRATEGY FILE_COPY"
  "$pgbin/psql" -h 127.0.0.1 -p 55440 -U provingline -d postgres -q -c "DROP DATABASE $target"
  psql_timed copy "SET file_copy_method = copy" "CREATE DATABASE $target TEMPLATE $template STRATEGY FILE_COPY"
  "$pgbin/psql" -h 127.0.0.1 -p 55440 -U provingline -d postgres -q -c "DROP DATABASE $target"
  psql_timed wal_log "CREATE DATABASE $target TEMPLATE $template STRATEGY WAL_LOG"
  "$pgbin/psql" -h 127.0.0.1 -p 55440 -U provingline -d postgres -q -c "DROP DATABASE $target"

  "$pgbin/psql" -h 127.0.0.1 -p 55440 -U provingline -d postgres -q -c "CREATE DATABASE $target TEMPLATE template0"
  started="$(now_ms)"
  "$pgbin/pg_restore" -h 127.0.0.1 -p 55440 -U provingline -d "$target" --exit-on-error -j4 "$bundle/postgres.dump" || exit 1
  printf 'pg_restore\t%s\n' "$(( $(now_ms) - started ))" >>"$out"
  started="$(now_ms)"
  "$pgbin/pg_dump" -h 127.0.0.1 -p 55440 -U provingline -d "$target" -Fc -f "$report/dump.tmp" || exit 1
  printf 'pg_dump\t%s\n' "$(( $(now_ms) - started ))" >>"$out"
  "$pgbin/psql" -h 127.0.0.1 -p 55440 -U provingline -d postgres -q -c "DROP DATABASE $target"
done
rm -f "$report/dump.tmp"

started="$(now_ms)"
"$root/demo" checkpoint restore "$name" --yes | tee "$report/restore.txt" || exit 1
printf 'whole_restore\t%s\n' "$(( $(now_ms) - started ))" >>"$out"

conditions end >>"$report/conditions.txt"

python3 - "$out" <<'PY' | tee "$report/stats.txt"
import statistics, sys
rows = {}
for line in open(sys.argv[1]):
    label, ms = line.split('\t')
    rows.setdefault(label, []).append(float(ms))
print('method\truns\tmin_ms\tmedian_ms\tmax_ms')
for label, v in rows.items():
    print(f'{label}\t{len(v)}\t{min(v):.1f}\t{statistics.median(v):.1f}\t{max(v):.1f}')
PY
"$root/demo" checkpoint start >/dev/null
rm -rf "$bundle"
