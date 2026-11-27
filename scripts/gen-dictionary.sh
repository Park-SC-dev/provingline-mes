#!/usr/bin/env bash
# Writes docs/data-dictionary.md from ui.v_data_dictionary (the catalog and ops.table_catalog), so the document cannot drift from the database.
# Usage: scripts/gen-dictionary.sh [output=docs/data-dictionary.md]    Needs PostgreSQL on 55440 with the migrated database (./demo start, or ./demo start --no-line).
set -u
root="$(cd "$(dirname "$0")/.." && pwd)"
out="${1:-$root/docs/data-dictionary.md}"
pgbin="${PGBIN:-/opt/homebrew/opt/postgresql@18/bin}"
export LC_ALL=en_US.UTF-8
psql_() { "$pgbin/psql" -h 127.0.0.1 -p 55440 -U vgf_readonly -d provingline -v ON_ERROR_STOP=1 -X "$@"; }
tmp="$(mktemp)"
trap 'rm -f "$tmp"' EXIT

# One tab-separated row per column; tabs and newlines inside a text are flattened to a space.
psql_ -At -F $'\t' -c "
SELECT schema_name || '.' || table_name, column_no, column_name, data_type, CASE WHEN not_null THEN 'NOT NULL' ELSE '' END,
       regexp_replace(coalesce(why, ''), '[\t\r\n|]+', ' ', 'g'),
       regexp_replace(coalesce(table_why, ''), '[\t\r\n|]+', ' ', 'g'),
       coalesce(owner_module, ''), regexp_replace(coalesce(writers, ''), '[\t\r\n|]+', ' ', 'g'), regexp_replace(coalesce(retention, ''), '[\t\r\n|]+', ' ', 'g')
FROM ui.v_data_dictionary ORDER BY schema_name, table_name, column_no" >"$tmp" || { echo "[오류] ui.v_data_dictionary 를 읽지 못했습니다. ./demo start 로 데이터베이스를 켜세요." >&2; exit 1; }

python3 - "$tmp" "$out" <<'PY'
import sys, itertools
rows = [l.rstrip("\n").split("\t") for l in open(sys.argv[1], encoding="utf-8") if l.strip()]
out = ["# 데이터 사전", "",
       "`scripts/gen-dictionary.sh` 가 `ui.v_data_dictionary`(카탈로그 + `ops.table_catalog`)에서 만듭니다. 손으로 고치지 마세요. 열의 이유는 DB 의 COMMENT 가 원본입니다.", "",
       f"표 {len({r[0] for r in rows})}개, 열 {len(rows)}개.", ""]
for table, group in itertools.groupby(rows, key=lambda r: r[0]):
    g = list(group)
    first = g[0]
    out += [f"## {table}", ""]
    if first[6]: out += [first[6], ""]
    out += [f"소유 모듈: {first[7] or '–'} · 쓰는 주체: {first[8] or '–'} · 보존: {first[9] or '–'}", "",
            "| 열 | 형식 | 이유 |", "|---|---|---|"]
    for r in g:
        out.append(f"| `{r[2]}` | {r[3]} {r[4]} | {r[5] or '–'} |".replace("  |", " |"))
    out.append("")
open(sys.argv[2], "w", encoding="utf-8").write("\n".join(out))
PY
echo "gen-dictionary: $out ($(grep -c '^## ' "$out")개 표)"
