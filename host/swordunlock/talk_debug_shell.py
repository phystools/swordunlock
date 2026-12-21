"""Talk to Watchman v3's live MI_03 Debug Shell (Report ID 0x76 IN/OUT) on Pimax Sword."""

from __future__ import annotations

import ctypes
import ctypes.wintypes as wt
import time

from probe_sword import (
    FILE_FLAG_OVERLAPPED,
    FILE_SHARE_READ,
    FILE_SHARE_WRITE,
    GENERIC_READ,
    GENERIC_WRITE,
    INVALID_HANDLE_VALUE,
    OPEN_EXISTING,
    OVERLAPPED,
    enum_hid_paths,
    kernel32,
)

kernel32.WriteFile.argtypes = [
    wt.HANDLE,
    ctypes.c_void_p,
    wt.DWORD,
    ctypes.POINTER(wt.DWORD),
    ctypes.POINTER(OVERLAPPED),
]
kernel32.WriteFile.restype = wt.BOOL
kernel32.ReadFile.argtypes = [
    wt.HANDLE,
    ctypes.c_void_p,
    wt.DWORD,
    ctypes.POINTER(wt.DWORD),
    ctypes.POINTER(OVERLAPPED),
]
kernel32.ReadFile.restype = wt.BOOL
kernel32.CreateEventW.argtypes = [ctypes.c_void_p, wt.BOOL, wt.BOOL, wt.LPCWSTR]
kernel32.CreateEventW.restype = wt.HANDLE
kernel32.WaitForSingleObject.argtypes = [wt.HANDLE, wt.DWORD]
kernel32.WaitForSingleObject.restype = wt.DWORD
kernel32.GetOverlappedResult.argtypes = [
    wt.HANDLE,
    ctypes.POINTER(OVERLAPPED),
    ctypes.POINTER(wt.DWORD),
    wt.BOOL,
]
kernel32.GetOverlappedResult.restype = wt.BOOL
kernel32.CancelIoEx.argtypes = [wt.HANDLE, ctypes.POINTER(OVERLAPPED)]
kernel32.CancelIoEx.restype = wt.BOOL


def open_rw(path: str) -> int:
    h = kernel32.CreateFileW(
        path,
        GENERIC_READ | GENERIC_WRITE,
        FILE_SHARE_READ | FILE_SHARE_WRITE,
        None,
        OPEN_EXISTING,
        FILE_FLAG_OVERLAPPED,
        None,
    )
    if h == INVALID_HANDLE_VALUE:
        raise OSError(f"CreateFileW failed err={kernel32.GetLastError()}")
    return h


def write_report(h: int, pkt: bytes) -> tuple[bool, int]:
    buf = (ctypes.c_ubyte * 64)()
    for i, b in enumerate(pkt[:64]):
        buf[i] = b
    ev = kernel32.CreateEventW(None, True, False, None)
    ov = OVERLAPPED()
    ov.hEvent = ev
    written = wt.DWORD(0)
    ok = kernel32.WriteFile(h, buf, 64, ctypes.byref(written), ctypes.byref(ov))
    err = kernel32.GetLastError()
    if not ok and err == 997:  # ERROR_IO_PENDING
        w = kernel32.WaitForSingleObject(ev, 1000)
        if w == 0:
            ok = bool(kernel32.GetOverlappedResult(h, ctypes.byref(ov), ctypes.byref(written), False))
            err = 0 if ok else kernel32.GetLastError()
        else:
            kernel32.CancelIoEx(h, ctypes.byref(ov))
            kernel32.GetOverlappedResult(h, ctypes.byref(ov), ctypes.byref(written), True)
            ok, err = False, 1460
    kernel32.CloseHandle(ev)
    return bool(ok), err


def read_packets(h: int, duration: float = 0.5) -> list[bytes]:
    out: list[bytes] = []
    ev = kernel32.CreateEventW(None, True, False, None)
    t_end = time.perf_counter() + duration
    try:
        while time.perf_counter() < t_end:
            rem_ms = max(10, int((t_end - time.perf_counter()) * 1000))
            buf = (ctypes.c_ubyte * 64)()
            ov = OVERLAPPED()
            ov.hEvent = ev
            kernel32.ResetEvent(ev)
            got = wt.DWORD(0)
            ok = kernel32.ReadFile(h, buf, 64, ctypes.byref(got), ctypes.byref(ov))
            err = kernel32.GetLastError()
            if ok:
                out.append(bytes(buf[: got.value]))
            elif err == 997:
                w = kernel32.WaitForSingleObject(ev, min(rem_ms, 150))
                if w == 0:
                    if kernel32.GetOverlappedResult(h, ctypes.byref(ov), ctypes.byref(got), False) and got.value > 0:
                        out.append(bytes(buf[: got.value]))
                else:
                    kernel32.CancelIoEx(h, ctypes.byref(ov))
                    kernel32.GetOverlappedResult(h, ctypes.byref(ov), ctypes.byref(got), True)
            else:
                break
    finally:
        kernel32.CloseHandle(ev)
    return out


def decode_pkts(pkts: list[bytes]) -> str:
    parts = []
    for p in pkts:
        if len(p) >= 2 and p[0] == 0x76:
            # Check if length-prefixed [0x76, len, data...] or raw [0x76, data...]
            n = p[1]
            if 1 <= n <= 62 and all(b in (9, 10, 13, 8, 27) or 32 <= b < 127 for b in p[2 : 2 + n]):
                parts.append(p[2 : 2 + n].decode("ascii", "replace"))
            else:
                parts.append(p[1:].rstrip(b"\x00").decode("ascii", "replace"))
        else:
            parts.append(f"<raw:{p[:16].hex()}>")
    return "".join(parts)


def main() -> int:
    ps = enum_hid_paths(0x28DE, 0x2300)
    if len(ps) < 4:
        print(f"[!] Expected 4 HID paths, found {len(ps)}")
        return 1

    h3 = open_rw(ps[3])
    try:
        # 1) Drain any buffered output
        init = read_packets(h3, 0.25)
        if init:
            print(f"[*] Initial MI_03 pkts ({len(init)}): raw0={init[0][:24].hex()}")
            print(decode_pkts(init))

        # 2) Probe framing: first try length-prefixed [0x76, len, b"help\r\n"]
        msg = b"help\r\n"
        ok1, err1 = write_report(h3, bytes([0x76, len(msg)]) + msg)
        p1 = read_packets(h3, 0.5)
        print(f"[*] Test 1 (len-prefixed 'help\\r\\n'): write ok={ok1} err={err1}, rx={len(p1)} pkts")
        if p1:
            print(f"    raw0={p1[0][:28].hex()}")
            print(decode_pkts(p1))

        # 3) If no reply, try raw [0x76, b"help\r\n"]
        if not p1:
            ok2, err2 = write_report(h3, bytes([0x76]) + msg)
            p2 = read_packets(h3, 0.5)
            print(f"[*] Test 2 (raw 'help\\r\\n'): write ok={ok2} err={err2}, rx={len(p2)} pkts")
            if p2:
                print(f"    raw0={p2[0][:28].hex()}")
                print(decode_pkts(p2))

        # 4) If still no reply, try raw single CR [0x76, 1, 0x0d] and [0x76, 0x0d] and [0x76, 0x00, 0x01, ...]
        if not p1 and not (locals().get("p2")):
            for label, pkt in [
                ("len CR", bytes([0x76, 1, 0x0D])),
                ("raw CR", bytes([0x76, 0x0D])),
                ("raw 'info\\n'", bytes([0x76]) + b"info\n"),
                ("len 'info\\n'", bytes([0x76, 5]) + b"info\n"),
                ("cmd 0x00 len 0", bytes([0x76, 0x00, 0x00])),
            ]:
                ok, err = write_report(h3, pkt)
                rx = read_packets(h3, 0.35)
                print(f"[*] Probe {label}: write ok={ok} err={err}, rx={len(rx)} pkts")
                if rx:
                    print(f"    raw0={rx[0][:32].hex()}")
                    print(decode_pkts(rx))
    finally:
        kernel32.CloseHandle(h3)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
