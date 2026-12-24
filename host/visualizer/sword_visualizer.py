"""Live 1000 Hz Pimax Sword Visualizer & USB Reverse-Engineering Lab Server.
Connects directly to Pimax Sword (VID=28DE PID=2300, Debug Config 4 HIDs):
  - MI_00 (0x20): 1000 Hz +/-16G IMU stream -> real-time Mahony AHRS quaternion fusion + oscilloscope
  - MI_02 (65B):  All 5 mapped buttons + trackpad X/Y + full 64-byte live hex diff heatmap + Feature 0x8F haptics
  - MI_03 (0x76): Safe serialized Debug CLI -> RGB LED control, battery fuel gauge, optional 166 Hz raw Trackpad Z
                  stream, optional read-only unassigned GPIO live monitor, and safe shell commands.
Zero external dependencies (Python 3.12 stdlib + Windows HID). Serves http://127.0.0.1:8765.
"""

from __future__ import annotations

import collections
import ctypes
import ctypes.wintypes as wt
import json
import math
import re
import struct
import threading
import time
import zlib
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any

import sys
from pathlib import Path
_PKG_DIR = Path(__file__).resolve().parents[1] / 'swordunlock'
if str(_PKG_DIR) not in sys.path:
    sys.path.insert(0, str(_PKG_DIR))
from probe_sword import (
    INVALID_HANDLE_VALUE,
    OVERLAPPED,
    enum_hid_paths,
    get_feature,
    kernel32,
    open_hid,
)
from dump_full_sword import set_feature
from talk_debug_shell import decode_pkts, open_rw, read_packets, write_report
from sword_fw_bridge import SwordFirmwareBridge, TelemetryBridgeBroadcaster, send_cli_chunked

BASE_DIR = Path(__file__).resolve().parent
HTML_PATH = BASE_DIR / "sword_visualizer.html"
PORT = 8765

# Unassigned / interesting ATSAMG55J19 pins to watch read-only
WATCH_PINS = [
    "PA9", "PA10", "PA18", "PA25", "PA26",
    "PA7", "PA8", "PA16", "PA24", "PA29", "PA30",
    "PB0", "PB1", "PB8", "PB9", "PB15",
]

# Blocked dangerous commands for the interactive safe shell
BLOCKED_CMD_PREFIXES = (
    "wdt", "flash_reset", "user_flash", "shutdown", "set_gpio_level pa20", "set_gpio_mode pa20",
    "set_gpio_level pa21", "set_gpio_mode pa21", "set_gpio_level pa22", "set_gpio_mode pa22",
    "set_gpio_level pb12", "set_gpio_mode pb12", "set_gpio_level pb4", "set_gpio_level pb5",
    "set_gpio_level pb6", "set_gpio_level pb7", "set_gpio_mode pa5", "set_gpio_mode pa6",
)


# Default verified Right Sword (SWORD_MB_R_DVT2) IMU-to-OpenVR rotation vectors (overridden live from onboard Watchman JSON)
DEFAULT_IMU_PLUS_X = [-0.21935553751947223, -0.10911204939182584, 0.9695244382583178]
DEFAULT_IMU_PLUS_Z = [0.9756391774945007, -0.02111220658916535, 0.21836305462256833]


def _vec_norm(v: list[float]) -> list[float]:
    m = math.sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2])
    return [v[0] / m, v[1] / m, v[2] / m] if m > 1e-9 else [0.0, 0.0, 0.0]


def _vec_cross(a: list[float], b: list[float]) -> list[float]:
    return [
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    ]


def build_imu_rot_cols(plus_x: list[float], plus_z: list[float]) -> tuple[list[float], list[float], list[float]]:
    """Build orthonormal R_imu_to_ctrl columns (v_ctrl = ax*px + ay*py + az*pz) from Watchman config JSON."""
    px = _vec_norm([float(x) for x in plus_x])
    pz0 = _vec_norm([float(x) for x in plus_z])
    py = _vec_norm(_vec_cross(pz0, px))
    pz = _vec_norm(_vec_cross(px, py))
    return px, py, pz


def read_onboard_watchman_config(h0_feat: int) -> dict[str, Any] | None:
    """Read the connected controller's own factory Watchman JSON via MI_00 Feature 0x10/0x11."""
    if h0_feat == INVALID_HANDLE_VALUE:
        return None
    r10 = None
    for _ in range(5):
        r10 = get_feature(h0_feat, 0x10, 64)
        if r10 is not None:
            break
        time.sleep(0.01)
    if r10 is None:
        return None
    time.sleep(0.015)
    out = bytearray()
    for step in range(512):
        r11 = None
        for _ in range(5):
            r11 = get_feature(h0_feat, 0x11, 64)
            if r11 is not None:
                break
            time.sleep(0.008)
        if r11 is None:
            return None
        if r11[0] != 0x11:
            if step == 0:
                time.sleep(0.01)
                continue
            return None
        n = r11[1]
        if n == 0:
            break
        out.extend(r11[2 : 2 + n])
        time.sleep(0.003)
    if not out:
        return None
    try:
        return json.loads(zlib.decompress(bytes(out)).decode("utf-8", errors="replace"))
    except Exception:
        return None


def parse_imu_cal(cfg: dict[str, Any] | None) -> dict[str, Any]:
    imu = (cfg or {}).get("imu", {})
    px = imu.get("plus_x", DEFAULT_IMU_PLUS_X)
    pz = imu.get("plus_z", DEFAULT_IMU_PLUS_Z)
    return {
        "acc_bias": imu.get("acc_bias", [0.0, 0.0, 0.0]),
        "acc_scale": imu.get("acc_scale", [1.0, 1.0, 1.0]),
        "gyro_bias": imu.get("gyro_bias", [0.0, 0.0, 0.0]),
        "rot_cols": build_imu_rot_cols(px, pz),
        "role": (cfg or {}).get("tracked_controller_role", "right_hand"),
        "model": (cfg or {}).get("model_number", "Pimax Sword"),
    }


def load_imu_cal() -> dict[str, Any]:
    try:
        cfg = json.loads((BASE_DIR / "sword_config.json").read_text(encoding="utf-8"))
        return parse_imu_cal(cfg)
    except Exception:
        return parse_imu_cal(None)


_RE_COMPACT_G = re.compile(r"(?:^|[\r\n])G ([0-9a-fA-F]{2}) ([0-9a-fA-F]{64}) ([0-9a-fA-F]{2})(?=[ \t]*(?:[\r\n]|$))")
_RE_COMPACT_F = re.compile(
    r"(?:^|[\r\n])F ([0-9a-fA-F]{2}) ([0-9a-fA-F]{64}) ([0-9a-fA-F]{128}) ([0-9a-fA-F]{2})(?=[ \t]*(?:[\r\n]|$))"
)
_RE_COMPACT_P = re.compile(r"(?:^|[\r\n])P ([0-9a-fA-F]{128}) ([0-9a-fA-F]{2})(?=[ \t]*(?:[\r\n]|$))")
_RE_RSTC_SR = re.compile(r"RSTC_SR\s*=\s*0x([0-9a-fA-F]{1,8})(?:\s*\(\s*rsttyp\s*=\s*(\d+)\s*\))?", re.IGNORECASE)
_RE_UNKNOWN_CAPSCAN_SUB = re.compile(r"(?:^|[\r\n])Unknown capscan cmd:[ \t]*([a-zA-Z])(?=[ \t]*(?:[\r\n]|$))")


def is_single_chunk_garbled(cmd: str, text: str) -> bool:
    """Detect Watchman USB RX stale-byte echo garbles (e.g. `ekaudio f` -> `Unknown Command`, `audio fek`)."""
    if not cmd or not text:
        return False
    m_nl = re.search(r"[\r\n]", text)
    if not m_nl:
        return False
    first = text[: m_nl.start()].lstrip("# \t")
    if not first or first == cmd or first.lower().startswith("unknown "):
        return False
    return ("Unknown Command" in text) or ("Unknown capscan cmd:" in text)


def is_unsupported_compact_reply(text: str, sub: str) -> bool:
    """Return True only for an exact, ungarbled capscan v1 refusal (`Unknown capscan cmd: f` / `g`)."""
    m = _RE_UNKNOWN_CAPSCAN_SUB.search(text)
    if not m or m.group(1).lower() != sub.lower():
        return False
    before = text[: m.start()].strip().lstrip("#").strip()
    return before == "" or before.lower() == f"audio {sub.lower()}"


def crc8_smbus(data: bytes) -> int:
    """CRC-8/SMBUS (poly=0x07, init=0x00, no reflect, no xorout), matching capscan audio f/g."""
    crc = 0
    for b in data:
        crc ^= b
        for _ in range(8):
            crc = (((crc << 1) ^ 0x07) & 0xFF) if (crc & 0x80) else ((crc << 1) & 0xFF)
    return crc


def rotate_cirque_cw(raw_grid: list[int]) -> list[int]:
    """Rotate raw 8x8 Cirque SRAM matrix 90 deg CW to match physical controller orientation."""
    grid = [0] * 64
    for r in range(8):
        for c in range(8):
            grid[c * 8 + (7 - r)] = raw_grid[r * 8 + c]
    return grid


def _smooth3x3_norm(grid: list[float]) -> list[float]:
    """3x3 box average normalized by actual neighborhood count (4 corner / 6 edge / 9 interior)."""
    out = [0.0] * 64
    for r in range(8):
        r0 = max(0, r - 1)
        r1 = min(7, r + 1)
        for c in range(8):
            c0 = max(0, c - 1)
            c1 = min(7, c + 1)
            s = 0.0
            n = 0
            for i in range(r0, r1 + 1):
                row = i * 8
                for j in range(c0, c1 + 1):
                    s += grid[row + j]
                    n += 1
            out[r * 8 + c] = s / n
    return out


def _is_negative_stripe(grid: list[float]) -> bool:
    up = sum(v for v in grid if v > 35.0)
    down = sum(-v for v in grid if v < -35.0)
    return down > 250.0 and down > up * 0.65


def _is_alternating_stripe(grid: list[float]) -> bool:
    def sign_flips(means: list[float], thr: float) -> int:
        flips = 0
        prev = means[1] - means[0]
        for i in range(1, 7):
            cur = means[i + 1] - means[i]
            if abs(prev) >= thr and abs(cur) >= thr and prev * cur < 0.0:
                flips += 1
            prev = cur
        return flips

    rf = [sum(grid[r * 8 + c] for c in range(8)) / 8.0 for r in range(8)]
    rl = [sum(grid[r * 8 + c] for c in range(4)) / 4.0 for r in range(8)]
    rr = [sum(grid[r * 8 + c] for c in range(4, 8)) / 4.0 for r in range(8)]
    cf = [sum(grid[r * 8 + c] for r in range(8)) / 8.0 for c in range(8)]
    return (
        sign_flips(rf, 22.0) >= 2
        or sign_flips(rl, 35.0) >= 2
        or sign_flips(rr, 35.0) >= 2
        or sign_flips(cf, 25.0) >= 2
    )


def _is_diffuse_shift(grid: list[float], sm: list[float]) -> bool:
    pos = sum(1 for v in grid if v > 20.0)
    if pos < 40:
        return False
    s = sorted(grid)
    med = 0.5 * (s[31] + s[32])
    peak = max(sm)
    return med >= 25.0 and (peak - med) < max(35.0, med * 0.75)


def is_cirque_interference(grid: list[int] | list[float]) -> bool:
    """Detect negative-stripe, alternating-row stripe, or diffuse common-mode Cirque EMI frames."""
    if len(grid) != 64:
        return False
    g = [float(v) for v in grid]
    if _is_negative_stripe(g) or _is_alternating_stripe(g):
        return True
    return _is_diffuse_shift(g, _smooth3x3_norm(g))


class PadNoiseGuard:
    """Stateful Cirque 8x8 trackpad noise guard mirroring core/Thumb.cs PadNoiseGuard."""

    CELL_FLOOR = 18.0
    ENTER_PEAK = 24.0
    EXIT_PEAK = 16.0
    ENTER_Z = 45.0
    EXIT_Z = 25.0

    def __init__(self) -> None:
        self.reset()

    def reset(self) -> None:
        self._base: list[float] = [0.0] * 64
        self._has_base = False
        self._base_frames = 0
        self._clean: list[int] = [0] * 64
        self._z = 0.0
        self._cx = 0.0
        self._cy = 0.0
        self._active = False
        self._was_enabled = True
        self._onset = 0
        self._bad_run = 0
        self._z_hist = [0.0, 0.0, 0.0]
        self._z_idx = 0
        self.rejected_frames = 0

    def _adapt_baseline(self, raw: list[int], touching: bool) -> None:
        if touching:
            return
        if not self._has_base:
            return  # the first baseline is only taken by the cold-start check in process()
        self._base_frames += 1
        alpha = 0.25 if self._base_frames <= 6 else 0.04
        for i in range(64):
            self._base[i] += (raw[i] - self._base[i]) * alpha

    def process(self, raw: list[int], touching: bool = False, enabled: bool = True) -> tuple[list[int], float, tuple[float, float], bool]:
        if len(raw) != 64:
            return [0] * 64, 0.0, (0.0, 0.0), False

        if not enabled:
            self._was_enabled = False
            s = sx = sy = 0.0
            for r in range(8):
                for c in range(8):
                    v = 0.0
                    for i in range(max(0, r - 1), min(7, r + 1) + 1):
                        for j in range(max(0, c - 1), min(7, c + 1) + 1):
                            v += raw[i * 8 + j]
                    v /= 9.0
                    if v > 30.0:
                        s += v
                        sx += v * (c - 3.5) / 3.5
                        sy += v * (3.5 - r) / 3.5
            self._clean = list(raw)
            self._z = s
            self._cx, self._cy = (sx / s, sy / s) if s > 0 else (0.0, 0.0)
            self._active = s > self.ENTER_Z
            return self._clean, self._z, (self._cx, self._cy), False

        if not self._was_enabled:
            self._was_enabled = True
            self._active = False
            self._onset = self._bad_run = 0
            self._z = self._cx = self._cy = 0.0
            self._clean = [0] * 64

        raw_d = [float(v) for v in raw]
        raw_sm = _smooth3x3_norm(raw_d)
        if not self._has_base:
            raw_up = sum(v for v in raw_d if v > 35.0)
            raw_dn = sum(-v for v in raw_d if v < -35.0)
            bad_init = (
                touching
                or _is_alternating_stripe(raw_d)
                or _is_diffuse_shift(raw_d, raw_sm)
                or max(raw_sm) >= 35.0
                or raw_dn > 1400.0
                or (raw_dn > 250.0 and raw_up > 35.0 and raw_dn > raw_up * 0.65)
            )
            if not bad_init:
                self._base = list(raw_d)
                self._has_base = True
                self._base_frames = 1

        delta = [raw_d[i] - self._base[i] for i in range(64)]
        sm = _smooth3x3_norm(delta)
        if (
            _is_negative_stripe(delta)
            or _is_alternating_stripe(delta)
            or _is_alternating_stripe(raw_d)
            or _is_diffuse_shift(delta, sm)
        ):
            self.rejected_frames += 1
            self._bad_run += 1
            if not self._active:
                self._onset = 0
                self._z = self._cx = self._cy = 0.0
                self._clean = [0] * 64
            elif self._bad_run > 2:
                self._z *= 0.72
                self._clean = [int(round(v * 0.72)) for v in self._clean]
                if self._z < self.EXIT_Z:
                    self._active = False
                    self._onset = 0
                    self._z = self._cx = self._cy = 0.0
                    self._clean = [0] * 64
            return self._clean, self._z, (self._cx, self._cy), True

        self._bad_run = 0
        peak = max(sm)
        z_raw = sx = sy = 0.0
        for r in range(8):
            for c in range(8):
                e = sm[r * 8 + c] - self.CELL_FLOOR
                if e > 0.0:
                    z_raw += e
                    sx += e * (c - 3.5) / 3.5
                    sy += e * (3.5 - r) / 3.5
        cx, cy = (sx / z_raw, sy / z_raw) if z_raw > 0.0 else (0.0, 0.0)
        # Without a resting baseline (cold start onto diffuse offsets / EMI) raw counts are not a thumb: only a real touch counts.
        has_blob = touching or (self._has_base and peak >= self.ENTER_PEAK and z_raw >= self.ENTER_Z)
        keep_blob = touching or (self._has_base and peak >= self.EXIT_PEAK and z_raw >= self.EXIT_Z)

        if not self._active:
            if has_blob:
                self._onset += 1
                if touching or self._onset >= 2:
                    self._active = True
                    self._z_hist = [z_raw, z_raw, z_raw]
                    self._z_idx = 0
                    self._z = z_raw
                    self._cx, self._cy = cx, cy
                    self._clean = [max(0, int(round(v))) for v in delta]
                else:
                    self._z = self._cx = self._cy = 0.0
                    self._clean = [0] * 64
            else:
                self._onset = 0
                self._adapt_baseline(raw, touching)
                self._z = self._cx = self._cy = 0.0
                self._clean = [0] * 64
        elif keep_blob:
            self._z_hist[self._z_idx] = z_raw
            self._z_idx = (self._z_idx + 1) % 3
            self._z = sorted(self._z_hist)[1]
            self._cx, self._cy = cx, cy
            self._clean = [max(0, int(round(v))) for v in delta]
        else:
            self._active = False
            self._onset = 0
            self._z = self._cx = self._cy = 0.0
            self._clean = [0] * 64
            self._adapt_baseline(raw, touching)

        return self._clean, self._z, (self._cx, self._cy), False


class CapButtonGuard:
    """Index-style Menu (CH4) / System (CH7) cap button noise guard mirroring core/CapButtonGuard.cs:
    grip-leak cancellation, median-of-3, slow adaptive idle baseline + max(dead, 3.2 * idle_rms) noise floor,
    Schmitt hover/contact hysteresis with 2-frame onset, and trackpad (PadTouch/PadClick) mutual exclusion.
    Returns 0 idle, HINT..CONTACT hovering, CONTACT..1 touching.
    """

    HINT = 0.1
    CONTACT = 0.35
    NOISE_GAIN = 3.2
    _MAX_NOISE_DEAD = 22.0
    _INIT_RMS = 4.0

    def __init__(self) -> None:
        self.reset()

    def reset(self) -> None:
        self._hist: list[float] = []
        self._frames = 0
        self._hint_run = 0
        self._contact_run = 0
        self._drift = 0.0
        self._var = self._INIT_RMS * self._INIT_RMS
        self.state = "idle"
        self.dead_zone = 0.0
        self.quiet = True

    @property
    def idle_rms(self) -> float:
        return math.sqrt(self._var)

    def step(self, delta: float, leak: float, dead: float, span: float, pad_active: bool) -> float:
        self._hist = (self._hist + [float(delta)])[-3:]
        h = self._hist
        med = sorted(h)[1] if len(h) == 3 else (min(h) if len(h) == 2 else h[0])
        sig = med - max(0.0, leak)
        x = sig - self._drift
        rms = math.sqrt(self._var)
        dead_eff = min(max(self.NOISE_GAIN * rms, dead), max(dead, self._MAX_NOISE_DEAD))
        rng = max(dead + span - dead_eff, 6.0)
        hint_at = dead_eff + self.HINT * rng
        contact_at = dead_eff + self.CONTACT * rng
        hyst = max(3.0, 1.5 * rms)
        self.dead_zone = dead_eff
        if pad_active:
            self.state = "idle"
            self._hint_run = self._contact_run = 0
            self.quiet = False
            return 0.0
        if self.state == "idle":
            self._hint_run = self._hint_run + 1 if x >= hint_at else 0
            if self._hint_run >= 2:
                self.state = "hover"
        elif self.state == "hover":
            if x < hint_at - hyst:
                self.state = "idle"
        elif x < contact_at - hyst:
            self.state = "idle" if x < hint_at - hyst else "hover"
        if self.state == "contact":
            self._contact_run = 0
        else:
            self._contact_run = self._contact_run + 1 if x >= contact_at else 0
            if self.state == "hover" and self._contact_run >= 2:
                self.state = "contact"
        if self.state != "idle":
            self._hint_run = 0
        gate = max(3.5 * rms, 0.5 * dead_eff)
        self.quiet = self.state == "idle" and self._hint_run == 0 and x < gate
        if self.quiet:
            self._frames += 1
            warm = self._frames <= 20
            e = sig - self._drift
            self._drift += e * (0.1 if warm else (0.03 if e < 0 else 0.01))
            lim = 2.5 * rms + 0.5  # raw (unfiltered) idle noise, winsorized
            r = max(-lim, min(lim, float(delta) - max(0.0, leak) - self._drift))
            self._var += (r * r - self._var) * (0.15 if warm else 0.03)
        elif self.state != "contact":
            self._drift += (sig - self._drift) * 0.001
        u = max(0.0, min(1.0, (x - dead_eff) / rng))
        if self.state == "contact":
            return max(u, self.CONTACT)
        if self.state == "hover":
            return max(self.HINT, min(u, self.CONTACT - 1e-3))
        return 0.0


# Menu / System ranges (dead, span) matching core FingerCal.Dead / DefaultSpan, and built-in grip leak per CH6 count (cap)
CAP_MENU_RANGE = (8.0, 30.0)
CAP_SYS_RANGE = (10.0, 22.0)
CAP_MENU_LEAK = (0.004, 4.0)
CAP_SYS_LEAK = (0.012, 10.0)


def parse_rstc_sr(text: str) -> tuple[int, int] | None:
    """Parse `RSTC_SR=0x... (rsttyp=...)` from `audio info` output."""
    m = _RE_RSTC_SR.search(text)
    if not m:
        return None
    raw = int(m.group(1), 16)
    typ = int(m.group(2)) if m.group(2) is not None else ((raw >> 8) & 7)
    return raw, typ


def parse_compact_g(text: str) -> tuple[int, list[int]] | None:
    """Parse single-chunk `audio g` line and verify CRC-8 over [0x47, seq] + fingers[0..31]."""
    m = _RE_COMPACT_G.search(text)
    if not m:
        return None
    seq = int(m.group(1), 16)
    fingers_bytes = bytes.fromhex(m.group(2))
    want_crc = int(m.group(3), 16)
    if crc8_smbus(bytes([0x47, seq]) + fingers_bytes) != want_crc:
        return None
    return seq, list(struct.unpack("<16H", fingers_bytes))


def parse_compact_f(text: str) -> tuple[int, list[int], list[int]] | None:
    """Parse single-chunk `audio f` line, verify CRC-8 over [0x46, seq] + fingers + pad, restore val*4 & rotate 90 deg CW."""
    m = _RE_COMPACT_F.search(text)
    if not m:
        return None
    seq = int(m.group(1), 16)
    fingers_bytes = bytes.fromhex(m.group(2))
    pad_bytes = bytes.fromhex(m.group(3))
    want_crc = int(m.group(4), 16)
    if crc8_smbus(bytes([0x46, seq]) + fingers_bytes + pad_bytes) != want_crc:
        return None
    raw_grid = [b * 4 for b in struct.unpack("<64b", pad_bytes)]
    return seq, list(struct.unpack("<16H", fingers_bytes)), rotate_cirque_cw(raw_grid)


def parse_compact_p(text: str) -> list[int] | None:
    """Parse single-chunk `audio p` pad-only line, verify CRC-8 over [0x50] + pad, restore val*4 & rotate 90 deg CW."""
    m = _RE_COMPACT_P.search(text)
    if not m:
        return None
    pad_bytes = bytes.fromhex(m.group(1))
    want_crc = int(m.group(2), 16)
    if crc8_smbus(bytes([0x50]) + pad_bytes) != want_crc:
        return None
    raw_grid = [b * 4 for b in struct.unpack("<64b", pad_bytes)]
    return rotate_cirque_cw(raw_grid)


class MahonyAHRS:
    """Lightweight 1000 Hz 6-DOF Mahony quaternion filter in OpenVR +Y-up / -Z-forward controller frame."""

    def __init__(self, kp: float = 1.8, ki: float = 0.02) -> None:
        self.kp = kp
        self.ki = ki
        self.q = [1.0, 0.0, 0.0, 0.0]  # w, x, y, z (body -> OpenVR world, +Y up)
        self.e_int = [0.0, 0.0, 0.0]
        self.yaw_offset = 0.0

    def update(self, gx: float, gy: float, gz: float, ax: float, ay: float, az: float, dt: float) -> None:
        if dt <= 0.0 or dt > 0.1:
            dt = 0.001
        qw, qx, qy, qz = self.q
        norm = math.sqrt(ax * ax + ay * ay + az * az)
        if 0.25 < norm < 4.0:
            inv = 1.0 / norm
            ax *= inv
            ay *= inv
            az *= inv
            # Estimated world UP (+Y) expressed in body frame = row 1 of R(q)
            vx = 2.0 * (qx * qy + qw * qz)
            vy = 1.0 - 2.0 * (qx * qx + qz * qz)
            vz = 2.0 * (qy * qz - qw * qx)
            ex = ay * vz - az * vy
            ey = az * vx - ax * vz
            ez = ax * vy - ay * vx
            if self.ki > 0.0:
                self.e_int[0] += ex * self.ki * dt
                self.e_int[1] += ey * self.ki * dt
                self.e_int[2] += ez * self.ki * dt
                gx += self.e_int[0]
                gy += self.e_int[1]
                gz += self.e_int[2]
            gx += self.kp * ex
            gy += self.kp * ey
            gz += self.kp * ez

        half_dt = 0.5 * dt
        dw = (-qx * gx - qy * gy - qz * gz) * half_dt
        dx = (qw * gx + qy * gz - qz * gy) * half_dt
        dy = (qw * gy - qx * gz + qz * gx) * half_dt
        dz = (qw * gz + qx * gy - qy * gx) * half_dt
        qw += dw
        qx += dx
        qy += dy
        qz += dz
        qnorm = math.sqrt(qw * qw + qx * qx + qy * qy + qz * qz)
        if qnorm > 0.0:
            invq = 1.0 / qnorm
            self.q = [qw * invq, qx * invq, qy * invq, qz * invq]

    def display_quat(self) -> list[float]:
        """Return quaternion with yaw_offset removed about world +Y."""
        w, x, y, z = self.q
        if abs(self.yaw_offset) < 1e-6:
            return [w, x, y, z]
        hy = -0.5 * self.yaw_offset
        cy, sy = math.cos(hy), math.sin(hy)
        # Left-multiply by q_yaw = [cy, 0, sy, 0]
        return [
            cy * w - sy * y,
            cy * x + sy * z,
            cy * y + sy * w,
            cy * z - sy * x,
        ]

    def euler_deg(self) -> tuple[float, float, float]:
        """Return (roll_deg, pitch_deg, yaw_deg) in OpenVR +Y-up / -Z-forward frame."""
        w, x, y, z = self.display_quat()
        sinp = max(-1.0, min(1.0, 2.0 * (w * x - y * z)))
        pitch = math.asin(sinp)
        yaw = math.atan2(2.0 * (w * y + x * z), 1.0 - 2.0 * (x * x + y * y))
        roll = math.atan2(2.0 * (w * z + x * y), 1.0 - 2.0 * (x * x + z * z))
        return (math.degrees(roll), math.degrees(pitch), math.degrees(yaw))

    def zero_yaw(self) -> None:
        w, x, y, z = self.q
        self.yaw_offset = math.atan2(2.0 * (w * y + x * z), 1.0 - 2.0 * (x * x + y * y))


class SwordLiveState:
    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.mi03_lock = threading.Lock()
        self.cal = load_imu_cal()
        self.ahrs = MahonyAHRS()
        self.stop_ev = threading.Event()

        # Connection
        self.connected = False
        self.hid_count = 0
        self.paths: list[str] = []
        self.h0_feat: int = INVALID_HANDLE_VALUE
        self.h2_feat: int = INVALID_HANDLE_VALUE
        self.h3: int = INVALID_HANDLE_VALUE
        self.fpga_lock = threading.Lock()

        # IMU telemetry (1000 Hz, +/-16 G, +/-2000 dps)
        self.acc_g = [0.0, 0.0, 1.0]
        self.gyr_dps = [0.0, 0.0, 0.0]
        self.acc_mag = 1.0
        self.peak_g = 1.0
        self.peak_dps = 0.0
        self.imu_hz = 0.0
        self.imu_total = 0
        self.imu_drops = 0
        self.wave = collections.deque(maxlen=120)  # ~120 decimated points for live scope

        # MI_02 controller state
        self.btn_mask = 0
        self.trig_byte = 0
        self.pad_x = 0
        self.pad_y = 0
        self.mi02_count = 0
        self.mi02_last = bytearray(64)
        self.mi02_prev_by_type: dict[int, bytes] = {}
        self.mi02_ever_nz = [0] * 64  # count of times each byte 0..63 was non-zero
        self.mi02_hidden_hits: list[str] = []  # any non-zero in bytes 24..63!
        self.mi02_diff_log = collections.deque(maxlen=25)
        self.mi02_log_path = BASE_DIR / "mi02_live_diff.log"
        self.mi02_log_path.write_text("# Live MI_02 byte-diff log\n", encoding="utf-8")

        # Trackpad raw Z & 8x8 Cirque 1CA037 Rushmore 2D Matrix (live SRAM peek on 2018-11-09 or CLI on 2018-05-18)
        self.tp_stream_enabled = False
        self.tp_matrix_enabled = False
        self.thumb_hover_enabled = True  # user-toggleable analog thumb hover via Cirque 8x8 capacitance
        self.pad_noise_guard_enabled = True
        self._pad_guard = PadNoiseGuard()
        self.pad_hover_xy = [0.0, 0.0]
        self.tp_z = 0
        self.tp_touch_raw = 0
        self.tp_z_hist = collections.deque(maxlen=120)
        self.tp_lines = 0
        self.tp_matrix = [0] * 64
        self.tp_matrix_frames = 0
        self.tp_matrix_sum = 0
        self.tp_matrix_max = 0
        self.tp_matrix_peaks = 0

        # GPIO watcher (optional MI_03 read-only poll, strict regex + raw log)
        self.gpio_watch_enabled = False
        self.gpios: dict[str, int] = {}
        self.gpio_changes: dict[str, int] = {}
        self.gpio_events: collections.deque = collections.deque(maxlen=8)
        self.gpio_log_path = BASE_DIR / "gpio_watch_raw.log"

        # Live iCE40HX8K FPGA tap (MI_00 Feature 0x0A/0x0B — zero MI_03 contention!)
        self.fpga_poll_enabled = False
        self.fpga: dict[str, Any] = {
            "ver": 0,
            "proto": 0,
            "caps": 0,
            "dir": 0,
            "in": 0,
            "out": 0,
            "r7f": 0,
            "clk48": 0,
            "pd": [0, 0, 0, 0, 0, 0],
            "fg_changes": [0] * 10,
            "polls": 0,
        }
        self._fpga_prev_in: int | None = None

        # Live ATtiny1617 16-ch Capacitive Finger Tracking (via nRF52832 P0.23/P0.24 UART0 bridge!)
        self.attiny_cap_enabled = False
        self.attiny_cap_guard = 1  # default to floating guard (1.2x-2.25x higher Ring/Pinky SNR)
        self.attiny_cap_raw: list[int] = [0] * 16
        self.attiny_cap_base: list[float] = [0.0] * 16
        self.attiny_cap_frames = 0
        self.attiny_cap_status = "Idle (toggle ON once CAP1617v1 is flashed)"
        self._attiny_tx_primed = False
        self._attiny_guard_synced = False
        self.capscan_compact = False
        self.last_rstc_sr: str | None = None
        self._menu_guard = CapButtonGuard()
        self._sys_guard = CapButtonGuard()
        self.cap_menu = 0.0
        self.cap_sys = 0.0

        # Battery / status + Cross-Firmware Translation Bridge
        self.bridge = SwordFirmwareBridge()
        self.broadcaster = TelemetryBridgeBroadcaster(udp_port=9001, osc_port=9000)
        self.battery: dict[str, Any] = {
            "voltage_mv": 0,
            "charge_state": 0,
            "temp_c": 0,
            "ext_temp_c": None,
            "remaining_ma": 0,
            "current_ma": 0,
            "charger_state": "unknown",
            "in_termination": None,
            "pm_level": "?",
        }
        self.led_hex = "00ff00"
        self.last_log = "Initializing..."

    def start(self) -> None:
        self.paths = enum_hid_paths(0x28DE, 0x2300)
        self.hid_count = len(self.paths)
        if self.hid_count < 4:
            self.last_log = f"Expected 4 HIDs (Debug Config), found {self.hid_count}"
            return
        self.connected = True
        self.h0_feat = open_hid(self.paths[0], overlapped=False)
        self.h2_feat = open_hid(self.paths[2], overlapped=False)
        self.h3 = open_rw(self.paths[3])
        with self.mi03_lock:
            read_packets(self.h3, 0.05)
            write_report(self.h3, bytes([0x76, 1]) + b"\r")
            time.sleep(0.15)
            read_packets(self.h3, 0.1)
            raw_p0 = b"power set 0\r"
            write_report(self.h3, bytes([0x76, len(raw_p0)]) + raw_p0)
            time.sleep(0.4)
            read_packets(self.h3, 0.15)
            prof = self.bridge.detect(self.h3)
            if prof.is_20181109:
                self._detect_capscan_locked()
            # Restore physical green LED (uses PA0/PA1/PA23 GPIO bridge on 2018-11-09!)
            self.bridge.set_led_rgb(self.h3, self.led_hex)
        # Read onboard Watchman JSON AFTER waking PM:0 (retry up to 3x so Left/Right IMU extrinsics always load!)
        for _ in range(3):
            onboard_cfg = read_onboard_watchman_config(self.h0_feat)
            if onboard_cfg:
                self.cal = parse_imu_cal(onboard_cfg)
                break
            time.sleep(0.15)
        self.refresh_battery()
        self.refresh_fpga(once_static=True)
        rstc_note = f" | {self.last_rstc_sr}" if self.last_rstc_sr else ""
        cap_note = " | compact audio f/g" if self.capscan_compact else ""
        self.last_log = (
            f"Connected to {prof.serial} ({self.cal.get('role', '?')}) | FW {prof.app_date[:10]} ({prof.app_ver_hex}) | "
            f"HWID {prof.hwid} ({prof.board_name}){cap_note}{rstc_note} | Bridge Active"
        )

        threading.Thread(target=self._imu_loop, daemon=True, name="imu-1000hz").start()
        threading.Thread(target=self._mi02_loop, daemon=True, name="mi02-ctrl").start()
        threading.Thread(target=self._mi03_bg_loop, daemon=True, name="mi03-bg").start()
        threading.Thread(target=self._fpga_loop, daemon=True, name="fpga-tap").start()
        threading.Thread(target=self._bridge_tx_loop, daemon=True, name="bridge-tx").start()

    def stop(self) -> None:
        self.stop_ev.set()
        self.broadcaster.close()
        time.sleep(0.15)
        with self.mi03_lock:
            if self.tp_stream_enabled and self.h3 != INVALID_HANDLE_VALUE:
                try:
                    send_cli_chunked(self.h3, "trackpad", 0.2)
                except Exception:
                    pass
                self.tp_stream_enabled = False
            if self.tp_matrix_enabled and self.h3 != INVALID_HANDLE_VALUE:
                try:
                    write_report(self.h3, bytes([0x76, 13]) + b"trackpad raw\r")
                    time.sleep(0.15)
                except Exception:
                    pass
                self.tp_matrix_enabled = False
            if self.h3 != INVALID_HANDLE_VALUE:
                kernel32.CloseHandle(self.h3)
                self.h3 = INVALID_HANDLE_VALUE
        if self.h0_feat != INVALID_HANDLE_VALUE:
            kernel32.CloseHandle(self.h0_feat)
            self.h0_feat = INVALID_HANDLE_VALUE
        if self.h2_feat != INVALID_HANDLE_VALUE:
            kernel32.CloseHandle(self.h2_feat)
            self.h2_feat = INVALID_HANDLE_VALUE

    def _imu_loop(self) -> None:
        h0 = open_rw(self.paths[0])
        if h0 == INVALID_HANDLE_VALUE:
            return
        ev = kernel32.CreateEventW(None, True, False, None)
        last_seq: int | None = None
        last_ts: int | None = None
        rate_t0 = time.perf_counter()
        rate_cnt = 0
        decim = 0
        acc_scale_lsb = 1.0 / 2048.0  # +/-16 G (AccelRangeMode:3)
        gyr_scale_lsb = 2000.0 / 32768.0  # +/-2000 dps (GyroRangeMode:3)
        ab = self.cal["acc_bias"]
        asc = self.cal["acc_scale"]
        gb = self.cal["gyro_bias"]
        try:
            while not self.stop_ev.is_set():
                buf = (ctypes.c_ubyte * 64)()
                ov = OVERLAPPED()
                ov.hEvent = ev
                kernel32.ResetEvent(ev)
                got = wt.DWORD(0)
                ok = kernel32.ReadFile(h0, buf, 64, ctypes.byref(got), ctypes.byref(ov))
                err = kernel32.GetLastError()
                if not ok and err == 997:
                    w = kernel32.WaitForSingleObject(ev, 200)
                    if w == 0:
                        ok = bool(kernel32.GetOverlappedResult(h0, ctypes.byref(ov), ctypes.byref(got), False))
                    else:
                        kernel32.CancelIoEx(h0, ctypes.byref(ov))
                        kernel32.GetOverlappedResult(h0, ctypes.byref(ov), ctypes.byref(got), True)
                        continue
                if not ok or got.value < 52 or buf[0] != 0x20:
                    continue
                pkt = bytes(buf[:52])
                # 3 slots at +1, +18, +35 (each 17B: <hhhhhhIB)
                slots = []
                for s in range(3):
                    off = 1 + s * 17
                    ax, ay, az, gx, gy, gz, ts, seq = struct.unpack_from("<hhhhhhIB", pkt, off)
                    slots.append((seq, ts, ax, ay, az, gx, gy, gz))
                # Pick newest sample(s) relative to last_seq
                if last_seq is None:
                    # Pick slot with highest timestamp (handling 32-bit wrap via pairwise diff)
                    best = max(slots, key=lambda x: x[1])
                    new_samples = [best]
                else:
                    # Find any slot with forward sequence delta 1..8
                    fwd = []
                    for item in slots:
                        dseq = (item[0] - last_seq) & 0xFF
                        if 1 <= dseq <= 8:
                            fwd.append((dseq, item))
                    fwd.sort(key=lambda x: x[0])
                    new_samples = [x[1] for x in fwd]

                for seq, ts, ax_r, ay_r, az_r, gx_r, gy_r, gz_r in new_samples:
                    if last_seq is not None:
                        dseq = (seq - last_seq) & 0xFF
                        if dseq > 1:
                            with self.lock:
                                self.imu_drops += dseq - 1
                    dt = 0.001
                    if last_ts is not None:
                        dts = (ts - last_ts) & 0xFFFFFFFF
                        if 1000 < dts < 4_800_000:
                            dt = dts / 48_000_000.0
                    last_seq = seq
                    last_ts = ts

                    # Convert to physical G & deg/s in raw IMU frame, then rotate via factory R_imu_to_ctrl into OpenVR (+Y up, -Z fwd)
                    ax_i = (ax_r * acc_scale_lsb) * asc[0] - ab[0] / 9.80665
                    ay_i = (ay_r * acc_scale_lsb) * asc[1] - ab[1] / 9.80665
                    az_i = (az_r * acc_scale_lsb) * asc[2] - ab[2] / 9.80665
                    gx_i = gx_r * gyr_scale_lsb - math.degrees(gb[0])
                    gy_i = gy_r * gyr_scale_lsb - math.degrees(gb[1])
                    gz_i = gz_r * gyr_scale_lsb - math.degrees(gb[2])

                    px, py, pz = self.cal["rot_cols"]
                    ax = px[0] * ax_i + py[0] * ay_i + pz[0] * az_i
                    ay = px[1] * ax_i + py[1] * ay_i + pz[1] * az_i
                    az = px[2] * ax_i + py[2] * ay_i + pz[2] * az_i
                    gx_d = px[0] * gx_i + py[0] * gy_i + pz[0] * gz_i
                    gy_d = px[1] * gx_i + py[1] * gy_i + pz[1] * gz_i
                    gz_d = px[2] * gx_i + py[2] * gy_i + pz[2] * gz_i

                    self.ahrs.update(
                        math.radians(gx_d), math.radians(gy_d), math.radians(gz_d),
                        ax, ay, az, dt,
                    )
                    amag = math.sqrt(ax * ax + ay * ay + az * az)
                    gmag = math.sqrt(gx_d * gx_d + gy_d * gy_d + gz_d * gz_d)

                    rate_cnt += 1
                    decim += 1
                    now = time.perf_counter()
                    with self.lock:
                        self.acc_g = [ax, ay, az]
                        self.gyr_dps = [gx_d, gy_d, gz_d]
                        self.acc_mag = amag
                        if amag > self.peak_g:
                            self.peak_g = amag
                        if gmag > self.peak_dps:
                            self.peak_dps = gmag
                        self.imu_total += 1
                        if decim >= 16:  # ~62 Hz waveform feed
                            decim = 0
                            self.wave.append([
                                round(ax, 3), round(ay, 3), round(az, 3),
                                round(gx_d, 1), round(gy_d, 1), round(gz_d, 1),
                            ])
                        if now - rate_t0 >= 0.5:
                            self.imu_hz = rate_cnt / (now - rate_t0)
                            rate_t0 = now
                            rate_cnt = 0
        finally:
            kernel32.CloseHandle(ev)
            kernel32.CloseHandle(h0)

    def _mi02_loop(self) -> None:
        h2 = open_hid(self.paths[2], overlapped=True)
        if h2 == INVALID_HANDLE_VALUE:
            return
        ev = kernel32.CreateEventW(None, True, False, None)
        try:
            while not self.stop_ev.is_set():
                buf = (ctypes.c_ubyte * 65)()
                ov = OVERLAPPED()
                ov.hEvent = ev
                kernel32.ResetEvent(ev)
                got = wt.DWORD(0)
                ok = kernel32.ReadFile(h2, buf, 65, ctypes.byref(got), ctypes.byref(ov))
                err = kernel32.GetLastError()
                if not ok and err == 997:
                    w = kernel32.WaitForSingleObject(ev, 150)
                    if w == 0:
                        ok = bool(kernel32.GetOverlappedResult(h2, ctypes.byref(ov), ctypes.byref(got), False))
                    else:
                        kernel32.CancelIoEx(h2, ctypes.byref(ov))
                        kernel32.GetOverlappedResult(h2, ctypes.byref(ov), ctypes.byref(got), True)
                        continue
                if not ok or got.value < 25:
                    continue
                p = bytes(buf[1:65])
                ptype = p[2]
                ts_s = time.strftime("%H:%M:%S")
                log_entry = None
                with self.lock:
                    self.mi02_count += 1
                    self.mi02_last[:] = p
                    for i, b in enumerate(p):
                        if b != 0:
                            self.mi02_ever_nz[i] += 1
                    prev_p = self.mi02_prev_by_type.get(ptype)
                    if prev_p is None:
                        nz = [(i, f"{b:02x}") for i, b in enumerate(p) if b != 0]
                        log_entry = f"{ts_s} [type=0x{ptype:02x} INIT] nz={nz}"
                    else:
                        # Ignore sequence/counter byte 4 on 0x04 battery heartbeats unless other bytes change
                        diffs = [
                            f"b[{i}]:{prev_p[i]:02x}->{p[i]:02x}"
                            for i in range(64)
                            if p[i] != prev_p[i] and not (ptype == 0x04 and i == 4)
                        ]
                        if diffs:
                            log_entry = f"{ts_s} [type=0x{ptype:02x}] " + " ".join(diffs[:12])
                    self.mi02_prev_by_type[ptype] = p
                    if log_entry:
                        self.mi02_diff_log.append(log_entry)
                        try:
                            with self.mi02_log_path.open("a", encoding="utf-8") as fp:
                                fp.write(log_entry + f" | raw={p[:32].hex()}\n")
                        except Exception:
                            pass
                    if ptype == 0x01:
                        self.btn_mask = struct.unpack_from("<I", p, 8)[0]
                        self.trig_byte = p[12]
                        raw_px, raw_py = struct.unpack_from("<hh", p, 20)
                        # Hardware-verified 90 deg CW rotation of Cirque 1CA037 on Pimax Sword PCB:
                        # TOP -> raw (-X), RIGHT -> raw (+Y) => X_phys = +raw_py, Y_phys = -raw_px
                        self.pad_x = max(-32767, min(32767, raw_py))
                        self.pad_y = max(-32767, min(32767, -raw_px))
                        # Check bytes 24..63 for any unexpected hidden sensor payload!
                        nz_hi = [(i, p[i]) for i in range(24, 64) if p[i] != 0]
                        if nz_hi:
                            msg = f"HIDDEN MI_02 BYTES: {nz_hi}"
                            if len(self.mi02_hidden_hits) < 30:
                                self.mi02_hidden_hits.append(msg)
                    elif ptype == 0x04 and len(p) >= 15:
                        mv = struct.unpack_from("<H", p, 12)[0]
                        if 2500 < mv < 4500:
                            self.battery["voltage_mv"] = mv
                        self.battery["charge_state"] = p[14] & 0x7F
        finally:
            kernel32.CloseHandle(ev)
            kernel32.CloseHandle(h2)

    def _apply_cirque_grid(self, grid: list[int]) -> None:
        """Apply a 90 deg CW rotated 8x8 Cirque matrix through PadNoiseGuard (baseline + EMI + spike filter)."""
        with self.lock:
            touching = bool(self.btn_mask & ((1 << 20) | (1 << 18)))
            guard_on = self.pad_noise_guard_enabled
        clean, hover_z, (hx, hy), rejected = self._pad_guard.process(grid, touching=touching, enabled=guard_on)
        peaks = 0
        for r in range(8):
            for c in range(8):
                v = clean[r * 8 + c]
                if v >= 90:
                    is_pk = True
                    for dr in (-1, 0, 1):
                        for dc in (-1, 0, 1):
                            if dr == 0 and dc == 0:
                                continue
                            nr, nc = r + dr, c + dc
                            if 0 <= nr < 8 and 0 <= nc < 8 and clean[nr * 8 + nc] > v:
                                is_pk = False
                                break
                        if not is_pk:
                            break
                    if is_pk:
                        peaks += 1
        peak_v = max(clean) if clean else 0
        z_int = int(round(hover_z))
        with self.lock:
            self.tp_matrix = clean
            self.tp_matrix_frames += 1
            self.tp_matrix_sum = sum(clean)
            self.tp_matrix_max = peak_v
            self.tp_matrix_peaks = peaks
            self.tp_z = z_int
            self.pad_hover_xy = [round(hx, 3), round(hy, 3)]
            self.tp_touch_raw = 1 if (self.btn_mask & 0x100000) else (2 if hover_z > PadNoiseGuard.ENTER_Z else 0)
            self.tp_lines += 1
            self.tp_z_hist.append(z_int)

    def _poll_cirque_sram_once(self) -> bool:
        """Read live 8x8 processed Cirque 1CA037 capacitance matrix (0x2001AEF4) on legacy 2018-11-09 capscan v1."""
        with self.mi03_lock:
            out = self._attiny_rf_cmd("audio peek 0x2001aef4 32", 0.055)
        words: list[int] = []
        for line in out.splitlines():
            m = re.match(r"^\s*2001a[ef][0-9a-f]{2}:\s+([0-9a-f\s]+)", line.strip(), re.IGNORECASE)
            if m:
                for tok in m.group(1).split():
                    if len(tok) == 8:
                        words.append(int(tok, 16))
        if len(words) < 32:
            return False
        raw_grid: list[int] = []
        for w in words[:32]:
            lo, hi = struct.unpack("<hh", struct.pack("<I", w))
            raw_grid.append(lo)
            raw_grid.append(hi)
        self._apply_cirque_grid(rotate_cirque_cw(raw_grid))
        return True

    def _mi03_bg_loop(self) -> None:
        buf_txt = ""
        mat_buf = ""
        last_gpio_poll = 0.0
        cirque_div = 0
        while not self.stop_ev.is_set():
            want_cirque_sram = self.bridge.profile.is_20181109 and (
                self.tp_matrix_enabled or self.tp_stream_enabled or self.thumb_hover_enabled
            )

            if self.tp_matrix_enabled and not self.bridge.profile.is_20181109:
                with self.mi03_lock:
                    pkts = read_packets(self.h3, 0.04)
                if pkts:
                    mat_buf += decode_pkts(pkts)
                    # Strip Watchman timestamps and extract complete 64-cell 'Trackpad Raw Matrix:' frames
                    if mat_buf.count("Trackpad Raw Matrix:") >= 2:
                        parts = mat_buf.split("Trackpad Raw Matrix:")
                        mat_buf = "Trackpad Raw Matrix:" + parts[-1]
                        for frame_raw in parts[1:-1]:
                            clean = re.sub(r"\d+:\d\d:\d\d\.\d{3}\s*", " ", frame_raw)
                            nums = [int(x) for x in re.findall(r"-?\d+", clean)]
                            if len(nums) >= 64:
                                grid = nums[:64]
                                peaks = 0
                                for r in range(8):
                                    for c in range(8):
                                        v = grid[r * 8 + c]
                                        if v >= 120:
                                            is_pk = True
                                            for dr in (-1, 0, 1):
                                                for dc in (-1, 0, 1):
                                                    if dr == 0 and dc == 0:
                                                        continue
                                                    nr, nc = r + dr, c + dc
                                                    if 0 <= nr < 8 and 0 <= nc < 8 and grid[nr * 8 + nc] > v:
                                                        is_pk = False
                                                        break
                                                if not is_pk:
                                                    break
                                            if is_pk:
                                                peaks += 1
                                with self.lock:
                                    self.tp_matrix = grid
                                    self.tp_matrix_frames += 1
                                    self.tp_matrix_sum = sum(grid)
                                    self.tp_matrix_max = max(grid)
                                    self.tp_matrix_peaks = peaks
                    elif len(mat_buf) > 8192:
                        mat_buf = mat_buf[-2048:]
                continue

            if self.tp_stream_enabled and not self.bridge.profile.is_20181109:
                with self.mi03_lock:
                    pkts = read_packets(self.h3, 0.04)
                if pkts:
                    buf_txt += decode_pkts(pkts)
                    while "\n" in buf_txt:
                        line, buf_txt = buf_txt.split("\n", 1)
                        if "Trackpad:" in line:
                            m = re.search(r"Trackpad:\s*(-?\d+),\s*(-?\d+)\s+(-?\d+)\s+\((\d+)\)", line)
                            if m:
                                x, y, z, tch = map(int, m.groups())
                                with self.lock:
                                    self.tp_z = z
                                    self.tp_touch_raw = tch
                                    self.tp_lines += 1
                                    self.tp_z_hist.append(z)
                continue

            if self.gpio_watch_enabled and (time.perf_counter() - last_gpio_poll) > 0.25:
                last_gpio_poll = time.perf_counter()
                snap: dict[str, int] = {}
                with self.mi03_lock:
                    for pin in WATCH_PINS:
                        if self.stop_ev.is_set() or not self.gpio_watch_enabled:
                            break
                        val = self.bridge.read_gpio(self.h3, pin)
                        if val is not None:
                            snap[pin] = val
                        time.sleep(0.008)
                with self.lock:
                    for pin, val in snap.items():
                        prev = self.gpios.get(pin)
                        if prev is not None and prev >= 0 and val >= 0 and prev != val:
                            self.gpio_changes[pin] = self.gpio_changes.get(pin, 0) + 1
                            ts_s = time.strftime("%H:%M:%S")
                            ev_str = f"{ts_s} {pin}: {prev}->{val}"
                            self.gpio_events.append(ev_str)
                            try:
                                with self.gpio_log_path.open("a", encoding="utf-8") as fp:
                                    fp.write(ev_str + "\n")
                            except Exception:
                                pass
                        self.gpios[pin] = val
                continue

            if self.attiny_cap_enabled or want_cirque_sram:
                if self.capscan_compact and self.attiny_cap_enabled:
                    compact_res = self._poll_compact_once(want_cirque_sram)
                    if compact_res is not None:
                        seq, vals, grid = compact_res
                        with self.lock:
                            self.attiny_cap_raw = vals
                            if self.attiny_cap_frames == 0 or all(b == 0.0 for b in self.attiny_cap_base):
                                self.attiny_cap_base = [float(v) for v in vals]
                            self.attiny_cap_frames += 1
                            self._update_cap_buttons_locked()
                            mode = "F" if grid is not None else "G"
                            self.attiny_cap_status = f"LIVE CAP1617v1 ({mode}) · seq={seq} · frames={self.attiny_cap_frames}"
                        if grid is not None:
                            self._apply_cirque_grid(grid)
                        elif not want_cirque_sram:
                            with self.lock:
                                self.tp_z = 0
                    elif not self.capscan_compact:
                        # Automatically downgraded to legacy capscan v1; next iteration uses legacy path
                        continue
                    else:
                        time.sleep(0.05)
                    continue

                if self.attiny_cap_enabled:
                    frame = self._poll_attiny_cap_once()
                    if frame is not None:
                        seq, vals = frame
                        with self.lock:
                            self.attiny_cap_raw = vals
                            if self.attiny_cap_frames == 0 or all(b == 0.0 for b in self.attiny_cap_base):
                                self.attiny_cap_base = [float(v) for v in vals]
                            self.attiny_cap_frames += 1
                            self._update_cap_buttons_locked()
                            self.attiny_cap_status = f"LIVE CAP1617v1 · seq={seq} · frames={self.attiny_cap_frames}"
                    else:
                        time.sleep(0.1)
                if want_cirque_sram:
                    # Interleave Cirque 8x8 SRAM peek every cycle when matrix/Z active, or every 2nd cycle if only hover
                    cirque_div += 1
                    if (not self.attiny_cap_enabled) or self.tp_matrix_enabled or self.tp_stream_enabled or (cirque_div % 2 == 0):
                        self._poll_cirque_sram_once()
                continue

            time.sleep(0.05)

    def _send_compact_cmd_locked(self, cmd: str, timeout: float = 0.25) -> str:
        """Send a single-chunk (<=8B with CR) command with zero inter-chunk gap, retrying on RX echo garbles. Must hold mi03_lock."""
        raw = (cmd + "\r").encode("ascii")
        txt = ""
        for attempt in range(3):
            read_packets(self.h3, 0.002)
            write_report(self.h3, bytes([0x76, len(raw)]) + raw)
            deadline = time.monotonic() + timeout
            chunks: list[bytes] = []
            txt = ""
            while time.monotonic() < deadline:
                pkts = read_packets(self.h3, 0.015)
                if pkts:
                    chunks.extend(pkts)
                    txt = decode_pkts(chunks)
                    if txt.rstrip().endswith("#"):
                        break
            if attempt < 2 and is_single_chunk_garbled(cmd, txt):
                continue
            return txt
        return txt

    def _detect_capscan_locked(self) -> None:
        """Auto-detect single-chunk `audio f`/`audio g` capability and parse `RSTC_SR` from `audio info`. Must hold mi03_lock."""
        self.capscan_compact = False
        saw_banner = False
        for _ in range(2):
            help_txt = self._send_compact_cmd_locked("audio", 0.35)
            if "|f|g" in help_txt:
                self.capscan_compact = True
                saw_banner = True
                break
            if "CAPSCAN " in help_txt:
                self.capscan_compact = False
                saw_banner = True
                break
        if not saw_banner:
            probe_txt = self._send_compact_cmd_locked("audio g", 0.35)
            if parse_compact_g(probe_txt) is not None or "G ERR" in probe_txt:
                self.capscan_compact = True
        info_txt = send_cli_chunked(self.h3, "audio info", 0.45)
        rstc = parse_rstc_sr(info_txt)
        if rstc is not None:
            raw, typ = rstc
            self.last_rstc_sr = f"RSTC_SR=0x{raw:08x} (rsttyp={typ})"
            print(f"[*] {self.last_rstc_sr}", flush=True)

    def _poll_compact_once(self, want_pad: bool) -> tuple[int, list[int], list[int] | None] | None:
        """Poll fingers (+ optional tear-free 8x8 pad) via single-chunk `audio f` or `audio g`."""
        sub = "f" if want_pad else "g"
        with self.mi03_lock:
            if not self._attiny_guard_synced:
                self._apply_attiny_guard_locked(self.attiny_cap_guard)
            out = self._send_compact_cmd_locked(f"audio {sub}", 0.25)
        if is_unsupported_compact_reply(out, sub):
            self.capscan_compact = False
            return None
        if want_pad:
            parsed_f = parse_compact_f(out)
            if parsed_f is not None:
                return parsed_f
        else:
            parsed_g = parse_compact_g(out)
            if parsed_g is not None:
                seq, vals = parsed_g
                return seq, vals, None
        return None

    def _attiny_rf_cmd(self, cmd: str, wait: float = 0.05) -> str:
        read_packets(self.h3, 0.008)
        raw = (cmd + "\r").encode("ascii")
        # 2018-11-09 MI_03 CLI overlaps chunks if >8B or <30ms apart -> chunk safely at 8B!
        for i in range(0, len(raw), 8):
            ch = raw[i : i + 8]
            write_report(self.h3, bytes([0x76, len(ch)]) + ch)
            if i + 8 < len(raw):
                time.sleep(0.032)
        deadline = time.monotonic() + max(wait + 0.12, 0.16)
        chunks: list[bytes] = []
        if wait > 0.025:
            time.sleep(min(wait, 0.032))
        while time.monotonic() < deadline:
            pkts = read_packets(self.h3, 0.015)
            if pkts:
                chunks.extend(pkts)
                txt = decode_pkts(chunks)
                if txt.rstrip().endswith("#"):
                    return txt
        return decode_pkts(chunks)

    def _attiny_extract_cafe(self, out: str) -> tuple[bytes | None, int, int]:
        m_mb = re.search(r"mbox=(\d+)->(\d+)", out)
        mb0 = int(m_mb.group(1)) if m_mb else -1
        mb1 = int(m_mb.group(2)) if m_mb else -1
        m1 = re.search(r"rx\[0\.\.31\]:((?:\s+[0-9a-f]{2})+)", out)
        m2 = re.search(r"rx\[32\.\.63\]:((?:\s+[0-9a-f]{2})+)", out)
        if m1 and m2:
            raw = bytes.fromhex((m1.group(1) + m2.group(1)).replace(" ", ""))
            idx = raw.find(b"\xca\xfe")
            if idx != -1 and idx + 48 <= len(raw):
                return raw[idx : idx + 48], mb0, mb1
        return None, mb0, mb1

    def _attiny_rf_xfer(self, sub: int, a1: int, a2: int, extra: float = 0.03) -> bytes | None:
        out0 = self._attiny_rf_cmd(f"audio rf {sub} {a1} {a2}", 0.04 + extra)
        b0, mb0, mb1 = self._attiny_extract_cafe(out0)
        if b0 and (mb0 < 0 or mb1 > mb0) and b0[2] == sub:
            return b0
        for _ in range(3):
            out = self._attiny_rf_cmd("audio rf 15 0 0", 0.045 + extra)
            b, _, mb_now = self._attiny_extract_cafe(out)
            if b and (mb0 < 0 or mb_now > mb0) and b[2] == sub:
                return b
            time.sleep(0.025)
        return None

    def _apply_attiny_guard_locked(self, guard: int) -> bool:
        """Send live CAP1617v1 'C' command (N=8, CTRLC=0x12, SAMPCTRL=2, guard=0|1). Must hold mi03_lock."""
        payload = bytes([ord("C"), 8, 0x12, 2, 1 if guard else 0])
        for i, val in enumerate(payload):
            for _ in range(3):
                b = self._attiny_rf_xfer(12, i, val, 0.0)
                if b and b[2] == 12 and b[3] == i and b[4] == val and b[5] == 0xAA:
                    break
        b_rx = self._attiny_rf_xfer(13, len(payload), 0, 0.04)
        self._attiny_tx_primed = False
        if b_rx and b_rx[2] == 13 and b_rx[5] >= 6 and b_rx[8] == 0xAA and b_rx[9] == 0x58:
            self.attiny_cap_guard = 1 if b_rx[13] else 0
            self._attiny_guard_synced = True
            if self.capscan_compact:
                p = self._attiny_rf_xfer(12, 0, ord("S"), 0.0)
                self._attiny_tx_primed = bool(p and p[5] == 0xAA)
            return True
        return False

    def set_attiny_guard(self, floating: bool) -> int:
        g = 1 if floating else 0
        with self.mi03_lock:
            self._apply_attiny_guard_locked(g)
        with self.lock:
            self.attiny_cap_guard = g
            self.attiny_cap_base = [0.0] * 16  # auto re-zero on next frame
            self._menu_guard.reset()
            self._sys_guard.reset()
        return self.attiny_cap_guard

    def _poll_attiny_cap_once(self) -> tuple[int, list[int]] | None:
        with self.mi03_lock:
            if not self._attiny_guard_synced:
                self._apply_attiny_guard_locked(self.attiny_cap_guard)
            if not self._attiny_tx_primed:
                b0 = self._attiny_rf_xfer(12, 0, ord("S"), 0.0)
                if not (b0 and b0[5] == 0xAA):
                    with self.lock:
                        self.attiny_cap_status = "Waiting for nrfscan bridge (audio rf 12)"
                    return None
                self._attiny_tx_primed = True
            b = self._attiny_rf_xfer(13, 1, 0, 0.04)
        if not b:
            return None
        rx = b[8 : 8 + min(b[5], 40)]
        if len(rx) == 37 and rx[0] == 0xAA and rx[1] == 0x55 and rx[3] == 16:
            crc = 0
            for v in rx[:-1]:
                crc ^= v
            if crc == rx[-1]:
                return rx[2], list(struct.unpack_from("<16H", rx, 4))
        with self.lock:
            self.attiny_cap_status = f"No CAP1617v1 frame (rx={len(rx)}B) — run host/swordunlock/flash_capsense.py after battery cycle"
        self._attiny_tx_primed = False
        return None

    def set_attiny_cap(self, enabled: bool) -> bool:
        if enabled:
            if not self.bridge.profile.is_20181109:
                if self.tp_stream_enabled:
                    self.set_trackpad_stream(False)
                if self.tp_matrix_enabled:
                    self.set_trackpad_matrix(False)
            self.gpio_watch_enabled = False
            self._attiny_tx_primed = False
        self.attiny_cap_enabled = bool(enabled)
        if not self.attiny_cap_enabled:
            with self.lock:
                self.attiny_cap_status = "Idle (OFF)"
        return self.attiny_cap_enabled

    def _fpga_rd(self, reg: int) -> int | None:
        if self.h0_feat == INVALID_HANDLE_VALUE:
            return None
        if not set_feature(self.h0_feat, bytes([0x0B, reg & 0x7F, 0x00, 0x00]), 64):
            return None
        time.sleep(0.003)
        for rid in (0x0B, 0x0B, 0x01):
            r = get_feature(self.h0_feat, rid, 64)
            if r and len(r) >= 4 and r[0] == 0x0B and r[1] == (reg & 0x7F):
                return struct.unpack_from("<H", r, 2)[0]
            time.sleep(0.003)
        return None

    def _fpga_wr(self, reg: int, val16: int) -> bool:
        if self.h0_feat == INVALID_HANDLE_VALUE:
            return False
        ok = bool(set_feature(self.h0_feat, struct.pack("<BBH", 0x0A, reg & 0x7F, val16 & 0xFFFF), 64))
        time.sleep(0.004)
        return ok

    def refresh_fpga(self, once_static: bool = False) -> dict[str, Any]:
        with self.fpga_lock:
            snap = dict(self.fpga)
            if once_static:
                v = self._fpga_rd(0x10)
                if v is not None:
                    snap["ver"] = v
                p = self._fpga_rd(0x11)
                if p is not None:
                    snap["proto"] = p
                c = self._fpga_rd(0x12)
                if c is not None:
                    snap["caps"] = c
            d = self._fpga_rd(0x33)
            i = self._fpga_rd(0x34)
            o = self._fpga_rd(0x35)
            r7f = self._fpga_rd(0x7F)
            c_hi = self._fpga_rd(0x00)
            c_lo = self._fpga_rd(0x01)
            pd = [self._fpga_rd(r) or 0 for r in range(0x42, 0x48)]
            if d is not None:
                snap["dir"] = d
            if i is not None:
                if self._fpga_prev_in is not None:
                    diff = (self._fpga_prev_in ^ i) & 0x03FF
                    if diff:
                        ch = list(snap.get("fg_changes", [0] * 10))
                        for b in range(10):
                            if diff & (1 << b):
                                ch[b] += 1
                        snap["fg_changes"] = ch
                self._fpga_prev_in = i
                snap["in"] = i
            if o is not None:
                snap["out"] = o
            if r7f is not None:
                snap["r7f"] = r7f
            if c_hi is not None and c_lo is not None:
                snap["clk48"] = (c_hi << 16) | c_lo
            snap["pd"] = pd
            snap["polls"] = snap.get("polls", 0) + 1
        with self.lock:
            self.fpga = snap
        return snap

    def toggle_fpga_gpio(self, bit: int) -> dict[str, Any]:
        """Safely toggle an FPGA GPIO (FG1..FG9 only; FG0 is LED) as output HIGH/LOW or input."""
        if not (1 <= bit <= 9):
            return self.fpga
        mask = 1 << bit
        with self.fpga_lock:
            d = self._fpga_rd(0x33)
            o = self._fpga_rd(0x35)
            if d is None or o is None:
                return self.fpga
            # Cycle: if currently input -> drive LOW; if out LOW -> drive HIGH; if out HIGH -> input (pull-up)
            if not (d & mask):
                self._fpga_wr(0x35, o & ~mask)
                self._fpga_wr(0x33, d | mask)
            elif not (o & mask):
                self._fpga_wr(0x35, o | mask)
            else:
                self._fpga_wr(0x35, o & ~mask)
                self._fpga_wr(0x33, d & ~mask)
        return self.refresh_fpga()

    def _fpga_loop(self) -> None:
        while not self.stop_ev.is_set():
            if self.fpga_poll_enabled:
                try:
                    self.refresh_fpga()
                except Exception:
                    pass
                time.sleep(0.18)
            else:
                time.sleep(0.1)

    def _bridge_tx_loop(self) -> None:
        while not self.stop_ev.is_set():
            if self.broadcaster.enabled or self.broadcaster.osc_enabled:
                try:
                    self.broadcaster.send_snapshot(self.snapshot())
                except Exception:
                    pass
                time.sleep(0.016)  # ~60 Hz UDP/OSC telemetry stream
            else:
                time.sleep(0.1)

    def set_led(self, hex_rgb: str) -> str:
        clean = re.sub(r"[^0-9a-fA-F]", "", hex_rgb)[:6].zfill(6).lower()
        with self.mi03_lock:
            r = self.bridge.set_led_rgb(self.h3, clean)
        with self.lock:
            self.led_hex = clean
            self.last_log = f"LED -> #{clean} ({r})" if r else f"LED -> #{clean}"
        return r

    def trigger_haptics(self, on_us: int, off_us: int, count: int) -> bool:
        on_us = max(50, min(5000, int(on_us)))
        off_us = max(50, min(5000, int(off_us)))
        count = max(1, min(200, int(count)))
        if self.h2_feat == INVALID_HANDLE_VALUE:
            return False
        pkt = struct.pack("<BBBBHHH", 0x00, 0x8F, 0x07, 0x00, on_us, off_us, count)
        ok = bool(set_feature(self.h2_feat, pkt))
        with self.lock:
            self.last_log = f"Haptics: {on_us}us/{off_us}us x{count} ({'OK' if ok else 'ERR'})"
        return ok

    def wake_pm0(self) -> str:
        with self.mi03_lock:
            r = send_cli_chunked(self.h3, "power set 0", 0.35)
        self.refresh_battery()
        return r.strip()

    def refresh_battery(self) -> dict[str, Any]:
        with self.mi03_lock:
            info = self.bridge.read_battery(self.h3)
        with self.lock:
            self.battery = info
        return info

    def set_thumb_hover(self, enabled: bool) -> bool:
        self.thumb_hover_enabled = bool(enabled)
        with self.lock:
            if not self.thumb_hover_enabled and not self.tp_matrix_enabled and not self.tp_stream_enabled:
                self._pad_guard.reset()
                self.tp_z = 0
                self.tp_matrix = [0] * 64
                self.pad_hover_xy = [0.0, 0.0]
            self.last_log = (
                "Thumb Hover: ON (analog Cirque 1CA037 hover + touch)"
                if self.thumb_hover_enabled
                else "Thumb Hover: OFF (physical touch-only)"
            )
        return self.thumb_hover_enabled

    def set_pad_noise_guard(self, enabled: bool) -> bool:
        self.pad_noise_guard_enabled = bool(enabled)
        with self.lock:
            self.last_log = (
                "Pad Noise Guard: ON (adaptive baseline + EMI/spike rejection)"
                if self.pad_noise_guard_enabled
                else "Pad Noise Guard: OFF (raw Cirque matrix)"
            )
        return self.pad_noise_guard_enabled

    def set_trackpad_stream(self, enabled: bool) -> bool:
        if self.bridge.profile.is_20181109:
            self.tp_stream_enabled = bool(enabled)
            with self.lock:
                self.last_log = (
                    "Cirque 1CA037 Raw Z SRAM peek ON (0x2001AEF4)"
                    if self.tp_stream_enabled
                    else "Cirque 1CA037 Raw Z OFF"
                )
            return self.tp_stream_enabled
        if enabled and self.tp_matrix_enabled:
            self.set_trackpad_matrix(False)
        with self.mi03_lock:
            if enabled and not self.tp_stream_enabled:
                self.gpio_watch_enabled = False
                r = send_cli_chunked(self.h3, "trackpad", 0.25)
                if "Trackpad dump: 0" in r:
                    send_cli_chunked(self.h3, "trackpad", 0.25)
                self.tp_stream_enabled = True
            elif not enabled and self.tp_stream_enabled:
                r = send_cli_chunked(self.h3, "trackpad", 0.25)
                if "Trackpad dump: 1" in r:
                    send_cli_chunked(self.h3, "trackpad", 0.25)
                self.tp_stream_enabled = False
        return self.tp_stream_enabled

    def set_trackpad_matrix(self, enabled: bool) -> bool:
        if self.bridge.profile.is_20181109:
            self.tp_matrix_enabled = bool(enabled)
            with self.lock:
                self.last_log = (
                    "Cirque 1CA037 8x8 Processed Matrix SRAM peek ON (0x2001AEF4)"
                    if self.tp_matrix_enabled
                    else "Cirque 1CA037 8x8 Matrix OFF"
                )
            return self.tp_matrix_enabled
        if enabled and self.tp_stream_enabled:
            self.set_trackpad_stream(False)
        with self.mi03_lock:
            if enabled and not self.tp_matrix_enabled:
                self.gpio_watch_enabled = False
                write_report(self.h3, bytes([0x76, 13]) + b"trackpad raw\r")
                time.sleep(0.18)
                r = decode_pkts(read_packets(self.h3, 0.15))
                if "Trackpad dump raw: 0" in r:
                    write_report(self.h3, bytes([0x76, 13]) + b"trackpad raw\r")
                    time.sleep(0.15)
                self.tp_matrix_enabled = True
                with self.lock:
                    self.last_log = "Cirque 1CA037 8x8 Raw Matrix stream ON (~9.3 Hz)"
            elif not enabled and self.tp_matrix_enabled:
                write_report(self.h3, bytes([0x76, 13]) + b"trackpad raw\r")
                time.sleep(0.22)
                r = decode_pkts(read_packets(self.h3, 0.2))
                if "Trackpad dump raw: 1" in r:
                    write_report(self.h3, bytes([0x76, 13]) + b"trackpad raw\r")
                    time.sleep(0.2)
                    read_packets(self.h3, 0.15)
                self.tp_matrix_enabled = False
                with self.lock:
                    self.last_log = "Cirque 1CA037 8x8 Raw Matrix stream OFF"
        return self.tp_matrix_enabled

    def set_gpio_watch(self, enabled: bool) -> bool:
        if enabled and self.tp_stream_enabled:
            self.set_trackpad_stream(False)
        if enabled and self.tp_matrix_enabled:
            self.set_trackpad_matrix(False)
        self.gpio_watch_enabled = bool(enabled)
        return self.gpio_watch_enabled

    def run_safe_cmd(self, cmd: str) -> str:
        c = cmd.strip()
        low = c.lower()
        if not c or "\r" in c or "\n" in c:
            return "[blocked] Send one single-line command at a time."
        for bad in BLOCKED_CMD_PREFIXES:
            if low.startswith(bad):
                return f"[blocked] Command {c!r} is protected for hardware safety."
        with self.mi03_lock:
            return send_cli_chunked(self.h3, c, 0.55).strip()

    def _update_cap_buttons_locked(self) -> None:
        """Advance the Menu/System CapButtonGuards once per NEW ATtiny frame (never per snapshot). Must hold self.lock."""
        d = [self.attiny_cap_raw[i] - self.attiny_cap_base[i] for i in range(16)]
        grip = max(0.0, d[6])
        on_pad = bool(self.btn_mask & ((1 << 20) | (1 << 18)))
        leak_m = min(CAP_MENU_LEAK[1], CAP_MENU_LEAK[0] * grip)
        leak_s = min(CAP_SYS_LEAK[1], CAP_SYS_LEAK[0] * grip)
        self.cap_menu = round(self._menu_guard.step(d[4], leak_m, *CAP_MENU_RANGE, on_pad), 3)
        self.cap_sys = round(self._sys_guard.step(d[7], leak_s, *CAP_SYS_RANGE, on_pad), 3)

    def _compute_fingers_locked(self) -> dict[str, float]:
        """Compute normalized 0.0..1.0 finger curls + capacitive button touch from live ATtiny1617 + Cirque."""
        pad_click = bool(self.btn_mask & (1 << 18))
        pad_touch = bool(self.btn_mask & (1 << 20))
        if pad_click:
            thumb = 1.0
        elif pad_touch:
            thumb = 0.85 if self.thumb_hover_enabled else 1.0
        elif self.thumb_hover_enabled and self.tp_matrix_frames > 0:
            if self.tp_z <= PadNoiseGuard.ENTER_Z:
                thumb = 0.0
            else:
                u = max(0.0, min(1.0, (self.tp_z - PadNoiseGuard.ENTER_Z) / 855.0))
                thumb = round(0.78 * u * (1.35 - 0.35 * u), 3)
        else:
            thumb = 0.0
        if self.attiny_cap_frames <= 0:
            return {"thumb": thumb, "index": 0.0, "middle": 0.0, "ring": 0.0, "pinky": 0.0, "cap_menu": 0.0, "cap_sys": 0.0}
        d = [self.attiny_cap_raw[i] - self.attiny_cap_base[i] for i in range(16)]

        def norm(val: float, dead: float, span: float) -> float:
            return round(max(0.0, min(1.0, (val - dead) / span)), 3)

        ring_avg = (d[9] + d[10] + d[11] + d[12] + d[13]) / 5.0
        pinky_sig = max(d[5], d[8], d[14])
        return {
            "thumb": thumb,
            "index": norm(d[1], 12.0, 310.0),
            "middle": norm(d[6], 15.0, 520.0),
            "ring": norm(ring_avg, 5.0, 62.0),
            "pinky": norm(pinky_sig, 5.0, 65.0),
            "cap_menu": self.cap_menu,
            "cap_sys": self.cap_sys,
        }

    def snapshot(self) -> dict[str, Any]:
        with self.lock:
            roll, pitch, yaw = self.ahrs.euler_deg()
            return {
                "connected": self.connected,
                "hid_count": self.hid_count,
                "bridge": self.bridge.profile.to_dict(),
                "udp_bridge": self.broadcaster.enabled,
                "osc_bridge": self.broadcaster.osc_enabled,
                "bridge_pkts": self.broadcaster.packets_sent,
                "quat": [round(x, 5) for x in self.ahrs.display_quat()],
                "euler": [round(roll, 1), round(pitch, 1), round(yaw, 1)],
                "controller_role": self.cal.get("role", "right_hand"),
                "acc_g": [round(x, 3) for x in self.acc_g],
                "gyr_dps": [round(x, 1) for x in self.gyr_dps],
                "acc_mag": round(self.acc_mag, 3),
                "peak_g": round(self.peak_g, 2),
                "peak_dps": round(self.peak_dps, 1),
                "imu_hz": round(self.imu_hz, 1),
                "imu_total": self.imu_total,
                "imu_drops": self.imu_drops,
                "wave": list(self.wave),
                "btn_mask": self.btn_mask,
                "trig_byte": self.trig_byte,
                "pad_x": self.pad_x,
                "pad_y": self.pad_y,
                "mi02_count": self.mi02_count,
                "mi02_hex": list(self.mi02_last),
                "mi02_ever_nz": list(self.mi02_ever_nz),
                "mi02_hidden_hits": list(self.mi02_hidden_hits),
                "mi02_diff_log": list(self.mi02_diff_log),
                "tp_stream": self.tp_stream_enabled,
                "tp_matrix_on": self.tp_matrix_enabled,
                "thumb_hover": self.thumb_hover_enabled,
                "pad_noise_guard": self.pad_noise_guard_enabled,
                "pad_hover_xy": list(self.pad_hover_xy),
                "tp_matrix": list(self.tp_matrix),
                "tp_matrix_frames": self.tp_matrix_frames,
                "tp_matrix_sum": self.tp_matrix_sum,
                "tp_matrix_max": self.tp_matrix_max,
                "tp_matrix_peaks": self.tp_matrix_peaks,
                "tp_z": self.tp_z,
                "tp_touch_raw": self.tp_touch_raw,
                "tp_z_hist": list(self.tp_z_hist),
                "tp_lines": self.tp_lines,
                "gpio_watch": self.gpio_watch_enabled,
                "gpios": dict(self.gpios),
                "gpio_changes": dict(self.gpio_changes),
                "gpio_events": list(self.gpio_events),
                "fpga_poll": self.fpga_poll_enabled,
                "fpga": dict(self.fpga),
                "attiny_cap_on": self.attiny_cap_enabled,
                "attiny_cap_guard": self.attiny_cap_guard,
                "attiny_cap_raw": list(self.attiny_cap_raw),
                "attiny_cap_base": [round(x, 1) for x in self.attiny_cap_base],
                "attiny_cap_frames": self.attiny_cap_frames,
                "attiny_cap_status": self.attiny_cap_status,
                "capscan_compact": self.capscan_compact,
                "last_rstc_sr": self.last_rstc_sr,
                "fingers": self._compute_fingers_locked(),
                "battery": dict(self.battery),
                "led_hex": self.led_hex,
                "last_log": self.last_log,
            }


STATE = SwordLiveState()


class Handler(BaseHTTPRequestHandler):
    def log_message(self, format: str, *args: Any) -> None:
        return  # quiet HTTP server logs

    def _send_json(self, obj: Any, code: int = 200) -> None:
        body = json.dumps(obj).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self) -> None:
        if self.path in ("/", "/index.html"):
            data = HTML_PATH.read_bytes()
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)
            return

        if self.path == "/api/state":
            self._send_json(STATE.snapshot())
            return

        if self.path == "/api/bridge":
            self._send_json({"ok": True, "bridge": STATE.bridge.profile.to_dict()})
            return

        if self.path == "/events":
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Cache-Control", "no-cache")
            self.send_header("Connection", "keep-alive")
            self.end_headers()
            try:
                while not STATE.stop_ev.is_set():
                    payload = f"data: {json.dumps(STATE.snapshot())}\n\n".encode("utf-8")
                    self.wfile.write(payload)
                    self.wfile.flush()
                    time.sleep(0.033)  # ~30 Hz smooth UI push (1000 Hz IMU fused on backend)
            except (BrokenPipeError, ConnectionResetError, OSError):
                pass
            return

        self.send_error(HTTPStatus.NOT_FOUND)

    def do_POST(self) -> None:
        n = int(self.headers.get("Content-Length", "0"))
        body = self.rfile.read(n) if n > 0 else b"{}"
        try:
            req = json.loads(body.decode("utf-8"))
        except Exception:
            req = {}

        if self.path == "/api/led":
            out = STATE.set_led(str(req.get("hex", "00ff00")))
            self._send_json({"ok": True, "out": out})
            return
        if self.path == "/api/haptics":
            ok = STATE.trigger_haptics(req.get("on_us", 600), req.get("off_us", 600), req.get("count", 30))
            self._send_json({"ok": ok})
            return
        if self.path == "/api/wake":
            out = STATE.wake_pm0()
            self._send_json({"ok": True, "out": out})
            return
        if self.path == "/api/reset_yaw":
            with STATE.lock:
                STATE.ahrs.zero_yaw()
                STATE.peak_g = STATE.acc_mag
                STATE.peak_dps = 0.0
            self._send_json({"ok": True})
            return
        if self.path == "/api/trackpad_stream":
            en = STATE.set_trackpad_stream(bool(req.get("enabled", False)))
            self._send_json({"ok": True, "enabled": en})
            return
        if self.path == "/api/trackpad_matrix":
            en = STATE.set_trackpad_matrix(bool(req.get("enabled", False)))
            self._send_json({"ok": True, "enabled": en})
            return
        if self.path == "/api/thumb_hover":
            en = STATE.set_thumb_hover(bool(req.get("enabled", True)))
            self._send_json({"ok": True, "enabled": en})
            return
        if self.path == "/api/pad_noise_guard":
            en = STATE.set_pad_noise_guard(bool(req.get("enabled", True)))
            self._send_json({"ok": True, "enabled": en})
            return
        if self.path == "/api/gpio_watch":
            en = STATE.set_gpio_watch(bool(req.get("enabled", False)))
            self._send_json({"ok": True, "enabled": en})
            return
        if self.path == "/api/attiny_cap":
            en = STATE.set_attiny_cap(bool(req.get("enabled", False)))
            self._send_json({"ok": True, "enabled": en})
            return
        if self.path == "/api/attiny_zero":
            with STATE.lock:
                STATE.attiny_cap_base = [float(v) for v in STATE.attiny_cap_raw]
                STATE._menu_guard.reset()
                STATE._sys_guard.reset()
            self._send_json({"ok": True})
            return
        if self.path == "/api/attiny_guard":
            g = STATE.set_attiny_guard(bool(req.get("floating", True)))
            self._send_json({"ok": True, "guard": g})
            return
        if self.path == "/api/fpga_poll":
            STATE.fpga_poll_enabled = bool(req.get("enabled", False))
            if STATE.fpga_poll_enabled:
                STATE.refresh_fpga(once_static=True)
            self._send_json({"ok": True, "enabled": STATE.fpga_poll_enabled})
            return
        if self.path == "/api/fpga_toggle":
            bit = int(req.get("bit", -1))
            fp = STATE.toggle_fpga_gpio(bit)
            self._send_json({"ok": True, "fpga": fp})
            return
        if self.path == "/api/fpga_restore":
            with STATE.fpga_lock:
                STATE._fpga_wr(0x35, 0x0000)
                STATE._fpga_wr(0x33, 0x0019)
                STATE._fpga_prev_in = None
                STATE.fpga["fg_changes"] = [0] * 10
            fp = STATE.refresh_fpga()
            self._send_json({"ok": True, "fpga": fp})
            return
        if self.path == "/api/gpio_reset_deltas":
            with STATE.lock:
                STATE.gpio_changes.clear()
                STATE.gpio_events.clear()
            self._send_json({"ok": True})
            return
        if self.path == "/api/mi02_reset_log":
            with STATE.lock:
                STATE.mi02_diff_log.clear()
                STATE.mi02_prev_by_type.clear()
                STATE.mi02_ever_nz = [0] * 64
                STATE.mi02_hidden_hits.clear()
                STATE.mi02_log_path.write_text("# Live MI_02 byte-diff log (reset)\n", encoding="utf-8")
            self._send_json({"ok": True})
            return
        if self.path == "/api/battery":
            info = STATE.refresh_battery()
            self._send_json({"ok": True, "battery": info})
            return
        if self.path == "/api/bridge_udp":
            STATE.broadcaster.enabled = bool(req.get("enabled", False))
            self._send_json({"ok": True, "enabled": STATE.broadcaster.enabled})
            return
        if self.path == "/api/bridge_osc":
            STATE.broadcaster.osc_enabled = bool(req.get("enabled", False))
            self._send_json({"ok": True, "enabled": STATE.broadcaster.osc_enabled})
            return
        if self.path == "/api/cmd":
            out = STATE.run_safe_cmd(str(req.get("cmd", "")))
            self._send_json({"ok": True, "out": out})
            return

        self.send_error(HTTPStatus.NOT_FOUND)


def main() -> int:
    STATE.start()
    srv = ThreadingHTTPServer(("127.0.0.1", PORT), Handler)
    print(f"[*] Pimax Sword Live Visualizer running at http://127.0.0.1:{PORT}", flush=True)
    print(f"[*] Status: {STATE.last_log}", flush=True)
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        srv.server_close()
        STATE.stop()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
