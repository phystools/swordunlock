"""Read-only Windows HID & Watchman probe for Pimax Sword controller (VID 0x28DE, PID 0x2300).

Uses native Windows setupapi.dll + hid.dll + kernel32.dll via ctypes (no driver swap required):
1. Enumerates all HID interfaces (MI_00, MI_01, MI_02) for 28DE:2300.
2. Reads manufacturer/product/serial strings and HID capabilities.
3. Reads Watchman firmware/hardware info & dumps the onboard zlib-compressed Watchman JSON config
   via standard read-only feature reports (0x10 / 0x11, same as libsurvive / Monado / SteamVR).
4. Listens briefly to live HID input reports on all interfaces to map report IDs and byte layouts.
"""

from __future__ import annotations

import ctypes
import ctypes.wintypes as wt
import json
import struct
import time
import zlib
from pathlib import Path

ROOT = Path(__file__).resolve().parent
ROOT.mkdir(parents=True, exist_ok=True)

setupapi = ctypes.windll.setupapi
hid = ctypes.windll.hid
kernel32 = ctypes.windll.kernel32

DIGCF_PRESENT = 0x02
DIGCF_DEVICEINTERFACE = 0x10
GENERIC_READ = 0x80000000
GENERIC_WRITE = 0x40000000
FILE_SHARE_READ = 0x01
FILE_SHARE_WRITE = 0x02
OPEN_EXISTING = 3
FILE_FLAG_OVERLAPPED = 0x40000000
INVALID_HANDLE_VALUE = ctypes.c_void_p(-1).value


class GUID(ctypes.Structure):
    _fields_ = [
        ("Data1", wt.DWORD),
        ("Data2", wt.WORD),
        ("Data3", wt.WORD),
        ("Data4", wt.BYTE * 8),
    ]


class SP_DEVICE_INTERFACE_DATA(ctypes.Structure):
    _fields_ = [
        ("cbSize", wt.DWORD),
        ("InterfaceClassGuid", GUID),
        ("Flags", wt.DWORD),
        ("Reserved", ctypes.c_void_p),
    ]


class HIDD_ATTRIBUTES(ctypes.Structure):
    _fields_ = [
        ("Size", wt.ULONG),
        ("VendorID", wt.USHORT),
        ("ProductID", wt.USHORT),
        ("VersionNumber", wt.USHORT),
    ]


class HIDP_CAPS(ctypes.Structure):
    _fields_ = [
        ("Usage", wt.USHORT),
        ("UsagePage", wt.USHORT),
        ("InputReportByteLength", wt.USHORT),
        ("OutputReportByteLength", wt.USHORT),
        ("FeatureReportByteLength", wt.USHORT),
        ("Reserved", wt.USHORT * 17),
        ("NumberLinkCollectionNodes", wt.USHORT),
        ("NumberInputButtonCaps", wt.USHORT),
        ("NumberInputValueCaps", wt.USHORT),
        ("NumberInputDataIndices", wt.USHORT),
        ("NumberOutputButtonCaps", wt.USHORT),
        ("NumberOutputValueCaps", wt.USHORT),
        ("NumberOutputDataIndices", wt.USHORT),
        ("NumberFeatureButtonCaps", wt.USHORT),
        ("NumberFeatureValueCaps", wt.USHORT),
        ("NumberFeatureDataIndices", wt.USHORT),
    ]


class OVERLAPPED(ctypes.Structure):
    _fields_ = [
        ("Internal", ctypes.c_void_p),
        ("InternalHigh", ctypes.c_void_p),
        ("Offset", wt.DWORD),
        ("OffsetHigh", wt.DWORD),
        ("hEvent", wt.HANDLE),
    ]


setupapi.SetupDiGetClassDevsW.argtypes = [ctypes.POINTER(GUID), wt.LPCWSTR, wt.HWND, wt.DWORD]
setupapi.SetupDiGetClassDevsW.restype = ctypes.c_void_p
setupapi.SetupDiEnumDeviceInterfaces.argtypes = [
    ctypes.c_void_p,
    ctypes.c_void_p,
    ctypes.POINTER(GUID),
    wt.DWORD,
    ctypes.POINTER(SP_DEVICE_INTERFACE_DATA),
]
setupapi.SetupDiEnumDeviceInterfaces.restype = wt.BOOL
setupapi.SetupDiGetDeviceInterfaceDetailW.argtypes = [
    ctypes.c_void_p,
    ctypes.POINTER(SP_DEVICE_INTERFACE_DATA),
    ctypes.c_void_p,
    wt.DWORD,
    ctypes.POINTER(wt.DWORD),
    ctypes.c_void_p,
]
setupapi.SetupDiGetDeviceInterfaceDetailW.restype = wt.BOOL
setupapi.SetupDiDestroyDeviceInfoList.argtypes = [ctypes.c_void_p]
setupapi.SetupDiDestroyDeviceInfoList.restype = wt.BOOL

kernel32.CreateFileW.argtypes = [
    wt.LPCWSTR,
    wt.DWORD,
    wt.DWORD,
    ctypes.c_void_p,
    wt.DWORD,
    wt.DWORD,
    wt.HANDLE,
]
kernel32.CreateFileW.restype = wt.HANDLE
kernel32.CloseHandle.argtypes = [wt.HANDLE]
kernel32.ReadFile.argtypes = [
    wt.HANDLE,
    ctypes.c_void_p,
    wt.DWORD,
    ctypes.POINTER(wt.DWORD),
    ctypes.POINTER(OVERLAPPED),
]
kernel32.ReadFile.restype = wt.BOOL
kernel32.GetOverlappedResult.argtypes = [
    wt.HANDLE,
    ctypes.POINTER(OVERLAPPED),
    ctypes.POINTER(wt.DWORD),
    wt.BOOL,
]
kernel32.GetOverlappedResult.restype = wt.BOOL
kernel32.CancelIoEx.argtypes = [wt.HANDLE, ctypes.POINTER(OVERLAPPED)]
kernel32.CancelIoEx.restype = wt.BOOL
kernel32.CreateEventW.argtypes = [ctypes.c_void_p, wt.BOOL, wt.BOOL, wt.LPCWSTR]
kernel32.CreateEventW.restype = wt.HANDLE
kernel32.WaitForSingleObject.argtypes = [wt.HANDLE, wt.DWORD]
kernel32.WaitForSingleObject.restype = wt.DWORD

hid.HidD_GetHidGuid.argtypes = [ctypes.POINTER(GUID)]
hid.HidD_GetAttributes.argtypes = [wt.HANDLE, ctypes.POINTER(HIDD_ATTRIBUTES)]
hid.HidD_GetAttributes.restype = wt.BOOL
hid.HidD_GetManufacturerString.argtypes = [wt.HANDLE, ctypes.c_void_p, wt.ULONG]
hid.HidD_GetManufacturerString.restype = wt.BOOL
hid.HidD_GetProductString.argtypes = [wt.HANDLE, ctypes.c_void_p, wt.ULONG]
hid.HidD_GetProductString.restype = wt.BOOL
hid.HidD_GetSerialNumberString.argtypes = [wt.HANDLE, ctypes.c_void_p, wt.ULONG]
hid.HidD_GetSerialNumberString.restype = wt.BOOL
hid.HidD_GetPreparsedData.argtypes = [wt.HANDLE, ctypes.POINTER(ctypes.c_void_p)]
hid.HidD_GetPreparsedData.restype = wt.BOOL
hid.HidD_FreePreparsedData.argtypes = [ctypes.c_void_p]
hid.HidD_FreePreparsedData.restype = wt.BOOL
hid.HidP_GetCaps.argtypes = [ctypes.c_void_p, ctypes.POINTER(HIDP_CAPS)]
hid.HidP_GetCaps.restype = wt.LONG
hid.HidD_GetFeature.argtypes = [wt.HANDLE, ctypes.c_void_p, wt.ULONG]
hid.HidD_GetFeature.restype = wt.BOOL
hid.HidD_SetFeature.argtypes = [wt.HANDLE, ctypes.c_void_p, wt.ULONG]
hid.HidD_SetFeature.restype = wt.BOOL


def enum_hid_paths(vid: int = 0x28DE, pid: int = 0x2300) -> list[str]:
    guid = GUID()
    hid.HidD_GetHidGuid(ctypes.byref(guid))
    hinfo = setupapi.SetupDiGetClassDevsW(ctypes.byref(guid), None, None, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE)
    if hinfo == INVALID_HANDLE_VALUE:
        return []
    paths: list[str] = []
    try:
        idx = 0
        while True:
            did = SP_DEVICE_INTERFACE_DATA()
            did.cbSize = ctypes.sizeof(did)
            if not setupapi.SetupDiEnumDeviceInterfaces(hinfo, None, ctypes.byref(guid), idx, ctypes.byref(did)):
                break
            idx += 1
            req = wt.DWORD(0)
            setupapi.SetupDiGetDeviceInterfaceDetailW(hinfo, ctypes.byref(did), None, 0, ctypes.byref(req), None)
            if req.value == 0:
                continue
            buf = ctypes.create_string_buffer(req.value)
            # cbSize is 8 on 64-bit Windows for SP_DEVICE_INTERFACE_DETAIL_DATA_W
            struct.pack_into("<I", buf, 0, 8 if ctypes.sizeof(ctypes.c_void_p) == 8 else 6)
            if setupapi.SetupDiGetDeviceInterfaceDetailW(
                hinfo, ctypes.byref(did), buf, req.value, ctypes.byref(req), None
            ):
                path = ctypes.wstring_at(ctypes.addressof(buf) + 4)
                if f"vid_{vid:04x}&pid_{pid:04x}" in path.lower():
                    paths.append(path)
    finally:
        setupapi.SetupDiDestroyDeviceInfoList(hinfo)
    return sorted(paths)


def open_hid(path: str, overlapped: bool = False) -> int:
    flags = FILE_FLAG_OVERLAPPED if overlapped else 0
    h = kernel32.CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, None, OPEN_EXISTING, flags, None)
    if h == INVALID_HANDLE_VALUE:
        h = kernel32.CreateFileW(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, None, OPEN_EXISTING, flags, None)
    return h


def get_str(fn, h: int) -> str:
    buf = ctypes.create_unicode_buffer(256)
    return buf.value if fn(h, buf, ctypes.sizeof(buf)) else ""


def get_feature(h: int, report_id: int, size: int) -> bytes | None:
    buf = (ctypes.c_ubyte * size)()
    buf[0] = report_id
    if hid.HidD_GetFeature(h, buf, size):
        return bytes(buf)
    return None


def dump_watchman_config(h: int, feat_len: int) -> bytes | None:
    # Standard Watchman read-only config dump: GET feature 0x10 resets cursor, repeated GET 0x11 reads chunks
    r10 = get_feature(h, 0x10, feat_len)
    if r10 is None:
        return None
    out = bytearray()
    for _ in range(512):
        r11 = get_feature(h, 0x11, feat_len)
        if not r11:
            break
        n = r11[1]
        if n == 0:
            break
        out.extend(r11[2 : 2 + n])
    return bytes(out)


def read_input_samples(path: str, in_len: int, duration_s: float = 0.8) -> list[bytes]:
    if in_len == 0:
        return []
    h = open_hid(path, overlapped=True)
    if h == INVALID_HANDLE_VALUE:
        return []
    ev = kernel32.CreateEventW(None, True, False, None)
    samples: list[bytes] = []
    t_end = time.perf_counter() + duration_s
    try:
        while time.perf_counter() < t_end and len(samples) < 25:
            buf = (ctypes.c_ubyte * in_len)()
            ov = OVERLAPPED()
            ov.hEvent = ev
            nread = wt.DWORD(0)
            ok = kernel32.ReadFile(h, buf, in_len, ctypes.byref(nread), ctypes.byref(ov))
            if not ok:
                err = kernel32.GetLastError()
                if err == 997:  # ERROR_IO_PENDING
                    rem_ms = max(1, int((t_end - time.perf_counter()) * 1000))
                    w = kernel32.WaitForSingleObject(ev, min(rem_ms, 150))
                    if w == 0:
                        if kernel32.GetOverlappedResult(h, ctypes.byref(ov), ctypes.byref(nread), False):
                            samples.append(bytes(buf[: nread.value]))
                    else:
                        kernel32.CancelIoEx(h, ctypes.byref(ov))
                        kernel32.GetOverlappedResult(h, ctypes.byref(ov), ctypes.byref(nread), True)
                else:
                    break
            else:
                samples.append(bytes(buf[: nread.value]))
    finally:
        kernel32.CloseHandle(ev)
        kernel32.CloseHandle(h)
    return samples


def main() -> int:
    paths = enum_hid_paths(0x28DE, 0x2300)
    print(f"[*] Found {len(paths)} HID interfaces for 28DE:2300:")
    for i, p in enumerate(paths):
        print(f"\n=== Interface {i}: {p} ===")
        h = open_hid(p)
        if h == INVALID_HANDLE_VALUE:
            print("  [!] Failed to open handle")
            continue
        try:
            attr = HIDD_ATTRIBUTES()
            attr.Size = ctypes.sizeof(attr)
            hid.HidD_GetAttributes(h, ctypes.byref(attr))
            mfg = get_str(hid.HidD_GetManufacturerString, h)
            prod = get_str(hid.HidD_GetProductString, h)
            ser = get_str(hid.HidD_GetSerialNumberString, h)
            print(f"  VID=0x{attr.VendorID:04x} PID=0x{attr.ProductID:04x} Ver=0x{attr.VersionNumber:04x}")
            print(f"  Mfg={mfg!r}  Prod={prod!r}  Serial={ser!r}")

            pp = ctypes.c_void_p()
            caps = HIDP_CAPS()
            if hid.HidD_GetPreparsedData(h, ctypes.byref(pp)):
                hid.HidP_GetCaps(pp, ctypes.byref(caps))
                hid.HidD_FreePreparsedData(pp)
                print(
                    f"  UsagePage=0x{caps.UsagePage:04x} Usage=0x{caps.Usage:04x} "
                    f"InLen={caps.InputReportByteLength} OutLen={caps.OutputReportByteLength} FeatLen={caps.FeatureReportByteLength}"
                )

            if caps.FeatureReportByteLength > 0:
                # Probe standard Watchman read-only feature report IDs
                ok_ids = []
                for rid in [0x01, 0x04, 0x05, 0x06, 0x07, 0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F, 0x20, 0x21, 0x22, 0xFF]:
                    r = get_feature(h, rid, caps.FeatureReportByteLength)
                    if r is not None:
                        ok_ids.append((rid, r))
                print(f"  Readable Feature Report IDs ({len(ok_ids)}):")
                for rid, r in ok_ids:
                    trimmed = r.rstrip(b"\x00")
                    print(f"    0x{rid:02x} (len={len(r)}): {trimmed[:48].hex()}")

                # Try Watchman JSON config dump on this interface
                zraw = dump_watchman_config(h, caps.FeatureReportByteLength)
                if zraw and len(zraw) > 10:
                    print(f"  [+] Watchman compressed config dumped: {len(zraw)} bytes! head={zraw[:16].hex()}")
                    (ROOT / f"watchman_cfg_if{i}.zlib").write_bytes(zraw)
                    try:
                        jraw = zlib.decompress(zraw)
                        jtxt = jraw.decode("utf-8", errors="replace")
                        out_json = ROOT / f"watchman_cfg_if{i}.json"
                        try:
                            obj = json.loads(jtxt)
                            out_json.write_text(json.dumps(obj, indent=2), encoding="utf-8")
                            print(f"  [+] Decompressed JSON saved to {out_json} ({len(jtxt)} chars)")
                            print(f"      Top keys: {list(obj.keys())}")
                            for k in ("device_class", "device_serial_number", "manufacturer", "model_number", "revision", "hardware_revision", "mb_serial_number", "lighthouse_config", "trackpad", "capsense", "finger", "grip"):
                                if k in obj:
                                    print(f"      {k}: {obj[k]}")
                        except Exception:
                            out_json.write_text(jtxt, encoding="utf-8")
                            print(f"  [+] Decompressed raw text saved to {out_json} ({len(jtxt)} chars)")
                    except Exception as e:
                        print(f"  [!] zlib decompress failed: {e}")
        finally:
            kernel32.CloseHandle(h)

        # Sample live input reports
        samples = read_input_samples(p, caps.InputReportByteLength, duration_s=0.6)
        if samples:
            by_id: dict[int, list[bytes]] = {}
            for s in samples:
                by_id.setdefault(s[0], []).append(s)
            print(f"  Live Input Reports ({len(samples)} packets in 0.6s):")
            for rid, lst in sorted(by_id.items()):
                print(f"    ID=0x{rid:02x} (count={len(lst)}, len={len(lst[0])}): {lst[0][:40].hex()}")
        else:
            print("  Live Input Reports: none in 0.6s")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
