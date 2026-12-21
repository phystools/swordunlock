"""Portable clean-room builder for nrfscan (Nordic nRF52832 64 MHz GPIO X-ray & atomic STK500v1 bridge).
Automatically extracts the base Watchman v3 radio image from your local SteamVR installation
so zero third-party proprietary binaries are ever stored in this repository.
"""
from __future__ import annotations
import os
import shutil
import struct
import subprocess
import zlib
from pathlib import Path

HERE = Path(__file__).resolve().parent
BASE_ADDR = 0x00001000
HOOK_ADDR = 0x00005B56
PAYLOAD_ADDR = 0x00006850
VERSION_WORD = 0x5A873A13

STEAMVR_RADIO_CANDIDATES = [
    Path(r"C:\Program Files (x86)\Steam\steamapps\common\SteamVR\tools\lighthouse\firmware\watchman_v3\watchmanv3_module_20180216_v1518811657.fw"),
    Path(r"C:\Program Files\Steam\steamapps\common\SteamVR\tools\lighthouse\firmware\watchman_v3\watchmanv3_module_20180216_v1518811657.fw"),
]


def win_to_wsl(p: Path) -> str:
    s = str(p.resolve())
    if len(s) >= 2 and s[1] == ":":
        return f"/mnt/{s[0].lower()}{s[2:].replace(os.sep, '/')}"
    return s.replace(os.sep, "/")


def find_base_radio_raw() -> bytes:
    for cand in STEAMVR_RADIO_CANDIDATES:
        if cand.exists():
            fw = cand.read_bytes()
            magic, ftype, plen, crc = struct.unpack_from("<4I", fw, len(fw) - 56)
            assert magic == 0xC0DEA1DE and ftype == 6, "Unexpected Watchman radio .fw header"
            payload = fw[:plen]
            assert (zlib.crc32(payload) & 0xFFFFFFFF) == crc
            return payload
    raise FileNotFoundError(
        "Could not locate local SteamVR watchmanv3_module_20180216_v1518811657.fw. "
        "Install SteamVR or pass STEAMVR_DIR environment variable."
    )


def main() -> int:
    for f in (HERE / "nrfscan.c", HERE / "nrfscan.ld"):
        f.write_bytes(f.read_bytes().replace(b"\r\n", b"\n"))

    build_cmd = (
        "arm-none-eabi-gcc -mcpu=cortex-m4 -mthumb -Os -ffreestanding -nostdlib -fno-builtin "
        "-fno-tree-loop-distribute-patterns -Wall -Wextra -Werror -T nrfscan.ld -Wl,--gc-sections nrfscan.c -o nrfscan.elf && "
        "arm-none-eabi-objcopy -O binary nrfscan.elf nrfscan.bin && "
        "arm-none-eabi-size nrfscan.elf && "
        "printf '.syntax unified\\n.thumb\\n.globl _start\\n_start:\\nbeq.n ok73\\nb.w hook\\nnop\\n' > nrf_hook.s && "
        "arm-none-eabi-as -mcpu=cortex-m4 -mthumb nrf_hook.s -o nrf_hook.o && "
        "arm-none-eabi-ld -Ttext=0x00005b56 --defsym=ok73=0x00005b5e --defsym=hook=0x00006850 nrf_hook.o -o nrf_hook.elf && "
        "arm-none-eabi-objcopy -O binary nrf_hook.elf nrf_hook.bin"
    )
    if shutil.which("arm-none-eabi-gcc"):
        r = subprocess.run(["bash", "-c", build_cmd], cwd=str(HERE), capture_output=True, text=True)
    else:
        r = subprocess.run(
            ["wsl", "-d", "Ubuntu-24.04", "--", "bash", "-c", f"cd '{win_to_wsl(HERE)}' && {build_cmd}"],
            capture_output=True,
            text=True,
        )
    print(r.stdout)
    if r.returncode != 0:
        print("STDERR:", r.stderr)
        return r.returncode

    nrf_code = (HERE / "nrfscan.bin").read_bytes()
    patch = (HERE / "nrf_hook.bin").read_bytes()
    assert len(patch) == 8 and len(nrf_code) <= 0x3000

    raw = bytearray(find_base_radio_raw())
    orig_len = len(raw)
    off = HOOK_ADDR - BASE_ADDR
    assert bytes(raw[off : off + 8]) == bytes.fromhex("1cbf10b0bde8f087")
    raw[off : off + 8] = patch
    raw.extend(b"\xFF" * ((PAYLOAD_ADDR - BASE_ADDR) - orig_len))
    raw.extend(nrf_code)
    while len(raw) % 16 != 0:
        raw.append(0xFF)

    struct.pack_into("<I", raw, 0x1C, len(raw))
    struct.pack_into("<I", raw, 0x24, VERSION_WORD)
    payload = bytes(raw)

    # Note: lighthouse_watchman_update.exe --target=nrf52 appends its own 56B footer, so pass the raw .bin!
    raw_out = HERE / "watchmanv3_module_nrfscan_raw.bin"
    raw_out.write_bytes(payload)
    print(f"Built {raw_out.name} ({len(payload)} B, Radio ver=0x{VERSION_WORD:08x}) — READY for --target=nrf52!")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
