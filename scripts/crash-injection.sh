#!/usr/bin/env bash
# Publishes the Fault builds and runs tests/E2E.Tests/CrashInjectionTests against them: Plant.Api kills, Gateway kills, negative control.
# Needs PostgreSQL on 55440 (./demo start). The tests use their own database clone, ports and home folder, so the demo itself is not touched.
# A test that skips or is not found fails this script: a partial environment must not stay green.
# Usage: scripts/crash-injection.sh <report-folder>              the whole class, about 25 minutes
#        scripts/crash-injection.sh --negative <report-folder>   the kill and ledger tests against FaultNoStored: every one must fail, about 10 minutes
#        scripts/crash-injection.sh --publish-only
set -u
root="$(cd "$(dirname "$0")/.." && pwd)"
if [ -z "${DOTNET_ROOT:-}" ]; then # .NET 10: dotnet@10 first, like ./demo
  if [ -x /opt/homebrew/opt/dotnet@10/libexec/dotnet ]; then DOTNET_ROOT=/opt/homebrew/opt/dotnet@10/libexec; else DOTNET_ROOT=/opt/homebrew/opt/dotnet/libexec; fi
fi
export DOTNET_ROOT
export DOTNET_CLI_UI_LANGUAGE=en # the summary below is read by name
home="${VGF_HOME:-$HOME/vgf}"
fault="$home/publish-fault"
nostored="$home/publish-fault-nostored"
dotnet="$DOTNET_ROOT/dotnet"
hash="$(git -C "$root" rev-parse --short HEAD)"
logs="$home/logs"
expected_tests=14 # 3 kill, 1 ledger, 3 negative, 2 Gateway, 1 FactorySim, 1 + 3 failpoint. Change it together with the class.
negative_tests=4
mkdir -p "$logs"

publish() { # service, configuration, target
  if ! "$dotnet" publish "$root/src/$1/$1.csproj" -c "$2" -o "$3/$1" -p:SourceRevisionId="$hash" --nologo -v q >"$logs/publish-$2-$1.log" 2>&1; then
    echo "[오류] $1 $2 publish에 실패했습니다. $logs/publish-$2-$1.log 를 확인하세요." >&2
    exit 1
  fi
}

count() { # field, output file
  sed -n "s/^ *$1: *\([0-9][0-9]*\).*/\1/p" "$2" | tail -1
}

# True when this test failed for this reason. Any other failure, such as PostgreSQL being down, proves nothing about the checks.
failed_because() { # test name, expected text, output file
  awk -v start="failed E2E.Tests.CrashInjectionTests.$1 " 'index($0, start) == 1 { on = 1; print; next } /^failed / { on = 0 } on' "$3" | grep -q "$2"
}

for svc in Plant.Api Eap.Gateway FactorySim; do
  publish "$svc" Fault "$fault"
  publish "$svc" FaultNoStored "$nostored"
done
echo "publish: $fault, $nostored ($hash)"
[ "${1:-}" = "--publish-only" ] && exit 0

if [ "${1:-}" = "--negative" ]; then
  report="${2:?사용법: scripts/crash-injection.sh --negative <report-folder>}"
  mkdir -p "$report"
  output="$report/negative-control.txt"
  PL_FAULT_PUBLISH="$nostored" PL_FAULT_PUBLISH_NOSTORED="$nostored" PL_CRASH_REPORT_DIR="$report/negative" \
    "$dotnet" test --project "$root/tests/E2E.Tests" --nologo -v q -- \
    --filter-method 'E2E.Tests.CrashInjectionTests.Kill_after_commit_100_times_same_answer_one_effect' \
    --filter-method 'E2E.Tests.CrashInjectionTests.Kill_after_commit_on_start_30_times_same_answer_one_effect' \
    --filter-method 'E2E.Tests.CrashInjectionTests.Kill_after_commit_on_track_out_30_times_same_answer_one_effect' \
    --filter-method 'E2E.Tests.CrashInjectionTests.Ledger_matches_mes_records' >"$output" 2>&1
  failed="$(count failed "$output")"; total="$(count total "$output")"
  echo "음성 대조: $total 건 중 실패 $failed 건 ($hash). 기록: $output"
  if [ "$total" != "$negative_tests" ] || [ "$failed" != "$negative_tests" ]; then
    echo "[오류] 음성 대조 시험 $negative_tests 건이 전부 실패해야 합니다." >&2
    exit 1
  fi
  # Since Task 10 the Track-out case fails on the answer too: the repeated P08 Track-out is refused CHECK_FAILED (stack codes taken).
  reasons=0
  for expected in \
    'Kill_after_commit_100_times_same_answer_one_effect|같은 답이 아님' \
    'Kill_after_commit_on_start_30_times_same_answer_one_effect|같은 답이 아님' \
    'Kill_after_commit_on_track_out_30_times_same_answer_one_effect|같은 답이 아님' \
    'Ledger_matches_mes_records|같은 답이 아님'; do
    if ! failed_because "${expected%%|*}" "${expected#*|}" "$output"; then
      echo "[오류] ${expected%%|*} 가 예상한 이유로 실패하지 않았습니다. '${expected#*|}' 가 없습니다. $output 를 확인하세요." >&2
      reasons=1
    fi
  done
  exit "$reasons"
fi

report="${1:?사용법: scripts/crash-injection.sh <report-folder>}"
mkdir -p "$report"
output="$report/test-output.txt"
PL_FAULT_PUBLISH="$fault" PL_FAULT_PUBLISH_NOSTORED="$nostored" PL_CRASH_REPORT_DIR="$report" \
  "$dotnet" test --project "$root/tests/E2E.Tests" --nologo -v q -- --filter-class 'E2E.Tests.CrashInjectionTests' >"$output" 2>&1
rc=$?
tail -8 "$output"
total="$(count total "$output")"; succeeded="$(count succeeded "$output")"; skipped="$(count skipped "$output")"
if [ "$rc" -ne 0 ] || [ "$total" != "$expected_tests" ] || [ "$succeeded" != "$expected_tests" ] || [ "$skipped" != "0" ]; then
  echo "[오류] 시험 $expected_tests 건이 전부 통과해야 합니다. 합계 ${total:-없음}, 성공 ${succeeded:-없음}, 건너뜀 ${skipped:-없음}, 종료 코드 $rc. $output 를 확인하세요." >&2
  exit 1
fi
echo "통과: $succeeded/$expected_tests ($hash). 보고: $report"
