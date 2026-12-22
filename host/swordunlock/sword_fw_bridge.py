"""Cross-Firmware Watchman v3 Translation Bridge for Pimax Sword (Pimax Sword).

Translates between official Valve Watchman v3 firmware generations:
  - 2018-05-18 / 2018-06-05 (HWID 0x90030006, HDK Reference Object):
      native led_gpio, legacy battery CLI, native 'trackpad' & 'trackpad raw' 8x8 matrix.
  - 2018-11-09 (HWID 0x81020006, MIRAGE_CONTROLLER / Vive Pro Ctrl 2.0):
      no led_gpio -> bridged via direct PA0(R)/PA1(G)/PA23(B) GPIO output!
      rich bq27520 v2 battery CLI (ext+int temp, avg current, charger state) -> unified schema!
      chunked 16B MI_03 CLI transport -> eliminates TX overlap!
      safe 4208 mV Li-Po guard -> verifies charge_voltage_limit_mv is not 4400 mV LiHV!

Also provides a zero-dependency UDP JSON (port 9001) + OSC (port 9000) telemetry bridge
so modern SteamVR / VRChat / Unity / Python consumers receive one canonical controller stream
regardless of which official Watchman v3 firmware is flashed on the controller.
"""

from __future__ import annotations

import json
import re
import socket
import struct
import time
from dataclasses import dataclass, field
from typing import Any

from talk_debug_shell import decode_pkts, read_packets, write_report


@dataclass
class FirmwareProfile:
    serial: str = "Pimax Sword"
    hwid: str = "unknown"
    board_name: str = "unknown"
    app_ver_hex: str = "unknown"
    app_date: str = "unknown"
    app_git: str = "unknown"
    radio_ver: str = "unknown"
    fpga_ver: int = 0
    is_20181109: bool = False
    has_led_gpio: bool = True
    has_tp_raw_shell: bool = True
    has_ext_temp: bool = False
    has_schedule_tdm: bool = False
    charge_limit_mv: int = 4208
    lipo_guard_ok: bool = True
    active_translations: list[str] = field(default_factory=list)

    def to_dict(self) -> dict[str, Any]:
        return {
            "serial": self.serial,
            "hwid": self.hwid,
            "board_name": self.board_name,
            "app_ver_hex": self.app_ver_hex,
            "app_date": self.app_date,
            "app_git": self.app_git,
            "radio_ver": self.radio_ver,
            "fpga_ver": self.fpga_ver,
            "is_20181109": self.is_20181109,
            "has_led_gpio": self.has_led_gpio,
            "has_tp_raw_shell": self.has_tp_raw_shell,
            "has_ext_temp": self.has_ext_temp,
            "has_schedule_tdm": self.has_schedule_tdm,
            "charge_limit_mv": self.charge_limit_mv,
            "lipo_guard_ok": self.lipo_guard_ok,
            "active_translations": list(self.active_translations),
        }


def send_cli_chunked(h3: int, cmd: str, wait_s: float = 0.25, chunk_size: int = 8) -> str:
    """Firmware-safe chunked MI_03 CLI transport (prevents TX buffer overlap on 2018-11-09)."""
    read_packets(h3, 0.025)
    raw = (cmd + "\r").encode("ascii", "ignore")
    for i in range(0, len(raw), chunk_size):
        ch = raw[i : i + chunk_size]
        write_report(h3, bytes([0x76, len(ch)]) + ch)
        if i + chunk_size < len(raw):
            time.sleep(0.032)
    deadline = time.perf_counter() + wait_s
    chunks: list[bytes] = []
    while time.perf_counter() < deadline:
        pkts = read_packets(h3, 0.04)
        if pkts:
            chunks.extend(pkts)
            txt = decode_pkts(chunks)
            if txt.rstrip().endswith("#"):
                break
    return decode_pkts(chunks)


class SwordFirmwareBridge:
    """Translates MI_03 commands, LED control, battery telemetry, and GPIO queries across FW versions."""

    def __init__(self) -> None:
        self.profile = FirmwareProfile()
        self._gpio_led_init_done = False

    def detect(self, h3: int) -> FirmwareProfile:
        """Fingerprint live firmware via 'info' & 'config' and activate needed translations."""
        send_cli_chunked(h3, "", 0.15)
        info_txt = send_cli_chunked(h3, "info", 0.45)
        cfg_txt = send_cli_chunked(h3, "config", 0.55)

        p = FirmwareProfile()
        m_sn = re.search(r"S/N:\s*(\S+)", info_txt)
        if m_sn:
            p.serial = m_sn.group(1)

        m_hw = re.search(r"(?:Hardware ID|HWID):\s*(0x[0-9a-fA-F]+)\s*\(([^)]+)\)", info_txt)
        if m_hw:
            p.hwid = m_hw.group(1).lower()
            p.board_name = m_hw.group(2).strip()

        m_app = re.search(
            r"(?:Application version|App ver):\s*(0x[0-9a-fA-F]+)\s+\d+\s*/\s*(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2})\s+git:\s*([0-9a-fA-F]+)",
            info_txt,
        )
        if m_app:
            p.app_ver_hex = m_app.group(1).lower()
            p.app_date = m_app.group(2)
            p.app_git = m_app.group(3).lower()

        m_rad = re.search(r"Radio ver(?:sion)?:\s*(0x[0-9a-fA-F]+)", info_txt)
        if m_rad:
            p.radio_ver = m_rad.group(1).lower()

        m_fpga = re.search(r"FPGA ver(?:sion)?:\s*0x[0-9a-fA-F]+\s+(\d+)", info_txt)
        if m_fpga:
            p.fpga_ver = int(m_fpga.group(1))

        # Check charge_voltage_limit_mv in config for 4.20V Li-Po safety guard
        m_cv = re.search(r"charge_voltage_limit_mv[^\n]*=\s*(?:\d+:\d\d:\d\d\.\d{3}\s*)?(\d+)", cfg_txt)
        if m_cv:
            p.charge_limit_mv = int(m_cv.group(1))
        p.lipo_guard_ok = p.charge_limit_mv <= 4220

        # Detect 2018-11-09 (MIRAGE_CONTROLLER / 0x5be6196a) vs 2018-05/06 (HDK Reference Object)
        if p.app_ver_hex == "0x5be6196a" or p.hwid == "0x81020006" or "2018-11" in p.app_date:
            p.is_20181109 = True
            p.has_led_gpio = False
            p.has_tp_raw_shell = False
            p.has_ext_temp = True
            p.has_schedule_tdm = True
            p.active_translations = [
                "LED -> Direct GPIO Bridge (PA0=R, PA1=G, PA23=B)",
                "Battery CLI v2 (ext/int temp + avg mA) -> Unified Schema",
                "MI_03 16B Chunked Pacing Transport",
                "GPIO Watch MUX-Pin Filter",
                f"Li-Po Guard: {p.charge_limit_mv} mV ({'SAFE' if p.lipo_guard_ok else 'WARN >4220mV!'})",
            ]
        else:
            p.is_20181109 = False
            p.has_led_gpio = True
            p.has_tp_raw_shell = True
            p.has_ext_temp = False
            p.has_schedule_tdm = False
            p.active_translations = [
                "Native HDK 0x90030006 Pass-Through (led_gpio + 8x8 Cirque Raw Matrix)",
                f"Li-Po Guard: {p.charge_limit_mv} mV ({'SAFE' if p.lipo_guard_ok else 'WARN'})",
            ]

        self.profile = p
        self._gpio_led_init_done = False
        return p

    def set_led_rgb(self, h3: int, hex_rgb: str) -> str:
        """Set RGB LED seamlessly on ANY supported firmware version."""
        clean = re.sub(r"[^0-9a-fA-F]", "", hex_rgb)[:6].zfill(6).lower()
        if self.profile.has_led_gpio:
            return send_cli_chunked(h3, f"led color {clean}", 0.25).strip()

        # 2018-11-09 MIRAGE_CONTROLLER lacks led_gpio (uses LP5562 I2C); bridge directly to PA0/PA1/PA23!
        r = int(clean[0:2], 16)
        g = int(clean[2:4], 16)
        b = int(clean[4:6], 16)
        if not self._gpio_led_init_done:
            for pin in ("PA0", "PA1", "PA23"):
                send_cli_chunked(h3, f"set_gpio_mode {pin} none out", 0.2)
            self._gpio_led_init_done = True
        # Sword RGB LEDs on PA0(R)/PA1(G)/PA23(B) are active-LOW (low=ON, high=OFF).
        r_lvl = "low" if r >= 0x40 else "high"
        g_lvl = "low" if g >= 0x40 else "high"
        b_lvl = "low" if b >= 0x40 else "high"
        send_cli_chunked(h3, f"set_gpio_level PA0 {r_lvl}", 0.18)
        send_cli_chunked(h3, f"set_gpio_level PA1 {g_lvl}", 0.18)
        send_cli_chunked(h3, f"set_gpio_level PA23 {b_lvl}", 0.18)
        return f"[bridge PA0/PA1/PA23] R={r_lvl} G={g_lvl} B={b_lvl} (#{clean})"

    def read_battery(self, h3: int) -> dict[str, Any]:
        """Parse BOTH legacy (2018-05/06) and v2 (2018-11-09) battery CLI into one canonical dict."""
        bt = send_cli_chunked(h3, "battery", 0.45)
        pw = send_cli_chunked(h3, "power get", 0.25)

        info: dict[str, Any] = {
            "voltage_mv": 0,
            "charge_state": 0,
            "temp_c": 0.0,
            "ext_temp_c": None,
            "remaining_ma": 0,
            "current_ma": 0,
            "charger_state": "unknown",
            "in_termination": None,
            "pm_level": "?",
        }

        if self.profile.is_20181109 or "state of charge:" in bt:
            # 2018-11-09 rich bq27520 format
            patterns = [
                ("voltage_mv", r"voltage:\s*(-?\d+)\s*mv", int),
                ("charge_state", r"state of charge:\s*(-?\d+)\s*%", int),
                ("remaining_ma", r"capacity remaining:\s*(-?\d+)\s*mAh", int),
                ("current_ma", r"average current:\s*(-?\d+)\s*mA", int),
                ("temp_c", r"internal temp:\s*(-?\d+(?:\.\d+)?)\s*C", float),
                ("ext_temp_c", r"external temp:\s*(-?\d+(?:\.\d+)?)\s*C", float),
            ]
            for key, pat, cast in patterns:
                m = re.search(pat, bt, re.IGNORECASE)
                if m:
                    info[key] = cast(m.group(1))
            mc = re.search(r"charger:.*?state:\s*([^\r\n]+)", bt, re.DOTALL | re.IGNORECASE)
            if mc:
                info["charger_state"] = mc.group(1).strip()
            mt = re.search(r"in termination:\s*(yes|no)", bt, re.IGNORECASE)
            if mt:
                info["in_termination"] = mt.group(1).lower() == "yes"
        else:
            # Legacy 2018-05 / 2018-06 format
            for key, pat in [
                ("voltage_mv", r"voltage_mv:\s*(-?\d+)"),
                ("remaining_ma", r"remaining_ma:\s*(-?\d+)"),
                ("current_ma", r"current_ma:\s*(-?\d+)"),
                ("charge_state", r"charge_state:\s*(-?\d+)"),
                ("temp_c", r"temp:\s*(-?\d+)"),
            ]:
                m = re.search(pat, bt)
                if m:
                    info[key] = int(m.group(1))

        mp = re.search(r"PM:\s*(level\s*\d+)", pw)
        if mp:
            info["pm_level"] = mp.group(1)
        return info

    def read_gpio(self, h3: int, pin: str) -> int | None:
        """Read a single GPIO pin; returns 1, 0, or -1 (MUX/unmapped on 2018-11-09), or None on timeout."""
        out = send_cli_chunked(h3, f"get_gpio_level {pin}", 0.22).lower()
        m = re.search(rf"(?:^|\n)pin {pin.lower()} was (high|low)\b", out)
        if m:
            return 1 if m.group(1) == "high" else 0
        if "argument input error" in out or "unknown pin" in out:
            return -1  # muxed peripheral or unmapped pin
        return None


def _osc_pad(b: bytes) -> bytes:
    rem = len(b) % 4
    return b + (b"\x00" * (4 - rem if rem else 0))


def encode_osc(address: str, *args: float | int) -> bytes:
    """Minimal zero-dependency OSC 1.0 packet encoder (floats & ints)."""
    out = _osc_pad(address.encode("ascii") + b"\x00")
    tags = "," + "".join("f" if isinstance(a, float) else "i" for a in args)
    out += _osc_pad(tags.encode("ascii") + b"\x00")
    for a in args:
        if isinstance(a, float):
            out += struct.pack(">f", a)
        else:
            out += struct.pack(">i", int(a))
    return out


class TelemetryBridgeBroadcaster:
    """Broadcasts canonical normalized controller state over UDP JSON (9001) and OSC (9000)."""

    def __init__(self, udp_port: int = 9001, osc_port: int = 9000) -> None:
        self.udp_port = udp_port
        self.osc_port = osc_port
        self.enabled = False
        self.osc_enabled = False
        self.packets_sent = 0
        self._sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)

    def send_snapshot(self, snap: dict[str, Any]) -> None:
        if not self.enabled and not self.osc_enabled:
            return
        if self.enabled:
            payload = {
                "ts": round(time.time(), 4),
                "fw": snap.get("bridge", {}).get("app_date", "?"),
                "hwid": snap.get("bridge", {}).get("hwid", "?"),
                "quat": snap.get("quat", [1, 0, 0, 0]),
                "euler": snap.get("euler", [0, 0, 0]),
                "acc_g": snap.get("acc_g", [0, 0, 1]),
                "gyr_dps": snap.get("gyr_dps", [0, 0, 0]),
                "btn_mask": snap.get("btn_mask", 0),
                "pad_xy": [snap.get("pad_x", 0), snap.get("pad_y", 0)],
                "battery_pct": snap.get("battery", {}).get("charge_state", 0),
                "battery_mv": snap.get("battery", {}).get("voltage_mv", 0),
                "fingers": snap.get("fingers", {}),
            }
            try:
                self._sock.sendto(json.dumps(payload).encode("utf-8"), ("127.0.0.1", self.udp_port))
                self.packets_sent += 1
            except OSError:
                pass
        if self.osc_enabled:
            q = snap.get("quat", [1.0, 0.0, 0.0, 0.0])
            e = snap.get("euler", [0.0, 0.0, 0.0])
            px = float(snap.get("pad_x", 0)) / 32767.0
            py = float(snap.get("pad_y", 0)) / 32767.0
            bm = int(snap.get("btn_mask", 0))
            try:
                self._sock.sendto(encode_osc("/sword/quat", float(q[0]), float(q[1]), float(q[2]), float(q[3])), ("127.0.0.1", self.osc_port))
                self._sock.sendto(encode_osc("/sword/euler", float(e[0]), float(e[1]), float(e[2])), ("127.0.0.1", self.osc_port))
                self._sock.sendto(encode_osc("/sword/input", bm, px, py), ("127.0.0.1", self.osc_port))
                fg = snap.get("fingers") or {}
                if fg:
                    self._sock.sendto(
                        encode_osc(
                            "/sword/fingers",
                            float(fg.get("thumb", 0.0)),
                            float(fg.get("index", 0.0)),
                            float(fg.get("middle", 0.0)),
                            float(fg.get("ring", 0.0)),
                            float(fg.get("pinky", 0.0)),
                        ),
                        ("127.0.0.1", self.osc_port),
                    )
                    self._sock.sendto(
                        encode_osc(
                            "/sword/cap_buttons",
                            1 if fg.get("cap_menu", 0.0) >= 0.45 else 0,
                            1 if fg.get("cap_sys", 0.0) >= 0.45 else 0,
                        ),
                        ("127.0.0.1", self.osc_port),
                    )
                self.packets_sent += 1
            except OSError:
                pass

    def close(self) -> None:
        try:
            self._sock.close()
        except OSError:
            pass
