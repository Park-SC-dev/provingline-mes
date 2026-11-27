#!/usr/bin/env bash
# Looks at published files, not at the source. In every Release assembly it searches for the names and strings of the kill point and of the negative control.
# Both markers sit inside the #if blocks, so their absence shows those blocks were not compiled. It is a search for markers, not a proof about every instruction.
# The same scan must find each marker in the build that should have it, or the scan itself proves nothing.
# Usage: tests/ops/release_no_failpoints_test.sh   Needs no running service. Publishes into a temporary folder.
set -u
root="$(cd "$(dirname "$0")/../.." && pwd)"
export DOTNET_ROOT="${DOTNET_ROOT:-/opt/homebrew/opt/dotnet/libexec}"
dotnet="$DOTNET_ROOT/dotnet"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
fail=0
pass() { echo "ok   - $1"; }
bad()  { echo "FAIL - $1"; fail=1; }

# Exit 0 when a folder's own assemblies contain any of the markers after the folder, as a type name (UTF-8) or a string literal (UTF-16).
has_marker() {
  python3 - "$@" <<'PY'
import glob, os, sys
markers = sys.argv[2:]
own = ("Plant.Api.dll", "Plant.Mes.dll", "Plant.Checkpoint.dll", "Eap.Gateway.dll", "FactorySim.dll", "Ops.Console.dll", "Plant.Migrator.dll", "ProvingLine.Contracts.dll")
hits = []
for path in glob.glob(os.path.join(sys.argv[1], "**", "*.dll"), recursive=True):
    if os.path.basename(path) not in own: continue
    data = open(path, "rb").read()
    hits += [f"{os.path.basename(path)}: {m}" for m in markers if m.encode("utf-8") in data or m.encode("utf-16-le") in data]
print("\n".join(sorted(set(hits))))
sys.exit(0 if hits else 1)
PY
}

constants() { "$dotnet" msbuild "$root/src/Plant.Api/Plant.Api.csproj" -getProperty:DefineConstants -p:Configuration="$1" 2>/dev/null; }

for svc in Plant.Api Plant.Checkpoint Eap.Gateway FactorySim Ops.Console Plant.Migrator; do
  "$dotnet" publish "$root/src/$svc/$svc.csproj" -c Release -o "$tmp/release/$svc" --nologo -v q >"$tmp/log" 2>&1 || { cat "$tmp/log"; bad "$svc Release publish"; }
done
"$dotnet" publish "$root/src/Plant.Api/Plant.Api.csproj" -c Fault -o "$tmp/fault/Plant.Api" --nologo -v q >"$tmp/log" 2>&1 || { cat "$tmp/log"; bad "Plant.Api Fault publish"; }
"$dotnet" publish "$root/src/Plant.Api/Plant.Api.csproj" -c FaultNoStored -o "$tmp/nostored/Plant.Api" --nologo -v q >"$tmp/log" 2>&1 || { cat "$tmp/log"; bad "Plant.Api FaultNoStored publish"; }

kill_point="FailPoints PL_FAILPOINT after_commit_before_response"
negative="PL_NO_STORED_RESPONSE FreshAnswerAsync"
if out="$(has_marker "$tmp/release" $kill_point)"; then bad "Release assemblies contain a kill point: $out"; else pass "no kill point marker in any Release assembly"; fi
if has_marker "$tmp/fault" $kill_point >/dev/null; then pass "the same scan finds the kill point in the Fault build"; else bad "the scan cannot see the kill point even in Fault, so it proves nothing"; fi
if out="$(has_marker "$tmp/release" $negative)"; then bad "Release assemblies contain the negative control: $out"; else pass "no negative-control marker in any Release assembly"; fi
if out="$(has_marker "$tmp/fault" $negative)"; then bad "Fault contains the negative control: $out"; else pass "no negative-control marker in the Fault build"; fi
if has_marker "$tmp/nostored" $negative >/dev/null; then pass "the same scan finds the negative control in the FaultNoStored build"; else bad "the scan cannot see the negative control even in FaultNoStored, so it proves nothing"; fi

release="$(constants Release)"
case "$release" in
  *PL_*) bad "Release defines $release" ;;
  *) pass "Release defines no PL_ constant ($release)" ;;
esac
case "$(constants Fault)" in
  *PL_FAILPOINTS*) pass "Fault defines PL_FAILPOINTS" ;;
  *) bad "Fault does not define PL_FAILPOINTS" ;;
esac
case "$(constants FaultNoStored)" in
  *PL_NO_STORED_RESPONSE*) pass "FaultNoStored defines PL_NO_STORED_RESPONSE" ;;
  *) bad "FaultNoStored does not define PL_NO_STORED_RESPONSE" ;;
esac
case "$(constants Fault)" in
  *PL_NO_STORED_RESPONSE*) bad "Fault must keep the stored answer" ;;
  *) pass "Fault keeps the stored answer" ;;
esac

exit "$fail"
