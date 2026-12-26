"""Portable clean-room builder for capscan (ATSAMG55J19 120 MHz CLI & SPI3 radio bridge extension).
Extracts the base Watchman v3 application from your local SteamVR installation at build time.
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

BASE_ADDR = 0x00412000
HOOK_ADDR = 0x004323B8
PAYLOAD_ADDR = 0x00440680
STEAMVR_APP_RELPATH = r"tools\lighthouse\firmware\watchman_v3\watchmanv3_app_20181109_v1541806442.fw"
REQUIRED_TOOLS = (
    "arm-none-eabi-gcc",
    "arm-none-eabi-as",
    "arm-none-eabi-ld",
    "arm-none-eabi-objcopy",
    "arm-none-eabi-nm",
)

HOOK_ASM = ".syntax unified\n.thumb\n.globl _start\n_start:\nb.w target\n"
BLHOOK_ASM = ".syntax unified\n.thumb\n.globl _start\n_start:\nbl target\n"


def find_base_app_raw() -> bytes:
    cand = find_steamvr_firmware(STEAMVR_APP_RELPATH)
    fw = cand.read_bytes()
    magic, ftype, plen, crc = struct.unpack_from("<4I", fw, len(fw) - 56)
    assert magic == 0xC0DEA1DE and ftype == 2
    comp = fw[:plen]
    assert (zlib.crc32(comp) & 0xFFFFFFFF) == crc
    return zlib.decompress(comp)


def main() -> int:
    enforce_lf((HERE / "capscan.c", HERE / "capscan.ld"))

    try:
        tc = resolve_toolchain(REQUIRED_TOOLS, target_name="SAMG55 capscan firmware")
        tc.run(
            [
                "arm-none-eabi-gcc",
                "-mcpu=cortex-m4",
                "-mthumb",
                "-Os",
                "-ffunction-sections",
                "-fdata-sections",
                "-ffreestanding",
                "-nostdlib",
                "-fno-builtin",
                "-Wall",
                "-Wextra",
                "-Werror",
                "-T",
                "capscan.ld",
                "-Wl,--gc-sections",
                "capscan.c",
                "-o",
                "capscan.elf",
            ],
            cwd=HERE,
        )
        tc.run(["arm-none-eabi-objcopy", "-O", "binary", "capscan.elf", "capscan.bin"], cwd=HERE)
        nm_res = tc.run(["arm-none-eabi-nm", "-n", "capscan.elf"], cwd=HERE)

        rftap_addr = rfpace_addr = bmvrc_addr = None
        for line in nm_res.stdout.splitlines():
            parts = line.split()
            if len(parts) == 3 and parts[2] == "rf_rx_tap_entry":
                rftap_addr = int(parts[0], 16)
            elif len(parts) == 3 and parts[2] == "rf_chunk_paced":
                rfpace_addr = int(parts[0], 16)
            elif len(parts) == 3 and parts[2] == "bm_vrc_post_guarded":
                bmvrc_addr = int(parts[0], 16)
        assert rftap_addr is not None and rfpace_addr is not None and bmvrc_addr is not None

        write_lf_text(HERE / "hook.s", HOOK_ASM)
        write_lf_text(HERE / "blhook.s", BLHOOK_ASM)

        tc.run(["arm-none-eabi-as", "-mcpu=cortex-m4", "-mthumb", "hook.s", "-o", "hook.o"], cwd=HERE)
        tc.run(["arm-none-eabi-as", "-mcpu=cortex-m4", "-mthumb", "blhook.s", "-o", "blhook.o"], cwd=HERE)

        hook_links = [
            ("hook.o", "0x004323b8", "0x00440680", "hook.elf", "hook.bin"),
            ("hook.o", "0x0041530a", f"0x{rftap_addr:08x}", "rftap_hook.elf", "rftap_hook.bin"),
            ("blhook.o", "0x0041fd94", f"0x{rfpace_addr:08x}", "rfpace_hook.elf", "rfpace_hook.bin"),
            ("blhook.o", "0x00417d06", f"0x{bmvrc_addr:08x}", "bmvrc_hook.elf", "bmvrc_hook.bin"),
        ]
        for obj, text_addr, target_addr, elf_name, bin_name in hook_links:
            tc.run(
                [
                    "arm-none-eabi-ld",
                    f"-Ttext={text_addr}",
                    f"--defsym=target={target_addr}",
                    obj,
                    "-o",
                    elf_name,
                ],
                cwd=HERE,
            )
            tc.run(["arm-none-eabi-objcopy", "-O", "binary", elf_name, bin_name], cwd=HERE)
    except ToolchainError as exc:
        print_error(str(exc))
        return 1
    except subprocess.CalledProcessError as exc:
        print_error(format_subprocess_failure(exc))
        return exc.returncode or 1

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
    print(
        f"Built {out_fw.name} (capscan={len(cap_bin)} B, raw={len(raw)} B, comp={len(comp)} B, "
        f"fw={len(fw)} B, CRC32=0x{crc:08x}) [{tc.describe()}] — SELF-VERIFIED OK!"
    )
    return 0


__all__ = ["BASE_ADDR", "HERE", "HOOK_ADDR", "PAYLOAD_ADDR", "find_base_app_raw", "main", "win_to_wsl"]

if __name__ == "__main__":
    raise SystemExit(main())
