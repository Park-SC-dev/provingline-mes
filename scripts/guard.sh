#!/usr/bin/env bash
# Scans tracked files for forbidden claims and secrets. Exit 1 on any hit.
# The pattern lists (scripts/guard-*-patterns.txt) and guard.test.sh (which plants bad samples)
# are excluded from the scan so the guard does not fail on its own data.
set -u
root="$(git rev-parse --show-toplevel 2>/dev/null)" || { echo "guard: not a git repository" >&2; exit 2; }
cd "$root" || exit 2
dir="scripts"
status=0

files=()
while IFS= read -r f; do
  [ -f "$f" ] || continue
  case "$f" in
    "$dir/guard-forbidden-patterns.txt"|"$dir/guard-secret-patterns.txt"|"$dir/guard.test.sh") continue ;;
  esac
  files+=("$f")
done < <(git ls-files)

# 1. tracked files that must never be committed
for f in "${files[@]+"${files[@]}"}"; do
  lower="$(printf '%s' "$f" | tr '[:upper:]' '[:lower:]')"
  case "$lower" in
    *.pfx|*.pem|*.db|*.env)
      echo "guard: forbidden tracked file: $f" >&2; status=1 ;;
  esac
done

# 2. forbidden phrases and secret content
scan() { # label, pattern file
  [ -f "$2" ] || { echo "guard: missing $2" >&2; status=1; return; }
  [ "${#files[@]}" -gt 0 ] || return 0
  local out rc
  out="$(grep -n -I -E -f <(grep -v -E '^(#|$)' "$2") -- "${files[@]}" 2>&1)"
  rc=$?
  if [ "$rc" -eq 0 ]; then
    echo "guard: $1 found:" >&2
    echo "$out" >&2
    status=1
  elif [ "$rc" -ne 1 ]; then
    echo "guard: grep failed (exit $rc) for $1 patterns:" >&2
    echo "$out" >&2
    status=1
  fi
}
scan "forbidden phrase" "$dir/guard-forbidden-patterns.txt"
scan "secret" "$dir/guard-secret-patterns.txt"

[ "$status" -eq 0 ] && echo "guard: ok"
exit "$status"
