#!/usr/bin/env bash
# Failure tests for guard.sh: each case builds a throwaway git repo and checks the exit code.
set -u
here="$(cd "$(dirname "$0")" && pwd)"
fail=0

run_case() { # name, expected_exit, setup-command
  local name="$1" want="$2" setup="$3" tmp
  tmp="$(mktemp -d)"
  git -C "$tmp" init -q
  mkdir -p "$tmp/scripts"
  cp "$here/guard.sh" "$here"/guard-*-patterns.txt "$tmp/scripts/"
  (cd "$tmp" && eval "$setup" && git add -A)
  (cd "$tmp" && bash scripts/guard.sh >/dev/null 2>&1)
  local got=$?
  rm -rf "$tmp"
  if [ "$got" -eq "$want" ]; then echo "PASS $name"; else echo "FAIL $name (want $want got $got)"; fail=1; fi
}

phrase="$(grep -v -E '^(#|$)' "$here/guard-forbidden-patterns.txt" | head -1)"
run_case clean 0 'echo "hello" > a.txt'
run_case forbidden-phrase 1 "echo '$phrase' > a.md"
run_case private-key 1 'printf -- "-----BEGIN PRIVATE KEY-----\n" > k.txt'
run_case tracked-pem 1 'echo x > cert.pem'
run_case tracked-pfx 1 'echo x > cert.pfx'
run_case tracked-db 1 'echo x > data.db'
run_case tracked-env 1 'echo x > prod.env'
run_case tracked-upper-pem 1 'echo x > K.PEM'
run_case tracked-mixed-pfx 1 'echo x > a.Pfx'
run_case tracked-upper-env 1 'echo x > X.ENV'
run_case malformed-pattern 1 "echo '(' >> scripts/guard-forbidden-patterns.txt; echo ok > a.txt"
run_case ots-positive 1 'echo "this is OTS." > a.md'
run_case ots-negative-bots 0 'echo "BOTS run" > a.md'
run_case ots-negative-cots 0 'echo "COTS parts" > a.md'
exit "$fail"
