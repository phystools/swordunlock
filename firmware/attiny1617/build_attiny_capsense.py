"""Portable build script for open-source ATtiny1617 CAP1617v1 16-channel capacitive finger-tracking firmware.
Compiles attiny1617_capsense.c (linked at 0x0800, 64-byte page aligned) via native avr-gcc or auto-detected WSL.
"""
from __future__ import annotations

from pathlib import Path
import subprocess
import sys

HERE = Path(__file__).resolve().parent
if str(HERE.parent) not in sys.path:
    sys.path.insert(0, str(HERE.parent))

from _toolchain import (  # noqa: E402
    ToolchainError,
    check_avr_mcu_hint,
    enforce_lf,
    format_subprocess_failure,
    print_error,
    resolve_toolchain,
    win_to_wsl,
)

SRC = HERE / "attiny1617_capsense.c"
LD = HERE / "attiny1617_app.ld"
REQUIRED_TOOLS = ("avr-gcc", "avr-objcopy")
OPTIONAL_TOOLS = ("avr-size",)


def main() -> int:
    # Enforce pure LF on C & LD files for Linux/WSL avr-gcc
    enforce_lf((SRC, LD))

    try:
        tc = resolve_toolchain(
            REQUIRED_TOOLS,
            optional_tools=OPTIONAL_TOOLS,
            target_name="ATtiny1617 CAP1617v1 firmware",
        )
        tc.run(
            [
                "avr-gcc",
                "-mmcu=avrxmega3",
                "-Os",
                "-Wall",
                "-Wextra",
                "-Werror",
                "-ffreestanding",
                "-nostartfiles",
                "-nodefaultlibs",
                "-T",
                "attiny1617_app.ld",
                "attiny1617_capsense.c",
                "-o",
                "attiny1617_capsense.elf",
            ],
            cwd=HERE,
        )
        tc.run(
            [
                "avr-objcopy",
                "-O",
                "binary",
                "-j",
                ".text",
                "-j",
                ".rodata",
                "attiny1617_capsense.elf",
                "attiny1617_capsense.bin",
            ],
            cwd=HERE,
        )
        if tc.has_tool("avr-size"):
            size_res = tc.run(["avr-size", "attiny1617_capsense.elf"], cwd=HERE, check=False)
            if size_res.returncode == 0 and size_res.stdout:
                print(size_res.stdout.rstrip())
    except ToolchainError as exc:
        print_error(str(exc))
        return 1
    except subprocess.CalledProcessError as exc:
        print_error(format_subprocess_failure(exc))
        hint = check_avr_mcu_hint(exc.stderr or "")
        if hint:
            print_error("\n" + hint)
        return exc.returncode or 1

    raw = (HERE / "attiny1617_capsense.bin").read_bytes()
    pad_len = (64 - (len(raw) % 64)) % 64
    padded = raw + b"\xFF" * pad_len
    out = HERE / "attiny1617_capsense_64p.bin"
    out.write_bytes(padded)
    print(
        f"Built {out.name}: {len(padded)} B ({len(padded)//64} x 64B pages, "
        f"Flash 0x0800..0x{0x0800+len(padded)-1:04x}) [{tc.describe()}]"
    )
    return 0


__all__ = ["HERE", "LD", "SRC", "main", "win_to_wsl"]

if __name__ == "__main__":
    raise SystemExit(main())
