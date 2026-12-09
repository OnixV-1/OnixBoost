#!/usr/bin/env bash
# Smoke: build + path sanity for OnixBoost Power UI (Linux host).
# Windows publish is optional when net8.0-windows targeting pack is present.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
PROJ="$ROOT/OnixBoost/OnixBoost.csproj"
OUT_L="/tmp/onixboost-smoke-linux"
OUT_W="/tmp/onixboost-smoke-win"
fail=0

echo "== Linux net8.0 Release =="
dotnet build "$PROJ" -c Release -f net8.0 -o "$OUT_L"
test -f "$OUT_L/OnixBoost.dll" || { echo "missing OnixBoost.dll"; fail=1; }

echo "== Required sources =="
for f in \
  OnixBoost/MainWindow.axaml \
  OnixBoost/MainWindow.axaml.cs \
  OnixBoost/Services/DnsSpoofChecker.cs \
  OnixBoost/Services/RivalShells.cs \
  OnixBoost/Services/VpnPresence.cs \
  OnixBoost/Services/SupportReport.cs \
  OnixBoost/Services/UserSites.cs \
  OnixBoost/Services/DiagIssue.cs \
  OnixBoost/Assets/onixboost.png \
  OnixBoost/Assets/icon-telegram.png
do
  if [[ ! -e "$ROOT/$f" ]]; then echo "MISSING $f"; fail=1; else echo "ok $f"; fi
done

echo "== UI markers =="
rg -n "OnPowerClick|PowerOnAsync|PowerOffAsync|DnsSpoofChecker|StartWatchdog|OnUserSites|WizardOverlay" \
  "$ROOT/OnixBoost/MainWindow.axaml.cs" >/dev/null \
  || { echo "MainWindow wiring markers missing"; fail=1; }
rg -n 'x:Name="PowerBtn"|x:Name="GamesSwitch"|x:Name="TgSwitch"|x:Name="WizardOverlay"' \
  "$ROOT/OnixBoost/MainWindow.axaml" >/dev/null \
  || { echo "MainWindow AXAML markers missing"; fail=1; }

echo "== Optional Windows TFM =="
if dotnet build "$PROJ" -c Release -f net8.0-windows -o "$OUT_W" >/tmp/onixboost-smoke-win.log 2>&1; then
  echo "windows TFM ok"
else
  echo "windows TFM skipped/failed (ok on Linux CI without windows pack)"
  tail -n 5 /tmp/onixboost-smoke-win.log || true
fi

if [[ "$fail" -ne 0 ]]; then
  echo "SMOKE FAIL"
  exit 1
fi
echo "SMOKE OK"
