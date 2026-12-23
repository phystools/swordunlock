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
    "PA3(NC)", "PA4(Idx/Trig)", "PA5(Trace)", "PA6(Trace)", "PA7(MenuCap)",
    "PB5(Pinky)", "PB4(Mid/Grip)", "PB1(SysCap)", "PB0(Pinky)",
    "PC0(Ring1)", "PC1(Ring2)", "PC2(Ring3)", "PC3(Ring4)", "PC4(Ring5)", "PC5(PnkEdge)",
    "PB2(NC)",
]


_RE_REPEATABLE = re.compile(r"^(?:info|audio|audio info|audio [fgp]|audio rf (?:2|15) 0 0|audio rf 12 .*|audio rf 13 1 0)$")


def _line_length(echoed: str) -> int:
    """Count printable characters currently on Watchman's active CLI line."""
    nl = echoed.rfind("\n")
    s = echoed[nl + 1 :]
    if nl >= 0:
        if not s.startswith("#"):
            return 0
        s = s[1:].lstrip(" ")
    return sum(1 for c in s if ord(c) >= 32)


def _is_single_chunk_garbled(cmd: str, text: str) -> bool:
    """Detect Watchman USB RX stale-byte echo garbles (e.g. `ekaudio g` -> `Unknown Command`)."""
    if not cmd or not text:
        return False
    m_nl = re.search(r"[\r\n]", text)
    if not m_nl:
        return False
    first = text[: m_nl.start()].lstrip("# \t")
    if not first or first == cmd or first.lower().startswith("unknown "):
        return False
    return ("Unknown Command" in text) or ("Unknown capscan cmd:" in text)


def _gap_read(h3: int, gap_s: float = 0.032) -> str:
    """Spend the full 32 ms inter-chunk gap listening for Watchman's character echo."""
    end = time.perf_counter() + gap_s
    chunks: list[bytes] = []
    while True:
        left = end - time.perf_counter()
        if left <= 0.0:
            break
        if left > 0.004:
            pkts = read_packets(h3, left - 0.002)
            if pkts:
                chunks.extend(pkts)
        else:
            time.sleep(left)
    pkts = read_packets(h3, 0.0)
    if pkts:
        chunks.extend(pkts)
    return decode_pkts(chunks)


def _read_reply(h3: int, timeout_s: float, initial_sleep_s: float = 0.0) -> str:
    deadline = time.monotonic() + timeout_s
    chunks: list[bytes] = []
    if initial_sleep_s > 0.0:
        time.sleep(initial_sleep_s)
    while time.monotonic() < deadline:
        pkts = read_packets(h3, 0.015)
        if pkts:
            chunks.extend(pkts)
            txt = decode_pkts(chunks)
            if txt.rstrip().endswith("#"):
                return txt
    return decode_pkts(chunks)


def _discard_line(h3: int, echoed: str) -> None:
    """Erase a garbled line before CR without ever backspacing past 4 chars on an empty line."""
    left = min(_line_length(echoed) - 4, 64)
    while left > 0:
        n = min(left, 8)
        write_report(h3, bytes([0x76, n]) + (b"\x08" * n))
        _gap_read(h3, 0.032)
        left -= n
    write_report(h3, b"\x76\x01\r")
    _read_reply(h3, 0.20)


def send_one(h3: int, cmd: str, wait: float = 0.14) -> str:
    """Send an MI_03 CLI command with 8 B / 32 ms chunking and full echo verification before CR."""
    raw = (cmd + "\r").encode("ascii")
    repeat = bool(_RE_REPEATABLE.match(cmd))
    for attempt in range(5):
        read_packets(h3, 0.006)
        echoes = False
        bad = False
        i = 0
        line_parts: list[str] = []
        # Reads send CR with their final <=8 B piece; state-changing commands verify EVERY char before sending CR!
        while not bad:
            n = min(8, len(cmd) - i)
            if n <= 0:
                break
            if not (i + 8 < len(raw) or (not repeat and (echoes or i == 0))):
                break
            piece = raw[i : i + n]
            write_report(h3, bytes([0x76, n]) + piece)
            got = _gap_read(h3, 0.032)
            line_parts.append(got)
            if got:
                echoes = True
            if echoes and got != cmd[i : i + n]:
                bad = True
                break
            i += n
        if bad:
            _discard_line(h3, "".join(line_parts))
            if attempt < 4:
                continue
            return ""
        tail = raw[i:]
        write_report(h3, bytes([0x76, len(tail)]) + tail)
        txt = _read_reply(h3, max(wait + 0.12, 0.18), min(wait, 0.032) if wait > 0.028 else 0.0)
        if attempt < 4 and repeat:
            if (echoes and not txt.startswith(cmd[i:])) or (not echoes and _is_single_chunk_garbled(cmd, txt)):
                continue
        return txt
    return ""


def _extract_cafe_mbox(out: str) -> tuple[bytes | None, int, int]:
    m_mb = re.search(r"mbox=(\d+)->(\d+)", out)
    mb0 = int(m_mb.group(1)) if m_mb else -1
    mb1 = int(m_mb.group(2)) if m_mb else -1
    m1 = re.search(r"rx\[0\.\.31\]:((?:\s+[0-9a-f]{2})+)", out)
    m2 = re.search(r"rx\[32\.\.63\]:((?:\s+[0-9a-f]{2})+)", out)
    if m1 and m2:
        raw = bytes.fromhex((m1.group(1) + m2.group(1)).replace(" ", ""))
        idx = raw.find(b"\xca\xfe")
        if idx != -1 and idx + 48 <= len(raw):
            return raw[idx : idx + 48], mb0, mb1
    return None, mb0, mb1


def _extract_cafe(out: str) -> bytes | None:
    b, _, _ = _extract_cafe_mbox(out)
    return b


def rf_xfer(h3: int, sub: int, a1: int = 0, a2: int = 0, extra_wait: float = 0.04) -> bytes | None:
    out0 = send_one(h3, f"audio rf {sub} {a1} {a2}", 0.035 + extra_wait)
    if not out0 or "Unknown Command" in out0 or "Unknown capscan cmd:" in out0:
        return None
    b0, mb0, mb1 = _extract_cafe_mbox(out0)
    fresh = (mb0 < 0) or (mb1 > mb0)
    if b0 and (sub == 15 or (fresh and b0[2] == sub and (sub not in (12, 20) or (b0[3] == a1 and (a1 >= 0x80 or b0[4] == a2))))):
        return b0
    target_mb = mb0 if mb0 >= 0 else -1
    for _ in range(5):
        out = send_one(h3, "audio rf 15 0 0", 0.045 + extra_wait)
        b, _, mb_now = _extract_cafe_mbox(out)
        fresh = (target_mb < 0) or (mb_now > target_mb)
        if b and (sub == 15 or (fresh and b[2] == sub and (sub not in (12, 20) or (b[3] == a1 and (a1 >= 0x80 or b[4] == a2))))):
            return b
        time.sleep(0.03)
    return None


def hw_uart_reliable(h3: int, tx: bytes) -> bytes:
    for i, val in enumerate(tx):
        ok = False
        for _ in range(3):
            b = rf_xfer(h3, 12, i, val, 0.0)
            if b and b[3] == i and b[4] == val and b[5] == 0xAA:
                ok = True
                break
        if not ok:
            return b""
    b = rf_xfer(h3, 13, len(tx) & 0x3F, 0, 0.05)
    return b[8 : 8 + min(b[5], 40)] if b else b""


def load_cap_byte(h3: int, idx: int, val: int) -> bool:
    for _ in range(4):
        b = rf_xfer(h3, 20, idx, val, 0.0)
        if b and b[2] == 20 and b[3] == idx and b[4] == val and b[5] == 0xAA:
            return True
    return False


def read_flash_page64(h3: int, byte_addr: int) -> bytes | None:
    """Host-verified 64-byte readback via two fresh sub=20 a1=0x81 transfers (mbox-guarded)."""
    out_bytes = bytearray()
    for half in (0, 32):
        wa = (byte_addr + half) // 2
        if not (load_cap_byte(h3, 0xFE, wa & 0xFF) and load_cap_byte(h3, 0xFF, wa >> 8)):
            return None
        got_half: bytes | None = None
        for _ in range(3):
            out0 = send_one(h3, "audio rf 20 129 0", 0.04)
            b, mb0, mb1 = _extract_cafe_mbox(out0)
            if not (b and mb1 > mb0 and b[2] == 20 and b[3] == 0x81):
                time.sleep(0.05)
                for _ in range(5):
                    out = send_one(h3, "audio rf 15 0 0", 0.04)
                    b, _, mb_now = _extract_cafe_mbox(out)
                    if b and (mb0 < 0 or mb_now > mb0) and b[2] == 20 and b[3] == 0x81:
                        break
                    time.sleep(0.03)
            if b and b[2] == 20 and b[3] == 0x81 and b[4] == 0 and b[5] == 32:
                got_half = b[8:40]
                break
            hw_uart_reliable(h3, b"\x20")
            hw_uart_reliable(h3, b"\x50\x20")
        if got_half is None:
            return None
        out_bytes.extend(got_half)
    return bytes(out_bytes)


def stk_prog_page64(h3: int, byte_addr: int, page: bytes) -> bool:
    assert byte_addr >= 0x0800 and (byte_addr % 64) == 0 and len(page) == 64
    waddr = byte_addr // 2
    lo, hi = waddr & 0xFF, (waddr >> 8) & 0xFF
    dirty_indices = list(range(64))
    for attempt in range(8):
        for i in dirty_indices:
            if not load_cap_byte(h3, i, page[i]):
                print(f"    [load_cap_byte failed at idx={i}]", flush=True)
                return False
        if not (load_cap_byte(h3, 0xFE, lo) and load_cap_byte(h3, 0xFF, hi)):
            print(f"    [load waddr failed 0x{waddr:04x}]", flush=True)
            return False
        out0 = send_one(h3, "audio rf 20 128 0", 0.04)
        b, mb0, mb1 = _extract_cafe_mbox(out0)
        if not (b and mb1 > mb0 and b[2] == 20 and b[3] == 0x80):
            time.sleep(0.11)
            for _ in range(5):
                out = send_one(h3, "audio rf 15 0 0", 0.04)
                b, _, mb_now = _extract_cafe_mbox(out)
                if b and (mb0 < 0 or mb_now > mb0) and b[2] == 20 and b[3] == 0x80:
                    break
                time.sleep(0.05)
        if b and b[2] == 20 and b[3] == 0x80 and b[4] == 0 and b[5] == 64:
            # STRICT HOST-SIDE VERIFY: read back all 64 bytes directly to host and compare to page!
            rb = read_flash_page64(h3, byte_addr)
            if rb == page:
                return True
            if rb is not None:
                dirty_indices = [i for i in range(64) if rb[i] != page[i]]
                diffs = [(i, page[i], rb[i]) for i in dirty_indices]
                print(f"    [host verify mismatch @0x{byte_addr:04x} attempt {attempt+1}]: {diffs[:4]} (patching {len(dirty_indices)}B)", flush=True)
            else:
                dirty_indices = list(range(64))
                print(f"    [host verify read_err @0x{byte_addr:04x} attempt {attempt+1}]", flush=True)
        else:
            st = b[4] if b else -1
            mt = b[5] if b else -1
            print(
                f"    [attempt {attempt+1} @0x{byte_addr:04x}] status={st} matched={mt} rx={b[8:20].hex(' ') if b else None}",
                flush=True,
            )
            # Re-sync STK500v1 cleanly and keep existing CAP_SRAM bytes (just re-send waddr + 0x80!)
            dirty_indices = []
            for _ in range(3):
                hw_uart_reliable(h3, b"\x20")
                if hw_uart_reliable(h3, b"\x50\x20") == b"\x14\x10\xa5":
                    break
        time.sleep(0.08)
    return False


def enter_bootloader(h3: int) -> bool:
    e = rf_xfer(h3, 2, 0, 0, 0.02)
    if e and e[12 + 24] > 10:
        print(f"ERROR: P0.24 is busy streaming (edges/6ms={e[12+24]}). Power-cycle battery once first!", flush=True)
        return False
    # First check if already in factory STK500v1 (50 20 is ignored cleanly by CAP1617v1!)
    for _ in range(2):
        r = hw_uart_reliable(h3, b"\x50\x20")
        if r == b"\x14\x10\xa5":
            sig = hw_uart_reliable(h3, b"\x75\x20")
            print(f"  STK500v1 SYNC OK (already in bootloader)! Signature: {sig.hex(' ')}", flush=True)
            if sig == b"\x14\x1e\x94\x20\x10\xa5":
                return True
    print("  Holding P0.08 (PB3) LOW 200ms to enter factory STK500v1...", flush=True)
    rf_xfer(h3, 5, 8, 200, 0.24)
    time.sleep(0.08)
    rf_xfer(h3, 13, 0, 0, 0.03)
    for _ in range(4):
        r = hw_uart_reliable(h3, b"\x50\x20")
        if r == b"\x14\x10\xa5":
            sig = hw_uart_reliable(h3, b"\x75\x20")
            print(f"  STK500v1 SYNC OK! Signature: {sig.hex(' ')}", flush=True)
            if sig == b"\x14\x1e\x94\x20\x10\xa5":
                return True
        hw_uart_reliable(h3, b"\x20")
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
            reprogrammed = 0
            # Program in reverse order (N-1 down to 0, writing Page 0 @ 0x0800 last) so an interrupted
            # flash on a blank chip never leaves a half-flashed entry vector at 0x0800.
            for step, pg in enumerate(range(n_pages - 1, -1, -1), start=1):
                addr = 0x0800 + pg * 64
                want = img[pg * 64 : (pg + 1) * 64]
                existing = read_flash_page64(h3, addr)
                if existing == want:
                    print(
                        f"  [{step:2d}/{n_pages}] Page {pg+1:2d} (0x{addr:04x}..0x{addr+63:04x}) already exact (64/64 host-verified, {time.monotonic()-t0:.1f}s)",
                        flush=True,
                    )
                    continue
                if not stk_prog_page64(h3, addr, want):
                    print(f"ABORT: Page {pg} @0x{addr:04x} failed!", flush=True)
                    return 1
                reprogrammed += 1
                print(
                    f"  [{step:2d}/{n_pages}] Flashed  Page {pg+1:2d} (0x{addr:04x}..0x{addr+63:04x}, 64/64 host-verified, {time.monotonic()-t0:.1f}s)",
                    flush=True,
                )
            print(f"All {len(img)} B ({reprogrammed} updated) host-verified in {time.monotonic()-t0:.2f}s! Exiting bootloader...", flush=True)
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
