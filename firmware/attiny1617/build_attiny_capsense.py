"""Portable build script for open-source ATtiny1617 CAP1617v1 16-channel capacitive finger-tracking firmware.
Compiles attiny1617_capsense.c (linked at 0x0800, 64-byte page aligned) via WSL or native avr-gcc.
"""
from __future__ import annotations
import os
import shutil
import subprocess
from pathlib import Path

HERE = Path(__file__).resolve().parent
SRC = HERE / "attiny1617_capsense.c"
LD = HERE / "attiny1617_app.ld"


def win_to_wsl(p: Path) -> str:
    s = str(p.resolve())
    if len(s) >= 2 and s[1] == ":":
        return f"/mnt/{s[0].lower()}{s[2:].replace(os.sep, '/')}"
    return s.replace(os.sep, "/")


def main() -> int:
    # Enforce pure LF on C & LD files for Linux/WSL avr-gcc
    for f in (SRC, LD):
        f.write_bytes(f.read_bytes().replace(b"\r\n", b"\n"))

    build_steps = (
        "avr-gcc -mmcu=avrxmega3 -Os -Wall -Wextra -Werror -ffreestanding -nostartfiles -nodefaultlibs "
        "-T attiny1617_app.ld attiny1617_capsense.c -o attiny1617_capsense.elf && "
        "avr-objcopy -O binary -j .text -j .rodata attiny1617_capsense.elf attiny1617_capsense.bin && "
        "avr-size attiny1617_capsense.elf"
    )
    if shutil.which("avr-gcc"):
        r = subprocess.run(["bash", "-c", build_steps], cwd=str(HERE), capture_output=True, text=True)
    else:
        wsl_dir = win_to_wsl(HERE)
        r = subprocess.run(
            ["wsl", "-d", "Ubuntu-24.04", "--", "bash", "-c", f"cd '{wsl_dir}' && {build_steps}"],
            capture_output=True,
            text=True,
        )
    print(r.stdout)
    if r.returncode != 0:
        print("STDERR:", r.stderr)
        return r.returncode

    raw = (HERE / "attiny1617_capsense.bin").read_bytes()
    pad_len = (64 - (len(raw) % 64)) % 64
    padded = raw + b"\xFF" * pad_len
    out = HERE / "attiny1617_capsense_64p.bin"
    out.write_bytes(padded)
    print(f"Built {out.name}: {len(padded)} B ({len(padded)//64} x 64B pages, Flash 0x0800..0x{0x0800+len(padded)-1:04x})")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
