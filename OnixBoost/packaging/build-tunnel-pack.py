#!/usr/bin/env python3
"""Build encrypted tunnel.pack for CDN (host/password + client-*.json templates).

Pack layout:
  magic b'OBTP' | ver u32le=1 | payload_len i32le | xor(zip) | sha256(key||xor_payload)

Zip contains meta.json + client-*.json (placeholders; Soft injects host/pass at runtime).
Secrets come from env or DE server — never written into public git.
"""
from __future__ import annotations

import argparse
import hashlib
import io
import json
import os
import subprocess
import sys
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
CORE = ROOT / "dpi" / "core"

# Must match RemoteTunnelProfile.DecodePackKey()
_PACK_KEY_XOR = bytes(
    [
        0x1A,
        0x6B,
        0x2C,
        0x4D,
        0x5E,
        0x0F,
        0x71,
        0x82,
        0x93,
        0xA4,
        0xB5,
        0xC6,
        0xD7,
        0xE8,
        0xF9,
        0x0A,
        0x11,
        0x22,
        0x33,
        0x44,
        0x55,
        0x66,
        0x77,
        0x88,
        0x99,
        0xAA,
        0xBB,
        0xCC,
        0xDD,
        0xEE,
        0xFF,
        0x10,
    ]
)
_PACK_KEY_MASK = b"OnixBoost.PackKey.v1!!!!!!!!"
MAGIC = b"OBTP"
PACK_VER = 1

CLIENT_FILES = (
    "client.json",
    "client-media.json",
    "client-svc.json",
    "client-telegram.json",
    "client-discord.json",
    "client-youtube.json",
)


def pack_key() -> bytes:
    return bytes(_PACK_KEY_XOR[i] ^ _PACK_KEY_MASK[i % len(_PACK_KEY_MASK)] for i in range(32))


def xor_bytes(data: bytes, key: bytes) -> bytes:
    return bytes(data[i] ^ key[i % len(key)] for i in range(len(data)))


def resolve_secrets(host: str | None, password: str | None) -> tuple[str, str]:
    host = (host or os.environ.get("ONIXBOOST_HY2_HOST") or "").strip()
    password = (password or os.environ.get("ONIXBOOST_HY2_PASSWORD") or "").strip()
    if host and password:
        return host, password
    # Fall back to DE sing-box (private ops host)
    try:
        out = subprocess.check_output(
            [
                "ssh",
                "-o",
                "BatchMode=yes",
                "-o",
                "ConnectTimeout=12",
                "de",
                "python3 -c \"import json; d=json.load(open('/opt/onixboost/server/server.json')); "
                "print(d.get('password') or open('/opt/onixboost/server/password').read().strip())\"",
            ],
            text=True,
            timeout=20,
        ).strip()
        if out and not password:
            password = out.splitlines()[-1].strip()
    except Exception as ex:
        print("WARN: could not read DE password:", ex, file=sys.stderr)
    if not host:
        raise SystemExit("set ONIXBOOST_HY2_HOST (private build only)")
    if not host or not password:
        raise SystemExit("need ONIXBOOST_HY2_HOST + ONIXBOOST_HY2_PASSWORD (or reachable de)")
    return host, password


def build_zip(host: str, password: str, port_tg: int, port_media: int) -> bytes:
    meta = {
        "host": host,
        "password": password,
        "port_tg": port_tg,
        "port_media": port_media,
        "files": list(CLIENT_FILES),
    }
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        zf.writestr("meta.json", json.dumps(meta, ensure_ascii=False, indent=2) + "\n")
        for name in CLIENT_FILES:
            path = CORE / name
            if not path.is_file():
                raise SystemExit(f"missing {path}")
            # Keep placeholders in templates; Soft PinTun fills host/pass.
            text = path.read_text(encoding="utf-8")
            raw = json.loads(text)
            for o in raw.get("outbounds") or []:
                if isinstance(o, dict) and o.get("type") == "hysteria2":
                    o["server"] = "0.0.0.0"
                    o["password"] = ""
            zf.writestr(name, json.dumps(raw, ensure_ascii=False, indent=2) + "\n")
    return buf.getvalue()


def seal(zip_bytes: bytes) -> bytes:
    key = pack_key()
    xored = xor_bytes(zip_bytes, key)
    digest = hashlib.sha256(key + xored).digest()
    return (
        MAGIC
        + PACK_VER.to_bytes(4, "little")
        + len(xored).to_bytes(4, "little", signed=True)
        + xored
        + digest
    )


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("-o", "--output", type=Path, required=True)
    ap.add_argument("--host", default=None)
    ap.add_argument("--password", default=None)
    ap.add_argument("--port-tg", type=int, default=3443)
    ap.add_argument("--port-media", type=int, default=4443)
    args = ap.parse_args()

    host, password = resolve_secrets(args.host, args.password)
    zip_bytes = build_zip(host, password, args.port_tg, args.port_media)
    pack = seal(zip_bytes)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_bytes(pack)
    print(f"OK tunnel.pack {args.output} ({len(pack)} bytes) host={host}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
