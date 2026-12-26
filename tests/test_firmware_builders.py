"""Unit tests for SwordUnlock firmware builders and native/WSL toolchain resolution.

Run with:
    python -m unittest discover -s tests -p "test_*.py" -v
"""
from __future__ import annotations

import importlib.util
import io
import os
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import unittest
from unittest import mock
import zlib

REPO_ROOT = Path(__file__).resolve().parent.parent
FIRMWARE_DIR = REPO_ROOT / "firmware"
if str(FIRMWARE_DIR) not in sys.path:
    sys.path.insert(0, str(FIRMWARE_DIR))

import _toolchain as tc_mod  # noqa: E402


def _load_module(name: str, path: Path):
    spec = importlib.util.spec_from_file_location(name, str(path))
    assert spec is not None and spec.loader is not None
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


build_attiny = _load_module("build_attiny_capsense", FIRMWARE_DIR / "attiny1617" / "build_attiny_capsense.py")
build_capscan = _load_module("build_capscan", FIRMWARE_DIR / "samg55" / "build_capscan.py")
build_nrfscan = _load_module("build_nrfscan", FIRMWARE_DIR / "nrf52832" / "build_nrfscan.py")


def _make_fake_steamvr_app_fw() -> bytes:
    """Create a minimal valid Watchman v3 application .fw payload for build_capscan tests."""
    # Covers 0x00412000..0x00440680 (0x2E680 bytes), with the expected bl opcode at 0x00417D06
    raw = bytearray(b"\xAA" * (build_capscan.PAYLOAD_ADDR - build_capscan.BASE_ADDR - 16))
    bl_off = 0x00417D06 - build_capscan.BASE_ADDR
    raw[bl_off : bl_off + 4] = b"\x20\xf0\x04\xff"
    comp = zlib.compress(bytes(raw), level=6)
    crc = zlib.crc32(comp) & 0xFFFFFFFF
    return comp + struct.pack("<5I", 0xC0DEA1DE, 2, len(comp), crc, 0) + b"test".ljust(36, b"\x00")


def _make_fake_steamvr_radio_fw() -> bytes:
    """Create a minimal valid Watchman v3 nRF52 radio .fw payload for build_nrfscan tests."""
    raw = bytearray(b"\x55" * (build_nrfscan.PAYLOAD_ADDR - build_nrfscan.BASE_ADDR - 16))
    hook_off = build_nrfscan.HOOK_ADDR - build_nrfscan.BASE_ADDR
    raw[hook_off : hook_off + 8] = bytes.fromhex("1cbf10b0bde8f087")
    crc = zlib.crc32(raw) & 0xFFFFFFFF
    return bytes(raw) + struct.pack("<5I", 0xC0DEA1DE, 6, len(raw), crc, 0) + b"test".ljust(36, b"\x00")


class TestWslDistroDecoding(unittest.TestCase):
    def test_decode_utf16le_with_nuls_and_bom(self) -> None:
        raw = b"\xff\xfe" + "docker-desktop-data\r\nUbuntu-22.04\r\nDebian\r\n\r\n".encode("utf-16-le")
        self.assertEqual(tc_mod.decode_wsl_distros(raw), ["Ubuntu-22.04", "Debian"])

    def test_decode_utf16le_without_bom(self) -> None:
        raw = "Ubuntu\r\nUbuntu-26.04\r\n".encode("utf-16-le")
        self.assertEqual(tc_mod.decode_wsl_distros(raw), ["Ubuntu", "Ubuntu-26.04"])

    def test_decode_utf8_and_deduplicates(self) -> None:
        raw = b"Debian\nUbuntu-22.04\nDebian\n"
        self.assertEqual(tc_mod.decode_wsl_distros(raw), ["Debian", "Ubuntu-22.04"])


class TestToolchainResolution(unittest.TestCase):
    def test_native_windows_preferred_zero_wsl_zero_bash(self) -> None:
        native_map = {
            "avr-gcc": r"C:\Tools\avr-gcc\bin\avr-gcc.exe",
            "avr-objcopy": r"C:\Tools\avr-gcc\bin\avr-objcopy.exe",
            "avr-size": r"C:\Tools\avr-gcc\bin\avr-size.exe",
            "wsl": r"C:\Windows\System32\wsl.exe",
        }
        calls: list[tuple[list[str], dict]] = []

        def fake_run(cmd, **kwargs):
            calls.append((list(cmd), dict(kwargs)))
            return subprocess.CompletedProcess(cmd, 0, stdout="ok\n", stderr="")

        with mock.patch("shutil.which", side_effect=lambda name: native_map.get(name)), mock.patch(
            "subprocess.run", side_effect=fake_run
        ):
            tc = tc_mod.resolve_toolchain(("avr-gcc", "avr-objcopy"), optional_tools=("avr-size",))
            self.assertEqual(tc.mode, "native")
            self.assertEqual(calls, [])  # Zero WSL probes when native tools exist
            tc.run(["avr-gcc", "-mmcu=avrxmega3", "a.c"], cwd=Path(r"C:\repo\fw"))

        self.assertEqual(len(calls), 1)
        invoked_cmd, kwargs = calls[0]
        self.assertEqual(invoked_cmd[0], r"C:\Tools\avr-gcc\bin\avr-gcc.exe")
        self.assertNotIn("bash", invoked_cmd[0].lower())
        self.assertNotIn("wsl", invoked_cmd[0].lower())
        self.assertFalse(kwargs.get("shell", False))
        self.assertEqual(kwargs.get("cwd"), r"C:\repo\fw")

    def test_wsl_default_distro_used_without_hardcoded_name(self) -> None:
        wsl_exe = r"C:\Windows\System32\wsl.exe"
        calls: list[list[str]] = []

        def fake_run(cmd, **kwargs):
            calls.append(list(cmd))
            if cmd == [wsl_exe, "--", "which", "avr-gcc", "avr-objcopy"]:
                return subprocess.CompletedProcess(cmd, 0, stdout="/usr/bin/avr-gcc\n/usr/bin/avr-objcopy\n", stderr="")
            return subprocess.CompletedProcess(cmd, 0, stdout="", stderr="")

        with mock.patch.dict(os.environ, {}, clear=False):
            os.environ.pop("WSL_DISTRO", None)
            with mock.patch("shutil.which", side_effect=lambda n: wsl_exe if n == "wsl" else None), mock.patch(
                "subprocess.run", side_effect=fake_run
            ):
                tc = tc_mod.resolve_toolchain(("avr-gcc", "avr-objcopy"))
                self.assertEqual(tc.mode, "wsl")
                self.assertIsNone(tc.wsl_distro)
                tc.run(["avr-gcc", "--version"], cwd=Path(r"C:\repo\fw"))

        self.assertEqual(calls[0], [wsl_exe, "--", "which", "avr-gcc", "avr-objcopy"])
        self.assertEqual(calls[1][0], wsl_exe)
        self.assertNotIn("-d", calls[1])
        self.assertIn("--cd", calls[1])
        self.assertNotIn("Ubuntu-24.04", " ".join(calls[1]))
        self.assertNotIn("bash", calls[1])

    def test_wsl_enumerates_non_default_utf16le_distros(self) -> None:
        wsl_exe = r"C:\Windows\System32\wsl.exe"
        calls: list[list[str]] = []

        def fake_run(cmd, **kwargs):
            calls.append(list(cmd))
            if cmd == [wsl_exe, "--", "which", "avr-gcc", "avr-objcopy"]:
                return subprocess.CompletedProcess(cmd, 1, stdout="", stderr="")
            if cmd == [wsl_exe, "-l", "-q"]:
                raw = "docker-desktop-data\r\nDebian\r\nUbuntu-22.04\r\n".encode("utf-16-le")
                return subprocess.CompletedProcess(cmd, 0, stdout=raw, stderr=b"")
            if cmd == [wsl_exe, "-d", "Debian", "--", "which", "avr-gcc", "avr-objcopy"]:
                return subprocess.CompletedProcess(cmd, 1, stdout="", stderr="")
            if cmd == [wsl_exe, "-d", "Ubuntu-22.04", "--", "which", "avr-gcc", "avr-objcopy"]:
                return subprocess.CompletedProcess(cmd, 0, stdout="/usr/bin/avr-gcc\n", stderr="")
            return subprocess.CompletedProcess(cmd, 0, stdout="", stderr="")

        with mock.patch.dict(os.environ, {}, clear=False):
            os.environ.pop("WSL_DISTRO", None)
            with mock.patch("shutil.which", side_effect=lambda n: wsl_exe if n == "wsl" else None), mock.patch(
                "subprocess.run", side_effect=fake_run
            ):
                tc = tc_mod.resolve_toolchain(("avr-gcc", "avr-objcopy"))
                self.assertEqual(tc.mode, "wsl")
                self.assertEqual(tc.wsl_distro, "Ubuntu-22.04")
                tc.run(["avr-gcc", "--version"], cwd=Path(r"C:\repo\fw"))

        self.assertEqual(calls[-1][:4], [wsl_exe, "-d", "Ubuntu-22.04", "--cd"])
        self.assertNotIn("Ubuntu-24.04", " ".join(calls[-1]))

    def test_wsl_distro_env_override(self) -> None:
        wsl_exe = r"C:\Windows\System32\wsl.exe"
        calls: list[list[str]] = []

        def fake_run(cmd, **kwargs):
            calls.append(list(cmd))
            if cmd == [wsl_exe, "-d", "Debian", "--", "which", "arm-none-eabi-gcc"]:
                return subprocess.CompletedProcess(cmd, 0, stdout="/usr/bin/arm-none-eabi-gcc\n", stderr="")
            return subprocess.CompletedProcess(cmd, 0, stdout="", stderr="")

        with mock.patch.dict(os.environ, {"WSL_DISTRO": "Debian"}), mock.patch(
            "shutil.which", side_effect=lambda n: wsl_exe if n == "wsl" else None
        ), mock.patch("subprocess.run", side_effect=fake_run):
            tc = tc_mod.resolve_toolchain(("arm-none-eabi-gcc",))
            self.assertEqual(tc.mode, "wsl")
            self.assertEqual(tc.wsl_distro, "Debian")
            tc.run(["arm-none-eabi-gcc", "-v"], cwd=Path(r"C:\repo\fw"))

        # Must probe Debian directly, never calling `wsl -l -q` or default distro
        self.assertEqual(calls[0], [wsl_exe, "-d", "Debian", "--", "which", "arm-none-eabi-gcc"])
        self.assertEqual(calls[1][:3], [wsl_exe, "-d", "Debian"])

    def test_wsl_cd_fallback_uses_wslpath(self) -> None:
        wsl_exe = r"C:\Windows\System32\wsl.exe"
        calls: list[list[str]] = []

        def fake_run(cmd, **kwargs):
            calls.append(list(cmd))
            if "--cd" in cmd:
                return subprocess.CompletedProcess(cmd, 1, stdout="", stderr="Invalid command line option: --cd")
            if "wslpath" in cmd:
                return subprocess.CompletedProcess(cmd, 0, stdout="/mnt/d/work/fw\n", stderr="")
            return subprocess.CompletedProcess(cmd, 0, stdout="compiled\n", stderr="")

        tc = tc_mod.Toolchain(mode="wsl", wsl_exe=wsl_exe, wsl_distro="Ubuntu")
        with mock.patch("subprocess.run", side_effect=fake_run):
            res = tc.run(["avr-gcc", "a.c"], cwd=Path(r"D:\work\fw"))

        self.assertEqual(res.stdout, "compiled\n")
        self.assertFalse(tc._wsl_cd_supported)
        self.assertIn("wslpath", calls[1])
        self.assertIn("/mnt/d/work/fw", calls[2])

    def test_missing_compilers_actionable_error(self) -> None:
        wsl_exe = r"C:\Windows\System32\wsl.exe"

        def fake_run(cmd, **kwargs):
            if cmd == [wsl_exe, "-l", "-q"]:
                return subprocess.CompletedProcess(cmd, 0, stdout="Ubuntu\r\nDebian\r\n".encode("utf-16-le"), stderr=b"")
            return subprocess.CompletedProcess(cmd, 1, stdout="", stderr="")

        with mock.patch.dict(os.environ, {}, clear=False):
            os.environ.pop("WSL_DISTRO", None)
            with mock.patch("shutil.which", side_effect=lambda n: wsl_exe if n == "wsl" else None), mock.patch(
                "subprocess.run", side_effect=fake_run
            ):
                with self.assertRaises(tc_mod.ToolchainError) as ctx:
                    tc_mod.resolve_toolchain(("avr-gcc", "avr-objcopy"), target_name="ATtiny1617")

        msg = str(ctx.exception)
        self.assertIn("avr-gcc, avr-objcopy", msg)
        self.assertIn("Ubuntu, Debian", msg)
        self.assertIn("wsl.exe --install Ubuntu", msg)
        self.assertIn("gcc-avr", msg)
        self.assertIn("gcc-arm-none-eabi", msg)
        self.assertIn("WSL_DISTRO", msg)
        self.assertIn("SwordUnlockSetup.exe", msg)


class TestBuildersEndToEndMocked(unittest.TestCase):
    def test_attiny_native_windows_zero_bash_zero_wsl(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            work = Path(tmp)
            src = work / "attiny1617_capsense.c"
            ld = work / "attiny1617_app.ld"
            src.write_bytes(b"int main(void){return 0;}\r\n")
            ld.write_bytes(b"SECTIONS{}\r\n")

            native_map = {
                "avr-gcc": r"C:\avr\bin\avr-gcc.exe",
                "avr-objcopy": r"C:\avr\bin\avr-objcopy.exe",
                "avr-size": None,  # Optional tool missing natively must NOT trigger WSL!
                "wsl": r"C:\Windows\System32\wsl.exe",
            }
            calls: list[tuple[list[str], dict]] = []

            def fake_run(cmd, **kwargs):
                calls.append((list(cmd), dict(kwargs)))
                if cmd[0].endswith("avr-objcopy.exe"):
                    (work / "attiny1617_capsense.bin").write_bytes(b"\x12" * 2308)
                return subprocess.CompletedProcess(cmd, 0, stdout="", stderr="")

            with mock.patch.object(build_attiny, "HERE", work), mock.patch.object(
                build_attiny, "SRC", src
            ), mock.patch.object(build_attiny, "LD", ld), mock.patch(
                "shutil.which", side_effect=lambda n: native_map.get(n)
            ), mock.patch("subprocess.run", side_effect=fake_run):
                rc = build_attiny.main()

            self.assertEqual(rc, 0)
            self.assertEqual(len(calls), 2)
            for cmd, kwargs in calls:
                self.assertTrue(cmd[0].endswith(".exe"))
                self.assertNotIn("bash", cmd[0].lower())
                self.assertNotIn("wsl", cmd[0].lower())
                self.assertFalse(kwargs.get("shell", False))
            self.assertNotIn(b"\r\n", src.read_bytes())
            out = (work / "attiny1617_capsense_64p.bin").read_bytes()
            self.assertEqual(len(out), 2368)
            self.assertEqual(out[2308:], b"\xff" * 60)

    def test_attiny_winavr_unknown_mcu_emits_hint(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            work = Path(tmp)
            src = work / "attiny1617_capsense.c"
            ld = work / "attiny1617_app.ld"
            src.write_bytes(b"int main(void){return 0;}\n")
            ld.write_bytes(b"SECTIONS{}\n")

            native_map = {
                "avr-gcc": r"C:\WinAVR-20100110\bin\avr-gcc.exe",
                "avr-objcopy": r"C:\WinAVR-20100110\bin\avr-objcopy.exe",
            }

            def fake_run(cmd, **kwargs):
                raise subprocess.CalledProcessError(
                    1, cmd, output="", stderr="avr-gcc.exe: error: unknown MCU 'attiny1617' specified\n"
                )

            stderr_buf = io.StringIO()
            with mock.patch.object(build_attiny, "HERE", work), mock.patch.object(
                build_attiny, "SRC", src
            ), mock.patch.object(build_attiny, "LD", ld), mock.patch(
                "shutil.which", side_effect=lambda n: native_map.get(n)
            ), mock.patch("subprocess.run", side_effect=fake_run), mock.patch("sys.stderr", stderr_buf):
                rc = build_attiny.main()

            self.assertEqual(rc, 1)
            err = stderr_buf.getvalue()
            self.assertIn("WinAVR", err)
            self.assertIn("gcc-avr", err)
            self.assertIn("3.6", err)

    def test_capscan_native_windows_direct_and_steamvr_dir(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            work = root / "samg55"
            work.mkdir()
            (work / "capscan.c").write_bytes(b"// capscan\r\n")
            (work / "capscan.ld").write_bytes(b"SECTIONS{}\r\n")

            steam_dir = root / "CustomSteamVR"
            fw_path = steam_dir / build_capscan.STEAMVR_APP_RELPATH
            fw_path.parent.mkdir(parents=True)
            fw_path.write_bytes(_make_fake_steamvr_app_fw())

            native_map = {
                "arm-none-eabi-gcc": r"C:\arm\bin\arm-none-eabi-gcc.exe",
                "arm-none-eabi-as": r"C:\arm\bin\arm-none-eabi-as.exe",
                "arm-none-eabi-ld": r"C:\arm\bin\arm-none-eabi-ld.exe",
                "arm-none-eabi-objcopy": r"C:\arm\bin\arm-none-eabi-objcopy.exe",
                "arm-none-eabi-nm": r"C:\arm\bin\arm-none-eabi-nm.exe",
                "wsl": r"C:\Windows\System32\wsl.exe",
            }
            calls: list[tuple[list[str], dict]] = []

            def fake_run(cmd, **kwargs):
                calls.append((list(cmd), dict(kwargs)))
                exe = Path(cmd[0]).name.lower()
                if exe == "arm-none-eabi-nm.exe":
                    nm_out = (
                        "00440700 T rf_rx_tap_entry\n"
                        "00440800 T rf_chunk_paced\n"
                        "00440900 T bm_vrc_post_guarded\n"
                    )
                    return subprocess.CompletedProcess(cmd, 0, stdout=nm_out, stderr="")
                if exe == "arm-none-eabi-objcopy.exe":
                    out_name = cmd[-1]
                    if out_name == "capscan.bin":
                        (work / out_name).write_bytes(b"\x00" * 512)
                    else:
                        (work / out_name).write_bytes(b"\x11\x22\x33\x44")
                return subprocess.CompletedProcess(cmd, 0, stdout="", stderr="")

            with mock.patch.dict(os.environ, {"STEAMVR_DIR": str(steam_dir)}), mock.patch.object(
                build_capscan, "HERE", work
            ), mock.patch("shutil.which", side_effect=lambda n: native_map.get(n)), mock.patch(
                "subprocess.run", side_effect=fake_run
            ):
                rc = build_capscan.main()

            self.assertEqual(rc, 0)
            self.assertGreater(len(calls), 5)
            for cmd, kwargs in calls:
                self.assertTrue(cmd[0].endswith(".exe"))
                self.assertNotIn("bash", cmd[0].lower())
                self.assertNotIn("wsl", cmd[0].lower())
                self.assertFalse(kwargs.get("shell", False))
            self.assertNotIn(b"\r\n", (work / "hook.s").read_bytes())
            self.assertNotIn(b"\r\n", (work / "blhook.s").read_bytes())
            self.assertTrue((work / "watchmanv3_app_20181109_capscan.fw").is_file())

    def test_nrfscan_native_windows_direct_and_steamvr_dir(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            work = root / "nrf52832"
            work.mkdir()
            (work / "nrfscan.c").write_bytes(b"// nrfscan\r\n")
            (work / "nrfscan.ld").write_bytes(b"SECTIONS{}\r\n")

            steam_dir = root / "D_SteamLibrary_SteamVR"
            fw_path = steam_dir / build_nrfscan.STEAMVR_RADIO_RELPATH
            fw_path.parent.mkdir(parents=True)
            fw_path.write_bytes(_make_fake_steamvr_radio_fw())

            native_map = {
                "arm-none-eabi-gcc": r"C:\arm\bin\arm-none-eabi-gcc.exe",
                "arm-none-eabi-as": r"C:\arm\bin\arm-none-eabi-as.exe",
                "arm-none-eabi-ld": r"C:\arm\bin\arm-none-eabi-ld.exe",
                "arm-none-eabi-objcopy": r"C:\arm\bin\arm-none-eabi-objcopy.exe",
                "arm-none-eabi-size": r"C:\arm\bin\arm-none-eabi-size.exe",
                "wsl": r"C:\Windows\System32\wsl.exe",
            }
            calls: list[tuple[list[str], dict]] = []

            def fake_run(cmd, **kwargs):
                calls.append((list(cmd), dict(kwargs)))
                if Path(cmd[0]).name.lower() == "arm-none-eabi-objcopy.exe":
                    out_name = cmd[-1]
                    if out_name == "nrfscan.bin":
                        (work / out_name).write_bytes(b"\x90" * 256)
                    elif out_name == "nrf_hook.bin":
                        (work / out_name).write_bytes(b"\x01\x02\x03\x04\x05\x06\x07\x08")
                return subprocess.CompletedProcess(cmd, 0, stdout="", stderr="")

            with mock.patch.dict(os.environ, {"STEAMVR_DIR": str(steam_dir)}), mock.patch.object(
                build_nrfscan, "HERE", work
            ), mock.patch("shutil.which", side_effect=lambda n: native_map.get(n)), mock.patch(
                "subprocess.run", side_effect=fake_run
            ):
                rc = build_nrfscan.main()

            self.assertEqual(rc, 0)
            for cmd, kwargs in calls:
                self.assertTrue(cmd[0].endswith(".exe"))
                self.assertNotIn("bash", cmd[0].lower())
                self.assertNotIn("wsl", cmd[0].lower())
                self.assertFalse(kwargs.get("shell", False))
            self.assertNotIn(b"\r\n", (work / "nrf_hook.s").read_bytes())
            self.assertTrue((work / "watchmanv3_module_nrfscan_raw.bin").is_file())


class TestSteamVrDiscovery(unittest.TestCase):
    def test_includes_d_and_e_steamlibrary_paths(self) -> None:
        with mock.patch.dict(os.environ, {}, clear=False):
            os.environ.pop("STEAMVR_DIR", None)
            dirs = [str(p) for p in tc_mod.iter_steamvr_dirs()]
        self.assertIn(r"D:\SteamLibrary\steamapps\common\SteamVR", dirs)
        self.assertIn(r"E:\SteamLibrary\steamapps\common\SteamVR", dirs)


if __name__ == "__main__":
    unittest.main()
