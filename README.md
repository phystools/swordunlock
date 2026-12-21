# SwordUnlock

**Pure-USB Pimax Sword (`SWORD_MB_R_DVT2`) hardware unlock, open-source 16-channel `ATtiny1617` capacitive finger-tracking firmware (`CAP1617v1`), and 1000 Hz live telemetry visualizer.**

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
3. **Pure-USB Open-Source Finger Tracking (`CAP1617v1`):** Because `BOOTEND = 8` protects the factory bootloader in hardware (`0x0000..0x07FF`) and `LOCKBIT = 0xC5` is unlocked, we built an open-source **16-channel differential CVD & 15×15 mutual-capacitance firmware** (`firmware/attiny1617/attiny1617_capsense.c`) that flashes cleanly into `0x0800..0x117F` over pure USB with **zero shell opening and zero soldering**.

---

## Repository Layout

| Path | Description |
|---|---|
| `firmware/attiny1617/` | Open-source `CAP1617v1` 16-channel differential CVD (`ADC0` + `ADC1`) & `15×15` mutual-cap firmware (`avrxmega3`, linked at `0x0800`) |
| `firmware/nrf52832/` | `nrfscan` 64 MHz 32-GPIO X-ray, hardware full-duplex `NRF_UART0`, and atomic bootloader-guarded 64-byte `STK500v1` programmer |
| `firmware/samg55/` | `capscan` 120 MHz `ATSAMG55J19` diagnostic CLI & `SPI3` radio bridge (`audio` command hook) |
| `firmware/fpga/` | Open-source Project IceStorm (`yosys`/`nextpnr-ice40`) 74 MHz 95-ball `iCE40HX8K-CB132` hardware X-ray probe & `.fw` packer |
| `host/swordunlock/` | Pure-Python (stdlib + Win32 HID) USB transport, debug shell, cross-firmware bridge, and `CAP1617v1` atomic USB flasher |
| `host/visualizer/` | Live 1000 Hz 3D AHRS IMU, Cirque `1CA037` 8×8 raw capacitive heatmap, `iCE40HX8K` tap, & `ATtiny1617` 16-ch finger dashboard (`http://127.0.0.1:8765`) |
| `website/` | Astro Starlight documentation site with minimalist architecture & process figures |

---

## Safety & Clean-Room Policy

- **No third-party proprietary binaries included:** Build scripts locate your own local SteamVR installation (`lighthouse_watchman_update.exe` and stock Watchman v3 base images) at build time.
- **Hardware Li-Po Protection:** All config templates enforce `charge_voltage_limit_mv = 4208` (for the Sword's 4.20 V Sony NP-BX1 Li-Po cell — stock Vive configs default to 4.35 V HV!) and `trigger = false`.
- **Brick-Proof `ATtiny1617` Flashing:** Protected by both silicon fuse `BOOTEND = 8` (`0x0000..0x07FF`) and a firmware write-address guard (`waddr >= 0x0400`), plus dual software bootloader escapes (`'B' 0xEE 0x55` or holding `P0.08`/`PB3` LOW > 60 ms).
- **One-Click Installer Status:** An automated Windows one-click installer is currently staged locally pending end-to-end hardware verification and will be published once verified.

---

## Quick Start (Manual)

```powershell
# 1. Start the live 1000 Hz visualizer & USB lab dashboard (zero pip deps!)
python host/visualizer/sword_visualizer.py
# Open http://127.0.0.1:8765

# 2. Build open-source ATtiny1617 CAP1617v1 firmware (WSL + gcc-avr / binutils-avr)
python firmware/attiny1617/build_attiny_capsense.py

# 3. Flash CAP1617v1 over pure USB & stream all 16 live handle electrodes
python host/swordunlock/flash_capsense.py
```

Read the full story, hardware ledgers, and build guide at **[https://phystools.github.io/swordunlock/](https://phystools.github.io/swordunlock/)**.
