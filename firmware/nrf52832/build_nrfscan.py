"""Portable clean-room builder for nrfscan (Nordic nRF52832 64 MHz GPIO X-ray & atomic STK500v1 bridge).
Automatically extracts the base Watchman v3 radio image from your local SteamVR installation
so zero third-party proprietary binaries are ever stored in this repository.
"""
from __future__ import annotations

from pathlib import Path
import struct
import subprocess
import sys
import zlib

HERE = Path(__file__).resolve().parent
if str(HERE.parent) not in sys.path:
    sys.path.insert(0, str(HERE.parent))

from _toolchain import (  # noqa: E402
    ToolchainError,
    enforce_lf,
    find_steamvr_firmware,
    format_subprocess_failure,
    print_error,
    resolve_toolchain,
    win_to_wsl,
    write_lf_text,
)

BASE_ADDR = 0x00001000
HOOK_ADDR = 0x00005B56
PAYLOAD_ADDR = 0x00006850
VERSION_WORD = 0x5A873A13
STEAMVR_RADIO_RELPATH = r"tools\lighthouse\firmware\watchman_v3\watchmanv3_module_20180216_v1518811657.fw"
REQUIRED_TOOLS = (
    "arm-none-eabi-gcc",
    "arm-none-eabi-as",
    "arm-none-eabi-ld",
    "arm-none-eabi-objcopy",
)
OPTIONAL_TOOLS = ("arm-none-eabi-size",)

NRF_HOOK_ASM = ".syntax unified\n.thumb\n.globl _start\n_start:\nbeq.n ok73\nb.w hook\nnop\n"


def find_base_radio_raw() -> bytes:
    cand = find_steamvr_firmware(STEAMVR_RADIO_RELPATH)
    fw = cand.read_bytes()
    magic, ftype, plen, crc = struct.unpack_from("<4I", fw, len(fw) - 56)
    assert magic == 0xC0DEA1DE and ftype == 6, "Unexpected Watchman radio .fw header"
    payload = fw[:plen]
    assert (zlib.crc32(payload) & 0xFFFFFFFF) == crc
    return payload


def main() -> int:
    enforce_lf((HERE / "nrfscan.c", HERE / "nrfscan.ld"))

    try:
        tc = resolve_toolchain(
            REQUIRED_TOOLS,
            optional_tools=OPTIONAL_TOOLS,
            target_name="nRF52832 nrfscan firmware",
        )
        tc.run(
            [
                "arm-none-eabi-gcc",
                "-mcpu=cortex-m4",
                "-mthumb",
                "-Os",
                "-ffreestanding",
                "-nostdlib",
                "-fno-builtin",
                "-fno-tree-loop-distribute-patterns",
                "-Wall",
                "-Wextra",
                "-Werror",
                "-T",
                "nrfscan.ld",
                "-Wl,--gc-sections",
                "nrfscan.c",
                "-o",
                "nrfscan.elf",
            ],
            cwd=HERE,
        )
        tc.run(["arm-none-eabi-objcopy", "-O", "binary", "nrfscan.elf", "nrfscan.bin"], cwd=HERE)
        if tc.has_tool("arm-none-eabi-size"):
            size_res = tc.run(["arm-none-eabi-size", "nrfscan.elf"], cwd=HERE, check=False)
            if size_res.returncode == 0 and size_res.stdout:
                print(size_res.stdout.rstrip())

        write_lf_text(HERE / "nrf_hook.s", NRF_HOOK_ASM)
        tc.run(["arm-none-eabi-as", "-mcpu=cortex-m4", "-mthumb", "nrf_hook.s", "-o", "nrf_hook.o"], cwd=HERE)
        tc.run(
            [
                "arm-none-eabi-ld",
                "-Ttext=0x00005b56",
                "--defsym=ok73=0x00005b5e",
                "--defsym=hook=0x00006850",
                "nrf_hook.o",
                "-o",
                "nrf_hook.elf",
            ],
            cwd=HERE,
        )
        tc.run(["arm-none-eabi-objcopy", "-O", "binary", "nrf_hook.elf", "nrf_hook.bin"], cwd=HERE)
    except ToolchainError as exc:
        print_error(str(exc))
        return 1
    except subprocess.CalledProcessError as exc:
        print_error(format_subprocess_failure(exc))
        return exc.returncode or 1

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
    print(
        f"Built {raw_out.name} ({len(payload)} B, Radio ver=0x{VERSION_WORD:08x}) "
        f"[{tc.describe()}] — READY for --target=nrf52!"
    )
    return 0


__all__ = ["BASE_ADDR", "HERE", "HOOK_ADDR", "PAYLOAD_ADDR", "VERSION_WORD", "find_base_radio_raw", "main", "win_to_wsl"]

if __name__ == "__main__":
    raise SystemExit(main())
