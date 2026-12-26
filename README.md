# SwordUnlock

**Pure-USB dual-hand Pimax Sword (`SWORD_MB_R_DVT2` & `SWORD_MB_L`) hardware unlock, open-source 16-channel `ATtiny1617` finger-tracking firmware (`CAP1617v1`), self-contained Windows GUI installer & 3D live viewer (`SwordUnlockSetup.exe`), and native SteamVR OpenVR + OpenXR drivers.**

- **Pre-Compiled Windows Release:** [Download `SwordUnlockSetup.exe` (GitHub Releases)](https://github.com/phystools/swordunlock/releases/latest)
- **Documentation:** [https://phystools.github.io/swordunlock/](https://phystools.github.io/swordunlock/)
- **Organization:** [phystools](https://github.com/phystools)
- **License:** [MITNC-1.0](LICENSE)

---

## What We Discovered

Every Pimax Sword VR controller shipped with full capacitive finger-tracking silicon already soldered onto the PCB — an **Atmel `ATtiny1617`** (`24-VQFN`, signature `0x1E 0x94 0x20`), 14+ QTouch PTC damping resistors, and a populated 20-pin `CAPSENSOR` handle flex — yet never exposed finger tracking in software.

Through exhaustive non-invasive USB hardware characterization across all 8 onboard chips (**48/48 `ATSAMG55J19` pins**, **95/95 `iCE40HX8K-CB132` BGA balls** via an open-source 74 MHz IceStorm probe bitstream, and **32/32 `Nordic nRF52832` GPIOs**), we discovered:

1. **The hidden hardware bridge sits on the `nRF52832` radio MCU**, not the main `ATSAMG55J19` or `iCE40HX8K` FPGA:
   - `nRF52832 P0.23` → `ATtiny1617 PA2` (`USART0` Alternate RXD, `38,400 bps` 8N1)
   - `nRF52832 P0.24` ← `ATtiny1617 PA1` (`USART0` Alternate TXD)
   - `nRF52832 P0.08` → `ATtiny1617 PB3` (`BOOT_EN`, active-LOW)
2. **Why Pimax Sword shipped without finger tracking:** Capturing and disassembling the entire 16 KB `ATtiny1617` flash (`0x0000..0x3FFF`) and live fuses (`0x1280..0x128A`) over pure USB revealed **only Pimax's 1,620-byte `STK500v1` UART bootloader (`0x0000..0x0653`, hardware write-protected by `BOOTEND = 8`) and 100% blank `0xFF` application flash (`0x0800..0x3FFF`)**.
3. **Pure-USB Open-Source Finger Tracking (`CAP1617v1`):** Because `BOOTEND = 8` protects the factory bootloader in hardware (`0x0000..0x07FF`) and `LOCKBIT = 0xC5` is unlocked, we built an open-source **16-channel differential CVD & 15×15 mutual-capacitance firmware** (`firmware/attiny1617/attiny1617_capsense.c`, **`2,368 B` / `37 × 64 B` pages @ `0x0800..0x113F`**) featuring **4× interleaved oversampling on CH4 (Menu) & CH7 (System)** and default floating guard (`cfg_guard = 1`) — live-verified on both Left (**CH4 RMS `2.03 -> 0.92` (`2.20×`), CH7 `1.97 -> 1.64` (`1.21×`)**) and Right (**CH4 RMS `3.12 -> 0.70` (`4.46×`)**), flashing cleanly over pure USB with **zero shell opening and zero soldering**.
4. **Dual-Hand Verified (`SWORD_MB_R_DVT2` & `SWORD_MB_L`):** Both Right and Left controllers are unlocked and verified over pure USB with identical 16-channel `ATtiny1617` pad maps, identical 90° CW Cirque trackpad rotation, identical `MI_02` button bits, and identical `0x2001AEF4` SRAM pad matrices; Left's 180°-flipped PCB IMU is handled automatically from each controller's onboard Watchman JSON, and fresh stock `0x90030006` controllers migrate cleanly via `-Bw3 0x81020006`.
5. **Hardened `capscan` Bridge, Trackpad Noise Guard & Floating Thumb VR Stack:** Updated `firmware/samg55/capscan.c` (`9,724 B`, `.fw = 138,917 B`, `347 B` under Watchman's `139,264 B` scratchpad ceiling) fixes both Valve `0x76` USB bugs — `usb_rx_realign()` eliminates Valve's 256-byte linear-`memcpy` RX ring wrap (`3.125% -> 0 / 124,492` RX garbles) and `usb_tx_paced()` eliminates 62-byte HID TX drops — PLUS **`bm_vrc_post_guarded`** (`0x00417D06`) permanently fixes Valve's full-battery (`>= 95%` / `charge term`) `vrc_queue` overflow assert during `--target=nrf52`, alongside upper-SRAM scratch buffers (`>= 464 B` live FreeRTOS `shell` stack headroom), `do_peek` `ERR_ADDR`, `RSTC_SR` logging, `RF_QUIET_FLAG`, and single-chunk 8-byte **`audio g`** (~31.2 Hz), **`audio f`** (~29.7–29.8 Hz), and **`audio p`** (CRC-8/SMBUS). Verified across **90.25 minutes** of continuous live polling (60 min SteamVR closed + 30 min SteamVR open with `driver_lighthouse` active): **`124,488 / 124,492` valid (`99.9968%`, `0.0321 bad / 1,000`), `0` RX garbles, `0` tears, `0` spontaneous restarts**. On Windows, **`SwordUnlockSetup.exe`** packages the guided installer, 60 FPS WPF 3D viewer, stateful **`PadNoiseGuard`** (adaptive per-cell resting baseline + 3-pattern EMI rejection + 2-frame spike debounce), smooth 3D **floating thumb** height & `(X, Y)` tracking above the pad/Menu/System, Index-style **`CapButtonGuard`** for the Menu (`CH4`) and System (`CH7`) cap buttons (grip-crosstalk cancellation, median-of-3, adaptive idle baseline + `3.2 × idle_rms` noise floor, Schmitt hysteresis with 2-frame onset, trackpad mutual exclusion; the `CAP1617v1` source also now keeps unused `PA3`/`PB2` grounded as an EMI shield), NativeAOT `swordunlock_service.exe` (with persisted 15-min crash cooldown in `pad_health.json`), **`driver_swordunlock`** (SteamVR 31-bone Index skeleton + no-base-station IMU arm fallback), and **`XR_API_LAYER_PHYSTOOLS_swordunlock_hand_tracking`** (OpenXR `XR_EXT_hand_tracking`).

---

## Repository Layout

| Path | Description |
|---|---|
| `core/` | C#/.NET 8 USB HID transport, clean-room firmware patcher, safety guards, unlock engine, telemetry + `pad_health.json` cooldown, and 31-bone skeleton |
| `gui/` | Self-contained WPF Windows installer & 60 FPS dual-hand 3D live viewer (`SwordUnlockSetup.exe`, Valve BSD-3-Clause `gui/Assets/hand.bin`) |
| `service/` | NativeAOT background tray service (`swordunlock_service.exe`) publishing `Local\SwordUnlockTelemetryV1` shared memory |
| `drivers/openvr/`, `drivers/openxr/` | C++17 SteamVR OpenVR driver (`driver_swordunlock`) and OpenXR `XR_EXT_hand_tracking` implicit API layer (`XR_API_LAYER_PHYSTOOLS_swordunlock_hand_tracking`) |
| `tests/core/`, `tests/live/`, `drivers/tests/` | Automated C# (174 tests) & C++ OpenVR/OpenXR test suites plus read-only live hardware checks |
| `firmware/attiny1617/` | Open-source `CAP1617v1` 16-ch differential CVD firmware (`avrxmega3`, `2,368 B` / `37 × 64 B` pages @ `0x0800`, 4× interleaved CH4/CH7 oversampling, default `cfg_guard = 1`) |
| `firmware/nrf52832/` | `nrfscan` 64 MHz 32-GPIO X-ray, hardware full-duplex `NRF_UART0`, and atomic bootloader-guarded 64-byte `STK500v1` programmer |
| `firmware/samg55/` | Hardened `capscan` 120 MHz `ATSAMG55J19` CLI (`9,724 B`, `.fw = 138,917 B`), `bm_vrc_post_guarded` full-battery `--target=nrf52` guard, `usb_rx_realign()`, paced `<= 62 B` TX, `audio g`/`audio f`/`audio p` + CRC-8/SMBUS, `RSTC_SR`, `do_peek` `ERR_ADDR`, and `139,264 B` scratchpad guard |
| `firmware/fpga/` | Open-source Project IceStorm (`yosys`/`nextpnr-ice40`) 74 MHz 95-ball `iCE40HX8K-CB132` hardware X-ray probe & `.fw` packer |
| `host/swordunlock/` | Pure-Python (stdlib + Win32 HID) USB transport, debug shell, cross-firmware bridge, and `CAP1617v1` atomic USB flasher |
| `host/visualizer/` | Pure-Python 1000 Hz hardware lab dashboard (`http://127.0.0.1:8765`, now also supporting `audio f`/`audio g` and `RSTC_SR`) |
| `docs/installer/` | Sanitized UI screenshots of `SwordUnlockSetup.exe` (serials hidden) |
| `website/` | Astro Starlight documentation site (`https://phystools.github.io/swordunlock/`) |
| `build.ps1`, `THIRD_PARTY_NOTICES.txt` | Reproducible Windows app/driver/test build script and BSD-3 / Apache-2.0 / MIT third-party attributions |

---

## Safety & Clean-Room Policy

- **No third-party proprietary binaries or render models included:** Build scripts locate your own local SteamVR installation (`lighthouse_watchman_update.exe` and stock Watchman v3 base images) at build time. Pimax render models (`sword_handler_1_0_*`) are strictly excluded from git and releases (optional local folder lookup only; fallback geometry built in).
- **Hardware Li-Po Protection & Per-Hand Locks:** Every config workflow enforces `charge_voltage_limit_mv = 4208` (for the Sword's 4.20 V Sony NP-BX1 Li-Po cell — stock `2018-11-09` defaults to 4.40 V LiHV!), `trigger = false`, battery pre-flight `>= 3450 mV`, immutable per-serial backups (`%LOCALAPPDATA%\SwordUnlock\backups`), and strict Left/Right role checks (never cross-flash configs).
- **Brick-Proof Flashing & Crash Protection:** Never flash `--target=bootloader`. `ATtiny1617` is protected by silicon fuse `BOOTEND = 8` (`0x0000..0x07FF`), an atomic `waddr >= 0x0400` guard, `64/64 B` readback verification, **reverse-order page flashing (`N-1..0`, writing Page 0 `@ 0x0800` last)** with per-chunk echo verification, and dual bootloader escapes (`'B' 0xEE 0x55` or holding `P0.08`/`PB3` LOW > 60 ms). If a controller ever restarts unexpectedly during pad polling, `pad_health.json` atomically persists a 15-minute pad-polling cooldown while finger tracking continues.
- **Honest Verification Status:** `build.ps1 -Test` passes **174 C# tests + C++ OpenVR & OpenXR suites**, both Left and Right controllers are live-verified on the full `capscan` (`bm_vrc_post_guarded` + `usb_rx_realign()` + `usb_tx_paced()` + ~30–31 Hz `audio f`/`audio g`) and 37-page `CAP1617v1` stack (0 RX garbles, 0 TX CRC fails, 0 restarts; Left CH4 `2.03 -> 0.92` / CH7 `1.97 -> 1.64`, Right CH4 `3.12 -> 0.70`), and `PadNoiseGuard` is verified at `0 / 50` phantom hovers on live untouched Right frames. Items not yet run on live hardware — including GUI stock-controller unlocking, physical base-station 6-DOF mirroring, and VRChat in-game testing — are documented transparently in the [Windows App & VR Drivers guide](https://phystools.github.io/swordunlock/guides/app-and-vr-drivers/).

---

## Quick Start

### 1. End Users — Download Pre-Compiled Release (Recommended)

Most users **do not need to build from source**. Download **`SwordUnlockSetup.exe`** directly from **[GitHub Releases](https://github.com/phystools/swordunlock/releases/latest)**:

- **Requirements:** Windows 10/11 (x64) and **SteamVR** only — **zero .NET runtime, zero Python, and zero WSL required**.
- **SmartScreen note:** Because `SwordUnlockSetup.exe` is an unsigned open-source binary, Windows SmartScreen may show a warning (*More info → Run anyway*). Verify the SHA-256 against `SHA256SUMS.txt` on the release page.
- **Clean-room runtime patching & models:** `SwordUnlockSetup.exe` bundles only our open-source C/C#/C++ components and Valve's BSD-3-Clause hand mesh (`THIRD_PARTY_NOTICES.txt`). At runtime it reads stock Watchman v3 base firmware directly from your own local SteamVR installation and patches it in memory — and optionally loads Pimax render models from a local folder (clean fallback geometry is built in).
- **Preview without hardware:** Run `.\SwordUnlockSetup.exe --demo` to try the 60 FPS 3D live viewer with dual animated demo hands.

### 2. Building From Source (Developers & Contributors)

Needs Windows x64, **.NET 8 SDK**, **Visual Studio 2022 Build Tools with C++**, **Python 3.10+**, **SteamVR** (set `STEAMVR_DIR` if on a non-standard drive), and **either**:
- **Native Windows/Linux cross-compilers on `PATH`** (`avr-gcc` >= 12 / Microchip AVR 8-bit Toolchain >= 3.6 + `arm-none-eabi-gcc`) — invoked directly with **zero WSL and zero `bash`**, **or**
- **Any WSL Ubuntu/Debian distro** (auto-detected via default distro or `wsl -l -q`; set `WSL_DISTRO=<name>` to pick a specific distro):
  ```powershell
  wsl.exe --install Ubuntu
  # Inside WSL:
  # sudo apt update && sudo apt install -y gcc-avr binutils-avr avr-libc gcc-arm-none-eabi binutils-arm-none-eabi
  ```

```powershell
# 1. Build firmware payloads (auto-built if missing, or pass -RebuildFirmware), NativeAOT service,
#    OpenVR & OpenXR drivers, run all C++/C#/Python tests, and pack dist\SwordUnlockSetup.exe
powershell -ExecutionPolicy Bypass -File build.ps1 -Test

# 2. Or build individual open-source firmware targets directly (native PATH or any auto-detected WSL distro):
python firmware/attiny1617/build_attiny_capsense.py   # -> 37 pages / 2,368 B
python firmware/samg55/build_capscan.py               # -> watchmanv3_app_20181109_capscan.fw (<= 139,000 B)
python firmware/nrf52832/build_nrfscan.py             # -> watchmanv3_module_nrfscan_raw.bin (31,936 B)

# 3. Flash CAP1617v1 over pure USB (manual CLI workflow)
python host/swordunlock/flash_capsense.py

# 4. Or launch the zero-pip-dependency Python 1000 Hz lab visualizer
python host/visualizer/sword_visualizer.py
# Open http://127.0.0.1:8765
```

Read the full story, Windows app & VR driver guide, hardware ledgers, and test matrix at **[https://phystools.github.io/swordunlock/](https://phystools.github.io/swordunlock/)**.
