#!/usr/bin/env bash
# Build OnixBoost + Setup.exe + Update.zip → dist/ → NL /opt/onixboost/public
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"          # .../onixboost/OnixBoost
PROJ="$(cd "$ROOT/.." && pwd)"                    # .../onixboost
SETUP="$PROJ/OnixBoost.Setup"
PUBLISH="$ROOT/publish"
OUT_DIR="$PROJ/dist"
VER="${1:-2.8.44}"
NL_HOST="${NL_HOST:-nl}"
NL_DIR="/opt/onixboost/public"
# Prefer :80 /onixboost (ISP-friendly); :8891 kept as mirror in version.json
NL_URL="http://31.42.177.124/onixboost"
NL_URL_LEGACY="http://31.42.177.124:8891"
NOTES="${NOTES:-Обновление OnixBoost $VER}"

mkdir -p "$OUT_DIR"

# Keep csproj versions in sync
sed -i -E "s|<Version>[0-9.]+</Version>|<Version>$VER</Version>|" \
  "$ROOT/OnixBoost.csproj" "$SETUP/OnixBoost.Setup.csproj"

echo "==> Publish OnixBoost $VER"
dotnet publish "$ROOT/OnixBoost.csproj" -c Release -f net8.0-windows -r win-x64 --self-contained true \
  -p:PublishSingleFile=false -p:Version="$VER" -o "$PUBLISH"

echo "==> Strip tunnel JSON from publish (CDN pack only)"
rm -f "$PUBLISH"/dpi/core/client*.json

echo "==> Build tunnel.pack"
python3 "$ROOT/packaging/build-tunnel-pack.py" -o "$OUT_DIR/tunnel.pack"

echo "==> Pre-ship verify"
python3 "$ROOT/packaging/verify-pre-ship.py"

echo "==> Pack payload.zip + OnixV-Soft-Update.zip"
rm -f "$SETUP/payload.zip" "$OUT_DIR/OnixV-Soft-Update.zip" "$OUT_DIR/OnixBoost-Update.zip"
python3 - <<PY
import zipfile, os, shutil
src = r"$PUBLISH"
payload = r"$SETUP/payload.zip"
update = r"$OUT_DIR/OnixV-Soft-Update.zip"
with zipfile.ZipFile(payload, "w", zipfile.ZIP_DEFLATED) as z:
    for root, dirs, files in os.walk(src):
        for f in files:
            p = os.path.join(root, f)
            z.write(p, os.path.relpath(p, src))
shutil.copy2(payload, update)
shutil.copy2(update, r"$OUT_DIR/OnixBoost-Update.zip")  # legacy alias
print("payload:", os.path.getsize(payload), "bytes")
print("update zip:", os.path.getsize(update), "bytes")
PY

echo "==> Publish OnixV-Soft-Setup.exe"
dotnet publish "$SETUP/OnixBoost.Setup.csproj" -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:Version="$VER" -o "$SETUP/publish"

cp -f "$SETUP/publish/OnixV-Soft-Setup.exe" "$OUT_DIR/OnixV-Soft-Setup.exe"
cp -f "$OUT_DIR/OnixV-Soft-Setup.exe" "$OUT_DIR/OnixBoost-Setup.exe"  # legacy alias

echo "==> version.json"
python3 - <<PY
import json
ver = {
  "version": "$VER",
  "url": "https://in.v-onix.com/onixboost/OnixV-Soft-Setup.exe",
  "zip": "https://in.v-onix.com/onixboost/OnixV-Soft-Update.zip",
  "tunnel": "https://in.v-onix.com/onixboost/tunnel.pack",
  "url_nl": "$NL_URL/OnixV-Soft-Setup.exe",
  "zip_nl": "$NL_URL/OnixV-Soft-Update.zip",
  "mirrors": [
    "https://in.v-onix.com/onixboost",
    "https://lk.v-onix.com/onixboost",
    "https://get.v-onix.com/onixboost",
    "http://111.88.82.71/onixboost",
    "$NL_URL",
  ],
  "notes": """$NOTES"""
}
path = r"$OUT_DIR/version.json"
open(path, "w", encoding="utf-8").write(json.dumps(ver, ensure_ascii=False, indent=2) + "\n")
print(open(path, encoding="utf-8").read())
PY

echo "==> Upload to NL $NL_HOST:$NL_DIR"
scp -o BatchMode=yes \
  "$OUT_DIR/OnixV-Soft-Setup.exe" \
  "$OUT_DIR/OnixV-Soft-Update.zip" \
  "$OUT_DIR/OnixBoost-Setup.exe" \
  "$OUT_DIR/OnixBoost-Update.zip" \
  "$OUT_DIR/tunnel.pack" \
  "$OUT_DIR/version.json" \
  "$NL_HOST:$NL_DIR/"

# RU edge (Ertelecom) — must not lag behind NL or clients download stale builds
echo "==> Upload to RU ru:/opt/subpage/onixboost"
scp -o BatchMode=yes -o ConnectTimeout=20 \
  "$OUT_DIR/OnixV-Soft-Setup.exe" \
  "$OUT_DIR/OnixV-Soft-Update.zip" \
  "$OUT_DIR/OnixBoost-Setup.exe" \
  "$OUT_DIR/OnixBoost-Update.zip" \
  "$OUT_DIR/tunnel.pack" \
  "$OUT_DIR/version.json" \
  ru:/opt/subpage/onixboost/ || echo "WARN: RU upload failed — NL still OK"

# keep soft landing page if present
ssh -o BatchMode=yes "$NL_HOST" "ls -lh $NL_DIR/"

echo "==> Verify NL + RU"
curl -fsSL "$NL_URL/version.json"; echo
curl -fsSL --max-time 12 https://in.v-onix.com/onixboost/version.json || echo "WARN: RU version.json unreachable"
echo
ls -lh "$OUT_DIR/OnixV-Soft-Setup.exe" "$OUT_DIR/OnixV-Soft-Update.zip"
echo "OK: NL $NL_URL ← $NL_DIR"
