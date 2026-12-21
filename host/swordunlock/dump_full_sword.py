"""Cleanly dump full Watchman JSON config, all MI_00 feature reports, and probe MI_02 Controller HID on Pimax Sword (28DE:2300)."""

from __future__ import annotations

import ctypes
import json
import struct
import time
import zlib

from probe_sword import (
    INVALID_HANDLE_VALUE,
    ROOT,
    enum_hid_paths,
    get_feature,
    hid,
    kernel32,
    open_hid,
)


def get_feature_retry(h: int, rid: int, size: int = 64, retries: int = 5) -> bytes | None:
    for _ in range(retries):
        r = get_feature(h, rid, size)
        if r is not None:
            return r
        time.sleep(0.01)
    return None


def set_feature(h: int, data: bytes, size: int = 65) -> bool:
    buf = (ctypes.c_ubyte * size)()
    for i, b in enumerate(data[:size]):
        buf[i] = b
    return bool(hid.HidD_SetFeature(h, buf, size))


def main() -> int:
    paths = enum_hid_paths(0x28DE, 0x2300)
    if len(paths) < 3:
        print(f"[!] Expected 3 HID interfaces, got {len(paths)}")
        return 1

    # --- 1) Interface 0 (IMU / Watchman core) ---
    print("=== MI_00 (IMU / Watchman Core) ===")
    h0 = open_hid(paths[0])
    try:
        # Read all non-config feature reports first
        for rid in [0x01, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x12, 0x13]:
            r = get_feature_retry(h0, rid, 64, retries=3)
            if r is not None:
                trimmed = r.rstrip(b"\x00")
                ascii_s = "".join(chr(c) if 32 <= c < 127 else "." for c in trimmed)
                print(f"  Feat 0x{rid:02x}: {trimmed.hex()}  | {ascii_s}")
            else:
                print(f"  Feat 0x{rid:02x}: <err {kernel32.GetLastError()}>")
            time.sleep(0.01)

        # Dump Watchman zlib-compressed JSON config: 0x10 resets cursor, 0x11 reads 62-byte chunks
        print("\n[*] Dumping Watchman JSON config via 0x10 -> 0x11...")
        r10 = get_feature_retry(h0, 0x10, 64, retries=5)
        print(f"  0x10 reset -> {r10[:12].hex() if r10 else None}")
        time.sleep(0.015)

        out = bytearray()
        for step in range(512):
            r11 = get_feature_retry(h0, 0x11, 64, retries=5)
            if r11 is None:
                print(f"  [!] 0x11 failed at step {step}, err={kernel32.GetLastError()}")
                break
            if r11[0] != 0x11:
                print(f"  [!] Unexpected report ID 0x{r11[0]:02x} at step {step}: {r11[:16].hex()}")
                # Sometimes first response is still 0x10; retry once
                if step == 0:
                    time.sleep(0.01)
                    continue
                break
            n = r11[1]
            if n == 0:
                print(f"  [+] Reached EOF at step {step} ({len(out)} bytes total)")
                break
            out.extend(r11[2 : 2 + n])
            time.sleep(0.005)

        if out:
            (ROOT / "sword_config.zlib").write_bytes(bytes(out))
            print(f"  [+] Raw zlib config: {len(out)} bytes, head={out[:16].hex()}")
            jraw = zlib.decompress(bytes(out))
            jtxt = jraw.decode("utf-8", errors="replace")
            obj = json.loads(jtxt)
            cfg_path = ROOT / "sword_config.json"
            cfg_path.write_text(json.dumps(obj, indent=2), encoding="utf-8")
            print(f"  [+++] Decompressed JSON ({len(jtxt)} chars) saved to {cfg_path}")
            print("  --- Summary of sword_config.json ---")
            for k, v in obj.items():
                if isinstance(v, (str, int, float, bool)) or v is None:
                    print(f"    {k}: {v!r}")
                elif isinstance(v, dict):
                    print(f"    {k}: dict keys={list(v.keys())}")
                elif isinstance(v, list):
                    print(f"    {k}: list len={len(v)}")
    finally:
        kernel32.CloseHandle(h0)

    # --- 2) Interface 2 (Controller / VSC / Watchman Input) ---
    print("\n=== MI_02 (Controller) ===")
    h2 = open_hid(paths[2])
    try:
        # Read current feature buffer without writing first
        r0 = get_feature_retry(h2, 0x00, 65, retries=2)
        print(f"  Initial GetFeature(0x00): {r0.rstrip(b'\\x00').hex() if r0 else None}")

        # Standard Valve VSC / Steam Controller read-only queries:
        # 0x83 = ID_GET_ATTRIBUTES_VALUES (len 0)
        # 0x89 = ID_GET_SETTINGS_VALUES (len 0)
        # 0xAE = ID_GET_STRING_ATTRIBUTE (len 1, attr_id)
        for name, cmd in [
            ("GET_ATTRIBUTES (0x83)", bytes([0x00, 0x83, 0x00])),
            ("GET_SETTINGS (0x89)", bytes([0x00, 0x89, 0x00])),
            ("GET_STR_ATTR_0 (0xAE,0)", bytes([0x00, 0xAE, 0x01, 0x00])),
            ("GET_STR_ATTR_1 (0xAE,1)", bytes([0x00, 0xAE, 0x01, 0x01])),
            ("GET_STR_ATTR_2 (0xAE,2)", bytes([0x00, 0xAE, 0x01, 0x02])),
            ("GET_CHIPID (0xBA)", bytes([0x00, 0xBA, 0x00])),
        ]:
            ok = set_feature(h2, cmd, 65)
            time.sleep(0.015)
            rep = get_feature_retry(h2, 0x00, 65, retries=3)
            if rep:
                t = rep.rstrip(b"\x00")
                asc = "".join(chr(c) if 32 <= c < 127 else "." for c in t)
                print(f"  {name:26s} set={ok} -> {t[:48].hex()}  | {asc[:48]}")
            else:
                print(f"  {name:26s} set={ok} -> None (err={kernel32.GetLastError()})")
    finally:
        kernel32.CloseHandle(h2)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
