"""Enter Watchman v3 official volatile USB Debug Config via MI_00 SetFeature(0x12, [0x01])
and query the built-in Watchman diagnostic CLI (MI_00 Feature 0x21) + enumerate the 4th 'Debug' HID interface.

Strictly RAM-only (does NOT write SPI flash); automatically restores Default Config via SetFeature(0x12, [0x00]) if --restore is passed.
"""

from __future__ import annotations

import sys
import time
import usb.core
import libusb_package

from probe_sword import enum_hid_paths, get_feature, kernel32, open_hid
from dump_full_sword import set_feature


def list_valve_usb() -> list[tuple[str, str, int, int, int]]:
    be = libusb_package.get_libusb1_backend()
    out = []
    for d in usb.core.find(find_all=True, backend=be):
        if d.idVendor == 0x28DE:
            n_if = 0
            for cfg in d:
                n_if = cfg.bNumInterfaces
            out.append((f"{d.idVendor:04x}", f"{d.idProduct:04x}", d.bus, d.address, n_if))
    return out


def dump_usb_detail() -> None:
    be = libusb_package.get_libusb1_backend()
    for d in usb.core.find(find_all=True, backend=be):
        if d.idVendor == 0x28DE:
            print(f"  USB {d.idVendor:04x}:{d.idProduct:04x} bus={d.bus} addr={d.address}")
            for cfg in d:
                print(f"    Config val={cfg.bConfigurationValue} iConfig={cfg.iConfiguration} numIF={cfg.bNumInterfaces}")
                for intf in cfg:
                    eps = [f"0x{e.bEndpointAddress:02x}({e.wMaxPacketSize}B)" for e in intf]
                    print(f"      IF {intf.bInterfaceNumber}: iIF={intf.iInterface} EPs={eps}")


def drain_debug_log(h0: int, max_reads: int = 24) -> str:
    chunks: list[str] = []
    for _ in range(max_reads):
        r = get_feature(h0, 0x21, 64)
        if not r or r[0] != 0x21:
            time.sleep(0.015)
            r = get_feature(h0, 0x21, 64)
        if not r or r[0] != 0x21:
            break
        # Check payload bytes (1..63); some builds put len in r[1], others null-terminated ASCII in r[1:]
        raw = r[1:]
        if not any(raw):
            break
        # Heuristic: if r[1] <= 62 and r[2:2+r[1]] is printable ASCII, strip length prefix
        if 1 <= r[1] <= 62 and all(b in (9, 10, 13) or 32 <= b < 127 for b in r[2 : 2 + r[1]]):
            txt = r[2 : 2 + r[1]].decode("ascii", "replace")
        else:
            txt = raw.split(b"\x00", 1)[0].decode("ascii", "replace")
        if not txt:
            break
        chunks.append(txt)
        time.sleep(0.01)
    return "".join(chunks)


def run_cli_cmd(h0: int, cmd: str) -> str:
    # Watchman Feature 0x21 SET: [0x21, ascii_cmd..., 0x00] (or [0x21, len, ascii_cmd...])
    payload = cmd.encode("ascii") + b"\r\n"
    pkt = bytes([0x21]) + payload[:62]
    ok = set_feature(h0, pkt, 64)
    time.sleep(0.08)
    out = drain_debug_log(h0, 32)
    if not out:
        # Retry with length-prefixed framing [0x21, len, cmd...]
        pkt2 = bytes([0x21, len(payload)]) + payload[:61]
        ok2 = set_feature(h0, pkt2, 64)
        time.sleep(0.08)
        out = drain_debug_log(h0, 32)
        return f"(raw_ok={ok}, len_ok={ok2}) {out}"
    return out


def main() -> int:
    restore_only = "--restore" in sys.argv
    print(f"[*] Initial Valve USB: {list_valve_usb()}")
    paths = enum_hid_paths(0x28DE, 0x2300)
    if not paths:
        print("[!] Pimax Sword (28DE:2300) is not currently connected via USB.")
        return 1

    h0 = open_hid(paths[0])
    try:
        r12_before = get_feature(h0, 0x12, 64)
        time.sleep(0.02)
        r12_before = get_feature(h0, 0x12, 64)
        print(f"[*] Before: MI_00 0x12 = {r12_before[:4].hex() if r12_before else None}")

        target_val = 0x00 if restore_only else 0x01
        ok = set_feature(h0, bytes([0x12, target_val]), 64)
        err = kernel32.GetLastError()
        print(f"[*] Sent SetFeature(MI_00, 12 {target_val:02x}) -> ok={ok} err={err}")
    finally:
        kernel32.CloseHandle(h0)

    print("[*] Waiting 2.5s for USB re-enumeration...")
    time.sleep(2.5)
    print(f"[*] After USB: {list_valve_usb()}")
    dump_usb_detail()

    paths2 = enum_hid_paths(0x28DE, 0x2300)
    print(f"[*] HID interfaces now ({len(paths2)}):")
    for i, p in enumerate(paths2):
        print(f"    [{i}] {p}")

    if restore_only or not paths2:
        return 0

    h0b = open_hid(paths2[0])
    try:
        r12_after = get_feature(h0b, 0x12, 64)
        time.sleep(0.02)
        r12_after = get_feature(h0b, 0x12, 64)
        print(f"[*] After: MI_00 0x12 = {r12_after[:4].hex() if r12_after else None}")

        print("\n[*] Draining initial debug log (MI_00 Feature 0x21)...")
        init_log = drain_debug_log(h0b, 20)
        print(init_log if init_log else "  <empty or 0x21 not in MI_00 HID descriptor>")

        for cmd in ("help", "info", "config", "tasks", "fpga", "spi", "vrc", "battery"):
            print(f"\n--- CLI: {cmd} ---")
            res = run_cli_cmd(h0b, cmd)
            print(res if res else "  <no output>")
    finally:
        kernel32.CloseHandle(h0b)

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
