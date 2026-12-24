"""Portable clean-room builder for capscan (ATSAMG55J19 120 MHz CLI & SPI3 radio bridge extension).
Extracts the base Watchman v3 application from your local SteamVR installation at build time.
"""
from __future__ import annotations
import os
import shutil
import struct
import subprocess
import zlib
from pathlib import Path

HERE = Path(__file__).resolve().parent
BASE_ADDR = 0x00412000
HOOK_ADDR = 0x004323B8
PAYLOAD_ADDR = 0x00440680

STEAMVR_APP_CANDIDATES = [
    Path(r"C:\Program Files (x86)\Steam\steamapps\common\SteamVR\tools\lighthouse\firmware\watchman_v3\watchmanv3_app_20181109_v1541806442.fw"),
    Path(r"C:\Program Files\Steam\steamapps\common\SteamVR\tools\lighthouse\firmware\watchman_v3\watchmanv3_app_20181109_v1541806442.fw"),
]


def win_to_wsl(p: Path) -> str:
    s = str(p.resolve())
    if len(s) >= 2 and s[1] == ":":
        return f"/mnt/{s[0].lower()}{s[2:].replace(os.sep, '/')}"
    return s.replace(os.sep, "/")


def find_base_app_raw() -> bytes:
    for cand in STEAMVR_APP_CANDIDATES:
        if cand.exists():
            fw = cand.read_bytes()
            magic, ftype, plen, crc = struct.unpack_from("<4I", fw, len(fw) - 56)
            assert magic == 0xC0DEA1DE and ftype == 2
            comp = fw[:plen]
            assert (zlib.crc32(comp) & 0xFFFFFFFF) == crc
            return zlib.decompress(comp)
    raise FileNotFoundError("Could not locate local SteamVR watchmanv3_app_20181109_v1541806442.fw.")


def main() -> int:
    for f in (HERE / "capscan.c", HERE / "capscan.ld"):
        f.write_bytes(f.read_bytes().replace(b"\r\n", b"\n"))

    def run_sh(cmd: str) -> subprocess.CompletedProcess:
        if shutil.which("arm-none-eabi-gcc"):
            return subprocess.run(["bash", "-c", cmd], cwd=str(HERE), capture_output=True, text=True)
        return subprocess.run(
            ["wsl", "-d", "Ubuntu-24.04", "--", "bash", "-c", f"cd '{win_to_wsl(HERE)}' && {cmd}"],
            capture_output=True,
            text=True,
        )

    r = run_sh(
        "arm-none-eabi-gcc -mcpu=cortex-m4 -mthumb -Os -ffunction-sections -fdata-sections "
        "-ffreestanding -nostdlib -fno-builtin "
        "-Wall -Wextra -Werror -T capscan.ld -Wl,--gc-sections capscan.c -o capscan.elf && "
        "arm-none-eabi-objcopy -O binary capscan.elf capscan.bin && arm-none-eabi-nm -n capscan.elf"
    )
    if r.returncode != 0:
        print(r.stdout, r.stderr)
        return r.returncode

    rftap_addr = rfpace_addr = bmvrc_addr = None
    for line in r.stdout.splitlines():
        parts = line.split()
        if len(parts) == 3 and parts[2] == "rf_rx_tap_entry":
            rftap_addr = int(parts[0], 16)
        elif len(parts) == 3 and parts[2] == "rf_chunk_paced":
            rfpace_addr = int(parts[0], 16)
        elif len(parts) == 3 and parts[2] == "bm_vrc_post_guarded":
            bmvrc_addr = int(parts[0], 16)
    assert rftap_addr is not None and rfpace_addr is not None and bmvrc_addr is not None

    r2 = run_sh(
        "printf '.syntax unified\\n.thumb\\n.globl _start\\n_start:\\nb.w target\\n' > hook.s && "
        "printf '.syntax unified\\n.thumb\\n.globl _start\\n_start:\\nbl target\\n' > blhook.s && "
        "arm-none-eabi-as -mcpu=cortex-m4 -mthumb hook.s -o hook.o && "
        "arm-none-eabi-as -mcpu=cortex-m4 -mthumb blhook.s -o blhook.o && "
        "arm-none-eabi-ld -Ttext=0x004323b8 --defsym=target=0x00440680 hook.o -o hook.elf && "
        "arm-none-eabi-objcopy -O binary hook.elf hook.bin && "
        f"arm-none-eabi-ld -Ttext=0x0041530a --defsym=target=0x{rftap_addr:08x} hook.o -o rftap_hook.elf && "
        "arm-none-eabi-objcopy -O binary rftap_hook.elf rftap_hook.bin && "
        f"arm-none-eabi-ld -Ttext=0x0041fd94 --defsym=target=0x{rfpace_addr:08x} blhook.o -o rfpace_hook.elf && "
        "arm-none-eabi-objcopy -O binary rfpace_hook.elf rfpace_hook.bin && "
        f"arm-none-eabi-ld -Ttext=0x00417d06 --defsym=target=0x{bmvrc_addr:08x} blhook.o -o bmvrc_hook.elf && "
        "arm-none-eabi-objcopy -O binary bmvrc_hook.elf bmvrc_hook.bin"
    )
    if r2.returncode != 0:
        print(r2.stdout, r2.stderr)
        return r2.returncode

    cap_bin = (HERE / "capscan.bin").read_bytes()
    raw = bytearray(find_base_app_raw())
    orig_len = len(raw)
    assert raw[0x00417D06 - BASE_ADDR : 0x00417D06 - BASE_ADDR + 4] == b"\x20\xf0\x04\xff"
    raw[HOOK_ADDR - BASE_ADDR : HOOK_ADDR - BASE_ADDR + 4] = (HERE / "hook.bin").read_bytes()
    raw[0x0041530A - BASE_ADDR : 0x0041530A - BASE_ADDR + 4] = (HERE / "rftap_hook.bin").read_bytes()
    raw[0x0041FD94 - BASE_ADDR : 0x0041FD94 - BASE_ADDR + 4] = (HERE / "rfpace_hook.bin").read_bytes()
    raw[0x00417D06 - BASE_ADDR : 0x00417D06 - BASE_ADDR + 4] = (HERE / "bmvrc_hook.bin").read_bytes()
    raw.extend(b"\xFF" * ((PAYLOAD_ADDR - BASE_ADDR) - orig_len))
    raw.extend(cap_bin)
    while len(raw) % 4 != 0:
        raw.append(0xFF)
    assert len(raw) <= 201672

    comp = zlib.compress(bytes(raw), level=9)
    crc = zlib.crc32(comp) & 0xFFFFFFFF
    label = b"2018-11-09 15:34:02".ljust(36, b"\x00")
    fw = comp + struct.pack("<5I", 0xC0DEA1DE, 2, len(comp), crc, 0) + label
    # Watchman v3 stages incoming compressed .fw updates in internal flash scratchpad
    # (0x00058000..0x00079FFF = 0x22000 = 139,264 B hard ceiling). Keep headroom for .NET ZLibStream too.
    assert len(fw) <= 139000, f"Compressed .fw ({len(fw)} B) exceeds safe scratchpad budget (139000 / 139264 B)!"
    out_fw = HERE / "watchmanv3_app_20181109_capscan.fw"
    out_fw.write_bytes(fw)
    print(f"Built {out_fw.name} (capscan={len(cap_bin)} B, raw={len(raw)} B, comp={len(comp)} B, fw={len(fw)} B, CRC32=0x{crc:08x}) — SELF-VERIFIED OK!")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
