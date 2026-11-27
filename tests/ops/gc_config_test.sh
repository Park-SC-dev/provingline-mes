#!/usr/bin/env bash
# The four services must publish with Workstation GC. They use Microsoft.NET.Sdk.Web, which defaults to Server GC ("System.GC.Server": true in the
# published runtimeconfig.json). Server GC did not collect at all for 20+ minutes at 60x and let FactorySim's resident memory climb 16 MiB/min
# (docs/measurements/m0-budget.md). Directory.Build.props sets ServerGarbageCollection=false; this test reads what actually got published.
# Usage: tests/ops/gc_config_test.sh   Needs no running service. Publishes Release into a temporary folder.
set -u
root="$(cd "$(dirname "$0")/../.." && pwd)"
export DOTNET_ROOT="${DOTNET_ROOT:-/opt/homebrew/opt/dotnet/libexec}"
dotnet="$DOTNET_ROOT/dotnet"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
fail=0
pass() { echo "ok   - $1"; }
bad()  { echo "FAIL - $1"; fail=1; }

for svc in Plant.Api Eap.Gateway FactorySim Ops.Console OnCall; do
  if ! "$dotnet" publish "$root/src/$svc/$svc.csproj" -c Release -o "$tmp/$svc" --nologo -v q >"$tmp/log" 2>&1; then cat "$tmp/log"; bad "$svc Release publish"; continue; fi
  cfg="$tmp/$svc/$svc.runtimeconfig.json"
  if [ ! -f "$cfg" ]; then bad "$svc has no runtimeconfig.json"; continue; fi
  if tr -d ' \n\r' <"$cfg" | grep -q '"System.GC.Server":true'; then bad "$svc publishes with Server GC"; else pass "$svc does not publish with Server GC"; fi
done
exit "$fail"
