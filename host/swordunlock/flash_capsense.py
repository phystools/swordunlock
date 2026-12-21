"""Pure-USB ATtiny1617 CAP1617v1 Atomic Flasher & Live 16-Channel Capacitive Finger Monitor.

Flashes firmware/attiny1617/attiny1617_capsense_64p.bin into ATtiny1617 application flash (0x0800..0x117F)
through nrfscan's atomic hardware-guarded STK500v1 bridge (sub=20, waddr >= 0x0400, 64/64B readback verify)
without opening the controller shell or touching the BOOTEND=8 factory bootloader (0x0000..0x07FF).

Usage:
  python host/swordunlock/flash_capsense.py              # Flash CAP1617v1, run diagnostics, stream live deltas
  python host/swordunlock/flash_capsense.py --no-flash   # Connect directly to already-flashed CAP1617v1
  python host/swordunlock/flash_capsense.py --mutual     # Also capture 15x15 mutual-capacitance matrix
  python host/swordunlock/flash_capsense.py --bootloader # Reboot CAP1617v1 cleanly back into factory STK500v1
  python host/swordunlock/flash_capsense.py --seconds 30 # Stream live grip bars for 30s
"""
from __future__ import annotations
import re
import struct
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
if str(HERE) not in sys.path:
    sys.path.insert(0, str(HERE))

from probe_sword import enum_hid_paths, kernel32
from talk_debug_shell import decode_pkts, open_rw, read_packets, write_report

APP_BIN = REPO / "firmware" / "attiny1617" / "attiny1617_capsense_64p.bin"
CH_NAMES = [
    "PA3(Y0)", "PA4(X0)", "PA5(X1)", "PA6(X2)", "PA7(X3)",
    "PB5(X12)", "PB4(X13)", "PB1(X4)", "PB0(X5)",
    "PC0(X6)", "PC1(X7)", "PC2(X8)", "PC3(X9)", "PC4(X10)", "PC5(X11)",
    "PB2(RC)",
]


def send_one(h3: int, cmd: str, wait: float = 0.14) -> str:
    read_packets(h3, 0.012)
    raw = (cmd + "\r").encode("ascii")
    write_report(h3, bytes([0x76, len(raw)]) + raw)
    time.sleep(wait)
    return decode_pkts(read_packets(h3, 0.12))


def rf_xfer(h3: int, sub: int, a1: int = 0, a2: int = 0, extra_wait: float = 0.04) -> bytes | None:
    send_one(h3, f"audio rf {sub} {a1} {a2}", 0.10 + extra_wait)
    for _ in range(3):
        out = send_one(h3, "audio rf 15 0 0", 0.14)
        m1 = re.search(r"rx\[0\.\.31\]:((?:\s+[0-9a-f]{2})+)", out)
        m2 = re.search(r"rx\[32\.\.63\]:((?:\s+[0-9a-f]{2})+)", out)
        if m1 and m2:
            raw = bytes.fromhex((m1.group(1) + m2.group(1)).replace(" ", ""))
            idx = raw.find(b"\xca\xfe")
            if idx != -1 and idx + 48 <= len(raw):
                b = raw[idx : idx + 48]
                if sub == 15 or b[2] == sub:
                    return b
        time.sleep(0.08)
    return None


def hw_uart_reliable(h3: int, tx: bytes) -> bytes:
    for i, val in enumerate(tx):
        for _ in range(3):
            b = rf_xfer(h3, 12, i, val, 0.0)
            if b and b[3] == i and b[4] == val and b[5] == 0xAA:
                break
    b = rf_xfer(h3, 13, len(tx) & 0x3F, 0, 0.05)
    return b[8 : 8 + min(b[5], 40)] if b else b""


def load_cap_byte(h3: int, idx: int, val: int) -> bool:
    for _ in range(4):
        b = rf_xfer(h3, 20, idx, val, 0.0)
        if b and b[2] == 20 and b[3] == idx and b[4] == val and b[5] == 0xAA:
            return True
    return False


def stk_prog_page64(h3: int, byte_addr: int, page: bytes) -> bool:
    assert byte_addr >= 0x0800 and (byte_addr % 64) == 0 and len(page) == 64
    waddr = byte_addr // 2
    lo, hi = waddr & 0xFF, (waddr >> 8) & 0xFF
    for i, v in enumerate(page):
        if not load_cap_byte(h3, i, v):
            return False
    if not (load_cap_byte(h3, 0xFE, lo) and load_cap_byte(h3, 0xFF, hi)):
        return False
    for attempt in range(3):
        b = rf_xfer(h3, 20, 0x80, 0, 0.08)
        if b and b[2] == 20 and b[4] == 0 and b[5] == 64:
            return True
        time.sleep(0.05)
    return False


def enter_bootloader(h3: int) -> bool:
    e = rf_xfer(h3, 2, 0, 0, 0.02)
    if e and e[12 + 24] > 10:
        print(f"ERROR: P0.24 is busy streaming (edges/6ms={e[12+24]}). Power-cycle battery once first!", flush=True)
        return False
    id_rx = hw_uart_reliable(h3, b"?")
    if b"CAP1617" in id_rx:
        print("  CAP1617v1 active -> holding P0.08 (PB3) LOW 120ms to enter factory STK500v1...", flush=True)
        rf_xfer(h3, 5, 8, 120, 0.16)
        time.sleep(0.08)
    else:
        rf_xfer(h3, 5, 8, 60, 0.10)
        time.sleep(0.05)
    rf_xfer(h3, 13, 0, 0, 0.03)
    for _ in range(4):
        if hw_uart_reliable(h3, b"\x50\x20") == b"\x14\x10\xa5":
            sig = hw_uart_reliable(h3, b"\x75\x20")
            print(f"  STK500v1 SYNC OK! Signature: {sig.hex(' ')}", flush=True)
            if sig == b"\x14\x1e\x94\x20\x10\xa5":
                return True
        hw_uart_reliable(h3, b"\x00")
    return False


def read_capsense_frame(h3: int) -> tuple[int, list[int]] | None:
    rx = hw_uart_reliable(h3, b"S")
    if len(rx) == 37 and rx[0] == 0xAA and rx[1] == 0x55 and rx[3] == 16:
        crc = 0
        for v in rx[:-1]:
            crc ^= v
        if crc == rx[-1]:
            return rx[2], list(struct.unpack_from("<16H", rx, 4))
    return None


def main() -> int:
    no_flash = "--no-flash" in sys.argv
    do_mutual = "--mutual" in sys.argv
    go_boot = "--bootloader" in sys.argv
    stream_sec = 15.0
    if "--seconds" in sys.argv:
        i = sys.argv.index("--seconds")
        if i + 1 < len(sys.argv):
            stream_sec = float(sys.argv[i + 1])

    app = enum_hid_paths(0x28DE, 0x2300)
    if len(app) < 4:
        print(f"ERROR: Expected 4 HID interfaces (Debug Config) on 28DE:2300, found {len(app)}.", flush=True)
        return 1
    h3 = open_rw(app[3])
    try:
        send_one(h3, "", 0.12)
        print(send_one(h3, "info", 0.25).strip(), flush=True)
        if go_boot:
            return 0 if enter_bootloader(h3) else 1

        if not no_flash:
            if not APP_BIN.exists():
                print(f"ERROR: {APP_BIN} not found. Run: python firmware/attiny1617/build_attiny_capsense.py", flush=True)
                return 1
            img = APP_BIN.read_bytes()
            if not enter_bootloader(h3):
                return 1
            n_pages = len(img) // 64
            t0 = time.monotonic()
            for pg in range(n_pages):
                addr = 0x0800 + pg * 64
                if not stk_prog_page64(h3, addr, img[pg * 64 : (pg + 1) * 64]):
                    print(f"ABORT: Page {pg} @0x{addr:04x} failed!", flush=True)
                    return 1
                if (pg + 1) % 8 == 0 or pg == n_pages - 1:
                    print(f"  Verified {pg+1}/{n_pages} pages (0x{addr+64:04x}, 64/64 bit-exact)...", flush=True)
            print(f"Flashed {len(img)} B in {time.monotonic()-t0:.2f}s! Exiting bootloader...", flush=True)
            hw_uart_reliable(h3, b"\x51\x20")
            time.sleep(0.15)

        id_rx = b""
        for _ in range(4):
            id_rx = hw_uart_reliable(h3, b"?")
            if b"CAP1617" in id_rx:
                break
            time.sleep(0.08)
        print(f"Ping '?' -> {id_rx!r}", flush=True)
        if b"CAP1617" not in id_rx:
            return 1

        print("\n=== Per-Electrode Hardware CVD Diagnostics ===", flush=True)
        for ch in range(15):
            rx = hw_uart_reliable(h3, bytes([ord("D"), ch]))
            if len(rx) == 14 and rx[0] == 0xAA and rx[1] == 0x57:
                va, vb, vdc = struct.unpack_from("<3H", rx, 4)
                c_est = 10.0 * vb / max(1023 - vb, 1)
                print(f"  CH{ch:2d} {CH_NAMES[ch]:8s}: vA={va:4d} vB={vb:4d} vDC={vdc:4d} diff={vb-va:+5d} (~{c_est:5.1f} pF)", flush=True)

        if do_mutual:
            print("\n=== 15x15 Mutual-Capacitance Matrix ===", flush=True)
            for tx in range(15):
                rx = hw_uart_reliable(h3, bytes([ord("M"), tx]))
                if len(rx) == 35 and rx[0] == 0xAA and rx[1] == 0x56:
                    vals = struct.unpack_from("<15H", rx, 4)
                    print(f"  TX{tx:2d}: " + " ".join(f"{v:5d}" for v in vals), flush=True)

        bases = []
        for _ in range(5):
            fr = read_capsense_frame(h3)
            if fr:
                bases.append(fr[1])
            time.sleep(0.03)
        if not bases:
            return 1
        base = [sum(b[i] for b in bases) / len(bases) for i in range(16)]
        t_end = time.monotonic() + stream_sec
        n_ok = 0
        while time.monotonic() < t_end:
            fr = read_capsense_frame(h3)
            if fr:
                seq, vals = fr
                n_ok += 1
                line = " ".join(f"{i:02d}:{vals[i]-base[i]:+5.0f}" for i in range(16))
                print(f"  [{n_ok:3d} seq={seq:3d}] {line}", flush=True)
            time.sleep(0.04)
    finally:
        kernel32.CloseHandle(h3)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
