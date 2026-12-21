"""Safe, strictly official Valve-signed firmware switcher for Pimax Sword.

Uses ONLY unmodified SteamVR lighthouse_watchman_update.exe & lighthouse_console.exe
and official Valve-signed .fw images bundled in your local SteamVR installation.
Never flashes --target=bootloader, and automatically preserves your controller's
own factory optical & IMU calibration while enforcing the 4208 mV Li-Po charge guard.

Supported verified profiles:
  --to 2018-11-09 : Migrates to watchmanv3_app_20181109_v1541806442.fw + HWID 0x81020006
                    (MIRAGE_CONTROLLER, 40/40 non-LED pins identical) + safe 4208 mV Li-Po guard.
  --to 2018-05-18 : Rolls back to watchmanv3_app_20180518_v1526689969.fw + HWID 0x90030006
                    (HDK Reference Object, native led_gpio + 8x8 Cirque raw matrix).
  --restore-fpga  : Restores exact factory watchmanv3_fpga_20180123_v2_19.fw (v531).
  --status        : Prints live firmware, HWID, FPGA, and battery voltage limit.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
import tempfile
import time
from pathlib import Path

DEFAULT_SVR = Path(
    os.environ.get("STEAMVR_DIR", r"C:\Program Files (x86)\Steam\steamapps\common\SteamVR")
)

HERE = Path(__file__).resolve().parent
if str(HERE) not in sys.path:
    sys.path.insert(0, str(HERE))

from probe_sword import enum_hid_paths, kernel32
from sword_fw_bridge import SwordFirmwareBridge, send_cli_chunked
from talk_debug_shell import open_rw


def find_steamvr() -> Path:
    candidates = [
        DEFAULT_SVR,
        Path(r"C:\Program Files (x86)\Steam\steamapps\common\SteamVR"),
        Path(r"D:\SteamLibrary\steamapps\common\SteamVR"),
        Path(r"E:\SteamLibrary\steamapps\common\SteamVR"),
    ]
    for p in candidates:
        if (p / "tools" / "lighthouse" / "bin" / "win32" / "lighthouse_watchman_update.exe").exists():
            return p
    raise FileNotFoundError(
        "SteamVR not found. Set STEAMVR_DIR environment variable to your SteamVR folder."
    )


def run(cmd: list[str], input_txt: str | None = None, timeout: int = 60) -> subprocess.CompletedProcess:
    print(f"[cmd] {' '.join(cmd)}")
    r = subprocess.run(cmd, input=input_txt, capture_output=True, text=True, timeout=timeout)
    if r.stdout.strip():
        print(r.stdout.strip())
    if r.stderr.strip():
        print(r.stderr.strip())
    return r


def detect_serial() -> str | None:
    app = enum_hid_paths(0x28DE, 0x2300)
    if len(app) < 4:
        return None
    h3 = open_rw(app[3])
    try:
        out = send_cli_chunked(h3, "info", 0.25)
        m = re.search(r"S/N:\s*(\S+)", out)
        return m.group(1) if m else None
    finally:
        kernel32.CloseHandle(h3)


def show_status(lwu: Path) -> None:
    app = enum_hid_paths(0x28DE, 0x2300)
    bl = enum_hid_paths(0x28DE, 0x2301)
    print(f"USB HIDs: app(28DE:2300)={len(app)}, bootloader(28DE:2301)={len(bl)}")
    if bl:
        run([str(lwu), "-aw3"], timeout=10)
        return
    if len(app) < 4:
        print("Device not found in 4-HID Debug mode (run enter_debug_config.py first).")
        return
    h3 = open_rw(app[3])
    try:
        br = SwordFirmwareBridge()
        prof = br.detect(h3)
        batt = br.read_battery(h3)
        print("Profile:", prof.to_dict())
        print("Battery:", batt)
    finally:
        kernel32.CloseHandle(h3)


def build_safe_config_from_live(lhc: Path, target: str) -> Path:
    """Download the controller's own live config, preserve calibration, and apply safe Li-Po guard."""
    tmp = Path(tempfile.mkdtemp(prefix="swordunlock_cfg_"))
    raw_cfg = tmp / "live_backup.json"
    safe_cfg = tmp / f"safe_{target}.json"
    run([str(lhc)], input_txt=f"downloadconfig {raw_cfg}\nquit\n", timeout=20)
    if not raw_cfg.exists():
        raise RuntimeError("Failed to download live controller config via lighthouse_console.exe")
    data = json.loads(raw_cfg.read_text(encoding="utf-8"))
    fc = data.setdefault("firmware_config", {})
    fc["debug"] = True
    fc["trigger"] = False
    fc["charge_voltage_limit_mv"] = 4208
    fc["imu_rate"] = 1000
    fc["imu_accel_scale"] = 16
    fc["trackpad_z_on"] = 1200
    fc["trackpad_z_off"] = 1000
    safe_cfg.write_text(json.dumps(data, indent=2), encoding="utf-8")
    return safe_cfg


def migrate_to(target: str, serial: str | None) -> None:
    svr = find_steamvr()
    lwu = svr / r"tools\lighthouse\bin\win32\lighthouse_watchman_update.exe"
    lhc = svr / r"tools\lighthouse\bin\win32\lighthouse_console.exe"
    fw_dir = svr / r"tools\lighthouse\firmware\watchman_v3"

    if target == "2018-11-09":
        fw, hwid = fw_dir / "watchmanv3_app_20181109_v1541806442.fw", "0x81020006"
    elif target == "2018-05-18":
        fw, hwid = fw_dir / "watchmanv3_app_20180518_v1526689969.fw", "0x90030006"
    else:
        raise ValueError(f"Unsupported target {target}")

    for p in (lwu, lhc, fw):
        if not p.exists():
            raise FileNotFoundError(f"Required SteamVR file missing: {p}")

    bl = enum_hid_paths(0x28DE, 0x2301)
    if bl:
        run([str(lwu), "-Bw3", hwid], timeout=15)
        time.sleep(2.5)
        if enum_hid_paths(0x28DE, 0x2301):
            run([str(lwu), "--via-bootloader", "--target=application", "--force-update", str(fw)], timeout=60)
    else:
        sn = serial or detect_serial()
        cmd = [str(lwu)] + (["-s", sn] if sn else []) + ["--target=application", "--force-update", str(fw)]
        run(cmd, timeout=60)
        time.sleep(2.5)
        if enum_hid_paths(0x28DE, 0x2301):
            run([str(lwu), "-Bw3", hwid], timeout=15)
            time.sleep(3.0)

    if len(enum_hid_paths(0x28DE, 0x2300)) >= 4:
        safe_cfg = build_safe_config_from_live(lhc, target)
        run([str(lhc)], input_txt=f"uploadconfig {safe_cfg}\nquit\n", timeout=20)
        time.sleep(0.5)
        h3 = open_rw(enum_hid_paths(0x28DE, 0x2300)[3])
        try:
            send_cli_chunked(h3, "reset", 0.3)
        finally:
            kernel32.CloseHandle(h3)
        time.sleep(3.5)

    show_status(lwu)


def main() -> int:
    ap = argparse.ArgumentParser(description="Safe official Valve-signed firmware switcher for Pimax Sword")
    ap.add_argument("--status", action="store_true", help="Show live firmware/HWID/battery status")
    ap.add_argument("--to", choices=["2018-11-09", "2018-05-18"], help="Switch official signed app profile")
    ap.add_argument("--restore-fpga", action="store_true", help="Restore exact factory iCE40 v2.19 FPGA")
    ap.add_argument("--serial", default=None, help="Controller serial (auto-detected from MI_03 info if omitted)")
    args = ap.parse_args()

    svr = find_steamvr()
    lwu = svr / r"tools\lighthouse\bin\win32\lighthouse_watchman_update.exe"
    fw_fpga = svr / r"tools\lighthouse\firmware\watchman_v3\watchmanv3_fpga_20180123_v2_19.fw"

    if args.restore_fpga:
        sn = args.serial or detect_serial()
        cmd = [str(lwu)] + (["-s", sn] if sn else []) + ["--target=ice40", "--force-update", str(fw_fpga)]
        run(cmd, timeout=60)
        time.sleep(2.5)
        show_status(lwu)
        return 0
    if args.to:
        migrate_to(args.to, args.serial)
        return 0
    show_status(lwu)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
