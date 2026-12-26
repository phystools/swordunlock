"""Shared clean-room toolchain & SteamVR discovery helper for SwordUnlock firmware builders.

Supports:
  1. Direct native execution (Windows .exe or Linux/macOS binaries on PATH) with ZERO bash/WSL.
  2. Automatic WSL distro detection (WSL_DISTRO override -> default distro -> any installed distro
     from `wsl -l -q` that has the required cross-compiler) with zero hardcoded distro names.
  3. Automatic local SteamVR discovery via STEAMVR_DIR, common Steam/SteamLibrary drives, and
     Steam's libraryfolders.vdf.
"""
from __future__ import annotations

from dataclasses import dataclass, field
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
from typing import Iterable, Sequence

RELEASES_URL = "https://github.com/phystools/swordunlock/releases"
WSL_INSTALL_HINT = (
    "wsl.exe --install Ubuntu\n"
    "  Then inside WSL:\n"
    "    sudo apt update && sudo apt install -y gcc-avr binutils-avr avr-libc gcc-arm-none-eabi binutils-arm-none-eabi"
)
_NON_SHELL_WSL_DISTROS = frozenset({"docker-desktop-data"})


class ToolchainError(RuntimeError):
    """Actionable error raised when required cross-compilers cannot be found or invoked."""


def win_to_wsl(p: Path) -> str:
    """Convert a Windows path to a /mnt/<drive>/... fallback path for WSL."""
    s = str(p.resolve())
    if len(s) >= 2 and s[1] == ":":
        rest = s[2:].replace("\\", "/")
        return f"/mnt/{s[0].lower()}{rest}"
    return s.replace("\\", "/")


def decode_wsl_distros(raw: bytes | str) -> list[str]:
    """Decode `wsl -l -q` output (typically UTF-16LE with NULs/BOM on Windows) into distro names."""
    if isinstance(raw, bytes):
        if raw.startswith((b"\xff\xfe", b"\xfe\xff")):
            text = raw.decode("utf-16", errors="replace")
        elif b"\x00" in raw:
            text = raw.decode("utf-16-le", errors="replace")
        else:
            text = raw.decode("utf-8", errors="replace")
    else:
        text = raw

    text = text.replace("\ufeff", "").replace("\x00", "")
    distros: list[str] = []
    for line in text.splitlines():
        name = line.strip()
        if not name or name.lower() in _NON_SHELL_WSL_DISTROS:
            continue
        if name not in distros:
            distros.append(name)
    return distros


def _wsl_prefix(wsl_exe: str, distro: str | None) -> list[str]:
    cmd = [wsl_exe]
    if distro:
        cmd.extend(["-d", distro])
    return cmd


def _wsl_has_tools(wsl_exe: str, distro: str | None, tools: Sequence[str]) -> bool:
    if not tools:
        return True
    try:
        r = subprocess.run(
            [*_wsl_prefix(wsl_exe, distro), "--", "which", *tools],
            capture_output=True,
            text=True,
            check=False,
        )
        return r.returncode == 0
    except OSError:
        return False


def _list_wsl_distros(wsl_exe: str) -> list[str]:
    try:
        r = subprocess.run(
            [wsl_exe, "-l", "-q"],
            capture_output=True,
            check=False,
        )
    except OSError:
        return []
    if r.returncode != 0:
        return []
    return decode_wsl_distros(r.stdout)


def _format_missing_toolchain_error(
    *,
    target_name: str,
    missing_native: Sequence[str],
    wsl_exe: str | None,
    wsl_distro_env: str | None,
    detected_distros: Sequence[str],
) -> str:
    lines = [f"Cannot build {target_name}: required cross-compiler tools were not found."]
    lines.append(f"  Missing native tools on PATH: {', '.join(missing_native)}")

    if wsl_distro_env:
        lines.append(
            f"  WSL_DISTRO={wsl_distro_env!r} was set, but that distro was not reachable or lacks: "
            f"{', '.join(missing_native)}."
        )
    if wsl_exe:
        if detected_distros:
            lines.append(f"  Detected WSL distros (missing required tools): {', '.join(detected_distros)}")
        else:
            lines.append("  WSL executable found, but no usable WSL distros were detected.")
    else:
        lines.append("  WSL (`wsl.exe`) was not found on PATH.")

    lines.extend(
        [
            "",
            "How to fix:",
            f"  1. End users (no build needed): Download pre-compiled SwordUnlockSetup.exe from {RELEASES_URL}",
            f"  2. WSL (recommended on Windows): Install Ubuntu/Debian and cross-compilers:\n       {WSL_INSTALL_HINT}",
            "     (Set WSL_DISTRO=<name> if you want to target a specific installed WSL distro.)",
            "  3. Native Windows/Linux toolchain on PATH:",
            "     - ATtiny1617: Install modern AVR-GCC (>= 12 / Microchip AVR 8-bit Toolchain >= 3.6) with avrxmega3 support.",
            "     - SAMG55 / nRF52832: Install the Arm GNU Toolchain (arm-none-eabi-gcc) and add its bin/ folder to PATH.",
        ]
    )
    return "\n".join(lines)


@dataclass
class Toolchain:
    """Resolved native or WSL cross-compiler toolchain."""

    mode: str  # "native" or "wsl"
    native_paths: dict[str, str] = field(default_factory=dict)
    wsl_exe: str | None = None
    wsl_distro: str | None = None
    _wsl_cd_supported: bool = True

    def describe(self) -> str:
        if self.mode == "native":
            return "native PATH"
        return f"WSL ({self.wsl_distro})" if self.wsl_distro else "WSL (default distro)"

    def has_tool(self, tool: str) -> bool:
        if self.mode == "native":
            if tool in self.native_paths:
                return True
            found = shutil.which(tool)
            if found:
                self.native_paths[tool] = found
                return True
            return False
        assert self.wsl_exe is not None
        return _wsl_has_tools(self.wsl_exe, self.wsl_distro, [tool])

    def _resolve_wsl_dir(self, cwd: Path) -> str:
        assert self.wsl_exe is not None
        resolved = str(cwd.resolve())
        try:
            r = subprocess.run(
                [*_wsl_prefix(self.wsl_exe, self.wsl_distro), "--", "wslpath", "-a", "-u", resolved],
                capture_output=True,
                text=True,
                check=False,
            )
            if r.returncode == 0 and r.stdout.strip():
                return r.stdout.strip()
        except OSError:
            pass
        return win_to_wsl(cwd)

    def run(
        self,
        cmd: Sequence[str],
        cwd: Path,
        *,
        check: bool = True,
    ) -> subprocess.CompletedProcess[str]:
        """Run a single compiler/binutils command directly (native exe or WSL)."""
        if not cmd:
            raise ValueError("cmd must be non-empty")

        if self.mode == "native":
            exe = self.native_paths.get(cmd[0]) or shutil.which(cmd[0])
            if not exe:
                raise ToolchainError(f"Native tool '{cmd[0]}' not found on PATH.")
            return subprocess.run(
                [exe, *cmd[1:]],
                cwd=str(cwd),
                capture_output=True,
                text=True,
                check=check,
            )

        assert self.wsl_exe is not None
        prefix = _wsl_prefix(self.wsl_exe, self.wsl_distro)

        if self._wsl_cd_supported:
            r = subprocess.run(
                [*prefix, "--cd", str(cwd.resolve()), "--", *cmd],
                capture_output=True,
                text=True,
                check=False,
            )
            combined_err = (r.stderr or "") + (r.stdout or "")
            if r.returncode != 0 and "--cd" in combined_err and (
                "invalid" in combined_err.lower() or "unrecognized" in combined_err.lower()
            ):
                self._wsl_cd_supported = False
            else:
                if check and r.returncode != 0:
                    raise subprocess.CalledProcessError(r.returncode, r.args, output=r.stdout, stderr=r.stderr)
                return r

        wsl_dir = self._resolve_wsl_dir(cwd)
        r = subprocess.run(
            [*prefix, "--", "sh", "-c", 'cd "$1" && shift && exec "$@"', "_", wsl_dir, *cmd],
            capture_output=True,
            text=True,
            check=check,
        )
        return r


def resolve_toolchain(
    required_tools: Sequence[str],
    *,
    optional_tools: Sequence[str] = (),
    target_name: str = "firmware",
) -> Toolchain:
    """Resolve either a complete native toolchain on PATH or an auto-detected WSL distro."""
    native_paths: dict[str, str] = {}
    missing_native: list[str] = []
    for tool in required_tools:
        found = shutil.which(tool)
        if found:
            native_paths[tool] = found
        else:
            missing_native.append(tool)

    if not missing_native:
        for tool in optional_tools:
            found = shutil.which(tool)
            if found:
                native_paths[tool] = found
        return Toolchain(mode="native", native_paths=native_paths)

    wsl_exe = shutil.which("wsl")
    wsl_distro_env = (os.environ.get("WSL_DISTRO") or "").strip() or None

    if wsl_exe:
        # (a) Explicit WSL_DISTRO override
        if wsl_distro_env:
            if _wsl_has_tools(wsl_exe, wsl_distro_env, required_tools):
                return Toolchain(mode="wsl", wsl_exe=wsl_exe, wsl_distro=wsl_distro_env)
            detected = _list_wsl_distros(wsl_exe)
            raise ToolchainError(
                _format_missing_toolchain_error(
                    target_name=target_name,
                    missing_native=missing_native,
                    wsl_exe=wsl_exe,
                    wsl_distro_env=wsl_distro_env,
                    detected_distros=detected,
                )
            )

        # (b) Default WSL distro first
        if _wsl_has_tools(wsl_exe, None, required_tools):
            return Toolchain(mode="wsl", wsl_exe=wsl_exe, wsl_distro=None)

        # (c) Enumerate all installed distros via `wsl -l -q`
        detected = _list_wsl_distros(wsl_exe)
        for distro in detected:
            if _wsl_has_tools(wsl_exe, distro, required_tools):
                return Toolchain(mode="wsl", wsl_exe=wsl_exe, wsl_distro=distro)

        raise ToolchainError(
            _format_missing_toolchain_error(
                target_name=target_name,
                missing_native=missing_native,
                wsl_exe=wsl_exe,
                wsl_distro_env=None,
                detected_distros=detected,
            )
        )

    raise ToolchainError(
        _format_missing_toolchain_error(
            target_name=target_name,
            missing_native=missing_native,
            wsl_exe=None,
            wsl_distro_env=wsl_distro_env,
            detected_distros=[],
        )
    )


def enforce_lf(paths: Iterable[Path]) -> None:
    """Normalize CRLF -> LF on source/linker files without touching already-LF files."""
    for p in paths:
        data = p.read_bytes()
        normalized = data.replace(b"\r\n", b"\n")
        if normalized != data:
            p.write_bytes(normalized)


def write_lf_text(path: Path, text: str) -> None:
    """Write a text file using pure LF line endings on all platforms."""
    path.write_bytes(text.replace("\r\n", "\n").encode("utf-8"))


def check_avr_mcu_hint(stderr: str) -> str | None:
    """Return an actionable hint if avr-gcc rejected avrxmega3/attiny1617 (e.g. WinAVR 2010)."""
    low = (stderr or "").lower()
    if any(tok in low for tok in ("unknown mcu", "unrecognized argument in option '-mmcu", "supported mcus")):
        return (
            "Hint: Your native avr-gcc appears too old to support ATtiny1617 / avrxmega3 "
            "(for example, ancient WinAVR 2010 / GCC 4.3).\n"
            "  Install a modern AVR-GCC toolchain (>= 12 or Microchip AVR 8-bit Toolchain >= 3.6) "
            "ahead of WinAVR on PATH, OR remove WinAVR from PATH and install WSL gcc-avr:\n"
            "    sudo apt update && sudo apt install -y gcc-avr binutils-avr avr-libc\n"
            f"  (End users who do not need to compile from source can download SwordUnlockSetup.exe from {RELEASES_URL})"
        )
    return None


def _steam_roots_from_vdf(vdf_path: Path) -> list[Path]:
    """Extract Steam library roots from Steam's libraryfolders.vdf if present."""
    if not vdf_path.is_file():
        return []
    try:
        text = vdf_path.read_text(encoding="utf-8", errors="ignore")
    except OSError:
        return []
    roots: list[Path] = []
    for match in re.finditer(r'"path"\s+"([^"]+)"', text):
        raw_path = match.group(1).replace("\\\\", "\\")
        roots.append(Path(raw_path) / "steamapps" / "common" / "SteamVR")
    return roots


def iter_steamvr_dirs() -> list[Path]:
    """Return candidate SteamVR root directories in priority order."""
    candidates: list[Path] = []
    env_dir = (os.environ.get("STEAMVR_DIR") or "").strip()
    if env_dir:
        candidates.append(Path(env_dir))

    # Standard Windows Steam & SteamLibrary install paths (C:\, D:\, E:\, F:\)
    win_roots = [
        Path(r"C:\Program Files (x86)\Steam\steamapps\common\SteamVR"),
        Path(r"C:\Program Files\Steam\steamapps\common\SteamVR"),
        Path(r"C:\Steam\steamapps\common\SteamVR"),
        Path(r"C:\SteamLibrary\steamapps\common\SteamVR"),
        Path(r"D:\SteamLibrary\steamapps\common\SteamVR"),
        Path(r"D:\Steam\steamapps\common\SteamVR"),
        Path(r"D:\Program Files (x86)\Steam\steamapps\common\SteamVR"),
        Path(r"D:\Games\SteamLibrary\steamapps\common\SteamVR"),
        Path(r"D:\Games\Steam\steamapps\common\SteamVR"),
        Path(r"E:\SteamLibrary\steamapps\common\SteamVR"),
        Path(r"E:\Steam\steamapps\common\SteamVR"),
        Path(r"E:\Program Files (x86)\Steam\steamapps\common\SteamVR"),
        Path(r"E:\Games\SteamLibrary\steamapps\common\SteamVR"),
        Path(r"E:\Games\Steam\steamapps\common\SteamVR"),
        Path(r"F:\SteamLibrary\steamapps\common\SteamVR"),
        Path(r"F:\Steam\steamapps\common\SteamVR"),
    ]
    candidates.extend(win_roots)

    # Also inspect Steam's libraryfolders.vdf for custom library drives
    for vdf in (
        Path(r"C:\Program Files (x86)\Steam\steamapps\libraryfolders.vdf"),
        Path(r"C:\Program Files\Steam\steamapps\libraryfolders.vdf"),
        Path.home() / ".local" / "share" / "Steam" / "steamapps" / "libraryfolders.vdf",
    ):
        candidates.extend(_steam_roots_from_vdf(vdf))

    # Standard Linux SteamVR paths
    candidates.extend(
        [
            Path.home() / ".local" / "share" / "Steam" / "steamapps" / "common" / "SteamVR",
            Path.home() / ".steam" / "steam" / "steamapps" / "common" / "SteamVR",
            Path.home() / ".steam" / "root" / "steamapps" / "common" / "SteamVR",
        ]
    )

    seen: set[str] = set()
    unique: list[Path] = []
    for c in candidates:
        key = str(c).lower()
        if key not in seen:
            seen.add(key)
            unique.append(c)
    return unique


def find_steamvr_firmware(rel_subpath: str) -> Path:
    """Locate a Watchman v3 base firmware image inside the user's local SteamVR install."""
    sub = Path(rel_subpath)
    filename = sub.name
    for root in iter_steamvr_dirs():
        # Handle STEAMVR_DIR pointing directly to the .fw file, watchman_v3 dir, or SteamVR root
        for cand in (root / sub, root / filename, root if root.name == filename else None):
            if cand is not None and cand.is_file():
                return cand

    raise FileNotFoundError(
        f"Could not locate local SteamVR firmware '{filename}'. "
        "Install SteamVR or set the STEAMVR_DIR environment variable to your SteamVR directory "
        r'(e.g. $env:STEAMVR_DIR = "D:\SteamLibrary\steamapps\common\SteamVR").'
    )


def format_subprocess_failure(exc: subprocess.CalledProcessError) -> str:
    parts: list[str] = []
    if exc.stdout:
        parts.append(exc.stdout.rstrip())
    if exc.stderr:
        parts.append(f"STDERR:\n{exc.stderr.rstrip()}")
    return "\n".join(parts) if parts else f"Command failed with exit code {exc.returncode}: {exc.cmd}"


def print_error(msg: str) -> None:
    print(msg, file=sys.stderr)
