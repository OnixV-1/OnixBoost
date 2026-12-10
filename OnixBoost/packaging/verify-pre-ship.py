#!/usr/bin/env python3
"""Pre-ship checks — fail release if media TUN catch-all or missing proxy/PAC wiring."""
from __future__ import annotations

import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PUBLISH = ROOT / "publish"
DPI = PUBLISH / "dpi"
SRC_CORE = ROOT / "dpi" / "core"

errors: list[str] = []


def fail(msg: str) -> None:
    errors.append(msg)
    print("FAIL:", msg)


def ok(msg: str) -> None:
    print("OK:", msg)


def need(path: Path) -> None:
    if not path.is_file():
        fail(f"missing file: {path.relative_to(ROOT)}")
    else:
        ok(f"file {path.relative_to(ROOT)}")


def main() -> int:
    print("==> verify-pre-ship")
    for p in (
        SRC_CORE / "client-svc.json",
        SRC_CORE / "client-telegram.json",
        DPI / "core" / "OnixBoost.exe",
        DPI / "core" / "wintun.dll",
        PUBLISH / "OnixBoost.dll",
        ROOT / "Services" / "SystemProxyHelper.cs",
    ):
        need(p)

    svc = json.loads((SRC_CORE / "client-svc.json").read_text(encoding="utf-8"))
    inbounds = svc.get("inbounds") or []
    types = [i.get("type") for i in inbounds]
    if "mixed" not in types:
        fail("client-svc.json must use mixed inbound (no catch-all TUN for YT/TW)")
    else:
        ok("client-svc mixed inbound")
    if any(i.get("type") == "tun" for i in inbounds):
        fail("client-svc.json must NOT contain tun (YT/TW must not touch routing table)")
    else:
        ok("client-svc has no TUN")

    port = next((i.get("listen_port") for i in inbounds if i.get("type") == "mixed"), None)
    if port != 17890:
        fail(f"mixed listen_port={port}, want 17890")
    else:
        ok("mixed port 17890")

    tg = json.loads((SRC_CORE / "client-telegram.json").read_text(encoding="utf-8"))
    tg_in = (tg.get("inbounds") or [{}])[0]
    if tg_in.get("interface_name") != "OnixBoostTG" or not tg_in.get("route_address"):
        fail("telegram must stay OnixBoostTG + route_address")
    else:
        ok("telegram selective TUN intact")

    store = (ROOT / "Services" / "TunnelConfigStore.cs").read_text(encoding="utf-8")
    engine = (ROOT / "Services" / "TunnelEngine.cs").read_text(encoding="utf-8")
    proxy = (ROOT / "Services" / "SystemProxyHelper.cs").read_text(encoding="utf-8")
    mw = (ROOT / "MainWindow.axaml.cs").read_text(encoding="utf-8")
    remote = (ROOT / "Services" / "RemoteTunnelProfile.cs").read_text(encoding="utf-8")

    need(ROOT / "Services" / "RemoteTunnelProfile.cs")
    need(ROOT / "packaging" / "build-tunnel-pack.py")
    if "Hy2PassXor" in store or "Hy2HostXor" in store:
        fail("TunnelConfigStore must not embed HY2 XOR secrets — use RemoteTunnelProfile")
    else:
        ok("no embedded HY2 XOR in TunnelConfigStore")
    if "RemoteTunnelProfile.EnsureAsync" not in mw:
        fail("PowerOn must call RemoteTunnelProfile.EnsureAsync")
    else:
        ok("PowerOn loads RemoteTunnelProfile")
    if "RemoteTunnelProfile.EnsureAsync" not in engine:
        fail("TunnelEngine.StartProfile must EnsureAsync before materialize")
    else:
        ok("TunnelEngine loads RemoteTunnelProfile")
    if "OBTP" not in remote or "tunnel.pack" not in remote:
        fail("RemoteTunnelProfile pack format incomplete")
    else:
        ok("RemoteTunnelProfile pack format present")

    # Shipping tree must not contain tunnel JSON (CDN pack only)
    shipped = list((DPI / "core").glob("client*.json")) if (DPI / "core").is_dir() else []
    if shipped:
        fail("publish/dpi/core still has client*.json: " + ", ".join(p.name for p in shipped))
    else:
        ok("publish has no client*.json (CDN pack)")

    for must, blob, label in (
        ("AppendMixedInboundToHy2", store, "store"),
        ("ScrubRuntimeLeaf", store, "store"),
        ("RemoteTunnelProfile", store, "store"),
        ("EnableMediaPac", engine, "engine"),
        ("DisableMediaPac", engine, "engine"),
        ("TunnelKind", engine, "engine"),
        ("FindProxyForURL", proxy, "pac"),
        ("ProxyEnable", proxy, "pac"),
        ("PacHttpPort", proxy, "pac"),
        ("http://127.0.0.1", proxy, "pac"),
        ("RebuildMediaTunnelAsync", mw, "main"),
        ("RebuildTelegramTunnelAsync", mw, "main"),
        ("_tunnelMedia", mw, "main"),
        ("_tunnelTg", mw, "main"),
    ):
        if must not in blob:
            fail(f"missing {must} in {label}")
        else:
            ok(f"{label}: {must}")
    if "file:///" in proxy and "AutoConfigURL" in proxy and "PacHttpPort" not in proxy:
        fail("PAC must not rely on file:// only")
    else:
        ok("PAC served over http://127.0.0.1")

    # PAC must not force ProxyEnable=1 (that couples Telegram Desktop into mixed proxy)
    enable_fn = proxy.find("public static void EnableMediaPac")
    disable_fn = proxy.find("public static void DisableMediaPac")
    if enable_fn < 0 or disable_fn < 0:
        fail("EnableMediaPac/DisableMediaPac missing")
    else:
        body = proxy[enable_fn:disable_fn]
        if 'SetValue("ProxyEnable", 1' in body or "ProxyEnable\", 1" in body:
            fail("EnableMediaPac must not set ProxyEnable=1 (breaks TG independence)")
        else:
            ok("PAC-only (no ProxyEnable=1)")
        if "no ProxyEnable" not in body and 'SetValue("ProxyEnable", 0' not in body:
            fail("EnableMediaPac should clear/disable ProxyEnable")
        else:
            ok("ProxyEnable forced off for media PAC")

    # Process independence: StopAsync must not KillCoreWorkers (sibling HY2)
    stop = engine.find("public Task StopAsync")
    if stop < 0:
        fail("TunnelEngine.StopAsync missing")
    else:
        stop_body = engine[stop : stop + 1200]
        if "KillCoreWorkers" in stop_body:
            fail("StopAsync must not KillCoreWorkers (kills sibling HY2)")
        else:
            ok("StopAsync is PID-scoped (no KillCoreWorkers)")

    # Must not call selective Google TUN path for media anymore as primary
    if "ApplySelectiveRouteAddress" in store and "MaterializeService" in store:
        # ensure MaterializeService body does not call ApplySelectiveRouteAddress
        start = store.find("public static string MaterializeService")
        end = store.find("public static string Materialize(", start + 1)
        body = store[start:end]
        if "ApplySelectiveRouteAddress" in body:
            fail("MaterializeService still uses ApplySelectiveRouteAddress (TUN catch risk)")
        else:
            ok("MaterializeService is proxy-path (no selective Google TUN)")
        if "AppendTelegramTunInbound" in body or "AppendTelegramCidrs" in body:
            fail("MaterializeService must not merge Telegram TUN into media process")
        else:
            ok("MaterializeService has no Telegram merge")

    if "await RebuildMediaDpiAsync" in mw:
        fail("MainWindow still calls RebuildMediaDpiAsync")
    else:
        ok("no Media DPI path in MainWindow")

    # Discord Soft = vanilla Flowseal 1.10.4 (no OnixBoost desync rewrites)
    winws = (ROOT / "Services" / "WinwsEngine.cs").read_text(encoding="utf-8")
    start = winws.find("public static List<string> SanitizeForDiscordStream")
    if start < 0:
        fail("SanitizeForDiscordStream missing")
    else:
        body = winws[start : start + 800]
        if "return args;" not in body:
            fail("SanitizeForDiscordStream must be identity (vanilla Flowseal)")
        else:
            ok("Discord Soft sanitize is identity (vanilla Flowseal)")
        if "ApplySimpleFakeAltTcp" in body or "SoftenDiscord" in body:
            fail("must not rewrite Flowseal TCP/UDP for Discord Soft")
        else:
            ok("no Soften/rewrite helpers on Discord Soft path")

    order = json.loads((ROOT / "dpi" / "args" / "flowseal_auto_order.json").read_text(encoding="utf-8"))
    if order.get("version") != "1.10.4":
        fail(f"flowseal_auto_order version={order.get('version')}, want 1.10.4")
    else:
        ok("Flowseal strategies version 1.10.4")
    if order.get("order", [None])[0] != "flowseal_alt9":
        fail("Discord Soft sweep must try ALT9 first (2026-11 DPI)")
    else:
        ok("sweep starts with ALT9")
    if order.get("profile") != "2026-11-alt9-first-noseqovl":
        fail(f"flowseal profile={order.get('profile')}, want 2026-11-alt9-first-noseqovl")
    else:
        ok("Flowseal profile forces Soft prefer reset")
    sf = (ROOT / "dpi" / "args" / "flowseal_simple_fake.txt").read_text(encoding="utf-8")
    for needle in ("filter-l7=discord,stun", "ipset-all", "list-general-user"):
        if needle not in sf:
            fail(f"flowseal_simple_fake.txt missing {needle}")
        else:
            ok(f"simple_fake has {needle}")

    # dpi/core JSON must not ship plaintext HY2 host/password (injected at runtime).
    if (SRC_CORE / "client-twitch.json").exists():
        fail("client-twitch.json is obsolete — remove it")
    else:
        ok("no obsolete client-twitch.json")
    for p in sorted(SRC_CORE.glob("client*.json")):
        raw = p.read_text(encoding="utf-8")
        data = json.loads(raw)
        if "111.88.82.71" in raw:
            fail(f"{p.name} still contains HY2 host IP")
            continue
        bad_pw = False
        for o in data.get("outbounds") or []:
            if isinstance(o, dict) and o.get("type") == "hysteria2" and (o.get("password") or "").strip():
                bad_pw = True
                break
        if bad_pw:
            fail(f"{p.name} still contains plaintext HY2 password")
        else:
            ok(f"{p.name}: no plaintext HY2 secrets")
    if 'o["password"] = Hy2Password' not in store:
        fail("PinTunHy2Outbound must inject Hy2Password at runtime")
    else:
        ok("runtime HY2 password pin present")

    if errors:
        print(f"\n{len(errors)} check(s) failed")
        return 1
    print("\nAll pre-ship checks passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
