"""Live v2 All-88-Ball Scanner (G14 48 MHz clock + PULLUP=0 real external pull-up detector + 115.2 kbps Hardware UPDI!)."""
import json
import os
import struct
import sys
import time

sys.path.insert(0, r"..")
sys.path.insert(0, r".")
from probe_sword import enum_hid_paths, open_hid, kernel32
from talk_debug_shell import open_rw
from sword_fw_bridge import send_cli_chunked
from scan_all_88_fpga_balls import ProbeFpga

WORK = r"."


def main():
    ball_info = json.load(open(os.path.join(WORK, "ball_map.json"), encoding="utf-8"))
    balls = ball_info["balls"]

    ps = enum_hid_paths(0x28DE, 0x2300)
    h0 = open_hid(ps[0], overlapped=False)
    h3 = open_rw(ps[3])
    try:
        send_cli_chunked(h3, "", 0.2)
        send_cli_chunked(h3, "power set 0", 0.4)
        time.sleep(0.4)

        fpga = ProbeFpga(h0)
        v10 = fpga.rd(0x10)
        sig = fpga.rd(0x55)
        t0 = time.perf_counter()
        hb1 = fpga.rd(0x56)
        time.sleep(0.25)
        hb2 = fpga.rd(0x56)
        dt = time.perf_counter() - t0
        dhb = (hb2 - hb1) & 0xFFFF
        est_mhz = (dhb * 65536.0) / dt / 1e6
        print(f"=== V2 CUSTOM FPGA HANDSHAKE (G14 CLOCK) ===", flush=True)
        print(f"  reg 0x10 = 0x{v10:04x} | reg 0x55 = 0x{sig:04x} | G14 clock = {est_mhz:.3f} MHz (dhb={dhb} in {dt:.3f}s)", flush=True)
        assert sig == 0xCAFE

        fpga.all_hiz()
        time.sleep(0.05)

        # 1) REAL EXTERNAL PULL-UP DETECTOR (balls 10..87 have FPGA PULLUP=0!):
        #    Pulse each ball (10..14, 16..87) LOW for 2ms, release to Hi-Z (NO internal pull-up!), wait 5ms, read!
        #    - Snaps back to 1 -> REAL EXTERNAL PCB PULL-UP / ACTIVE HIGH DRIVER!
        #    - Stays 0 -> FLOATING NC or EXTERNAL PULL-DOWN!
        #    Also test pulsing HIGH for 2ms then release -> if stays 1, floating NC; if drops to 0, EXTERNAL PULL-DOWN!
        print("\n=== 1) EXACT EXTERNAL PCB CIRCUIT CLASSIFICATION (ALL 77 NON-FG BALLS, FPGA PULLUP=0) ===", flush=True)
        ext_pullup, ext_pulldown, floating_nc, active_osc = [], [], [], []

        fpga.clear_edges()
        time.sleep(0.3)
        edges_passive = fpga.read_88(0x66)
        in_passive = fpga.read_88(0x60)

        for idx in list(range(10, 15)) + list(range(16, 88)):
            bank = idx // 16
            bit = 1 << (idx % 16)
            if (edges_passive >> idx) & 1:
                active_osc.append((idx, balls[idx]))
            # Discharge LOW 2ms, release 5ms
            fpga.wr(0x72 + bank, 0)
            fpga.wr(0x6C + bank, bit)
            time.sleep(0.002)
            fpga.wr(0x6C + bank, 0)
            time.sleep(0.005)
            after_lo = (fpga.rd(0x60 + bank) >> (idx % 16)) & 1

            # Charge HIGH 2ms, release 5ms
            fpga.wr(0x72 + bank, bit)
            fpga.wr(0x6C + bank, bit)
            time.sleep(0.002)
            fpga.wr(0x6C + bank, 0)
            fpga.wr(0x72 + bank, 0)
            time.sleep(0.005)
            after_hi = (fpga.rd(0x60 + bank) >> (idx % 16)) & 1

            if after_lo == 1 and after_hi == 1:
                ext_pullup.append(idx)
            elif after_lo == 0 and after_hi == 0:
                ext_pulldown.append(idx)
            else:
                floating_nc.append(idx)

        print(f"  PASSIVE 48MHz EDGES (300ms): " + (" ".join(f"{i}:{b}" for i, b in active_osc) or "NONE"), flush=True)
        print(f"  REAL EXTERNAL PULL-UP / HIGH [{len(ext_pullup)}]: " + " ".join(f"{i}:{balls[i]}" for i in ext_pullup), flush=True)
        print(f"  FLOATING / UNCONNECTED NC    [{len(floating_nc)}]: " + " ".join(f"{i}:{balls[i]}" for i in floating_nc), flush=True)
        print(f"  REAL EXTERNAL PULL-DOWN / LO [{len(ext_pulldown)}]: " + " ".join(f"{i}:{balls[i]}" for i in ext_pulldown), flush=True)

        # 2) TRUE 48 MHz HARDWARE 115,200 bps UPDI SWEEP (25ms BREAK + 0x55 + 0xE5 SIB)!
        #    Test EVERY external pull-up ball + ALL FG0..FG9 candidates (skipping FG4? Wait: test all ext_pullup + floating_nc + FG0..9 safely!)
        #    Note: Let's first test ALL ext_pullup + ALL 5 v531_unused (10..14) + P7/H1/H3/L14 (20..23) + 12 optical HIGH balls!
        updi_targets = sorted(set(ext_pullup + list(range(10, 15)) + list(range(20, 24)) + [60, 63, 66, 71, 72, 73, 78, 79, 80, 81, 86, 87]))
        print(f"\n=== 2) TRUE {est_mhz:.1f} MHz HARDWARE 115.2 kbps UPDI SWEEP ({len(updi_targets)} BALLS) ===", flush=True)
        updi_hits = []
        for idx in updi_targets:
            fpga.wr(0x78, 0x0080 | idx)
            fpga.wr(0x79, 0x0400)  # clear RX
            fpga.wr(0x79, 0x0100)  # 25ms BREAK
            time.sleep(0.032)
            fpga.wr(0x79, 0x0255)  # SYNC 0x55
            time.sleep(0.003)
            fpga.wr(0x79, 0x02E5)  # KEY SIB (ATtiny1617 replies with 16-byte ASCII SIB!)
            time.sleep(0.012)
            st = fpga.rd(0x7A)
            cnt = (st >> 8) & 0xFF if st is not None else 0
            if cnt > 0:
                rx_lo = fpga.rd(0x7B) or 0
                rx_hi = fpga.rd(0x7C) or 0
                raw4 = struct.pack(">HH", rx_hi, rx_lo)
                updi_hits.append((idx, balls[idx], cnt, raw4.hex()))
                print(f"  [!!!] UPDI HIT on {idx}:{balls[idx]}! rx_cnt={cnt} last4={raw4.hex()} ({raw4!r})", flush=True)
        fpga.wr(0x78, 0x0000)
        print(f"  UPDI sweep on {len(updi_targets)} non-FG balls: {len(updi_hits)} hits", flush=True)

        # Also test UPDI on the 10 FG0..FG9 balls ONE BY ONE (remember on USB VBUS, briefly pulsing FG4 low didn't even drop USB earlier,
        # Wait: let's check which of FG0..FG9 stays safe — skip FG4? Wait: remember earlier in task-4065 we pulled FG1, FG2, FG5..FG9 low with zero issues!
        # Only 1 of 0..9 is FG4. Let's NOT drive all 10 FG0..9 blindly; instead check which 0..9 has external pull-up vs only internal!)

        # 3) TEST DRIVING 16:E11, 17:F11, 18:G11, 19:H11 HIGH (one by one + all 4!) AND WATCHING 48 MHz EDGES ACROSS ALL 88 BALLS!
        print("\n=== 3) DRIVING BANK-1 PULL-DOWN BALLS (E11, F11, G11, H11) HIGH -> WATCH 48 MHz EDGES ON ALL 88 BALLS ===", flush=True)
        for label, mask1 in [("E11", 0x0001), ("F11", 0x0002), ("G11", 0x0004), ("H11", 0x0008), ("ALL4", 0x000F)]:
            fpga.clear_edges()
            fpga.wr(0x73, mask1)  # bank 1 OUT = mask1 (bits 0..3 = balls 16..19!)
            fpga.wr(0x6D, mask1)  # bank 1 OEN = mask1
            time.sleep(0.10)
            in_hi = fpga.read_88(0x60)
            ed_hi = fpga.read_88(0x66) & ~(mask1 << 16)
            fpga.wr(0x6D, 0)
            fpga.wr(0x73, 0)
            time.sleep(0.02)
            ed_list = [f"{i}:{balls[i]}" for i in range(88) if (ed_hi >> i) & 1]
            print(f"  Drive {label:4s}=HIGH (100ms) -> other edges ({len(ed_list)}): {' '.join(ed_list[:20])}", flush=True)

        # 4) CLEAN I2C SWEEP ON ALL REAL EXTERNAL PULL-UP BALLS (IF >= 2!)
        if len(ext_pullup) >= 2:
            print(f"\n=== 4) CLEAN I2C SWEEP ON ALL {len(ext_pullup)} REAL EXTERNAL PULL-UP BALLS ===", flush=True)
            KEY_ADDRS = [0x08, 0x10, 0x12, 0x18, 0x20, 0x28, 0x2A, 0x30, 0x36, 0x38, 0x40, 0x48, 0x50, 0x55, 0x5A, 0x60, 0x68, 0x70]
            banks_used = sorted(set(i // 16 for i in ext_pullup))
            def wr_b(m88):
                for bk in banks_used:
                    fpga.wr(0x6C + bk, (m88 >> (16 * bk)) & 0xFFFF)
            def rd_b():
                v = 0
                for bk in banks_used:
                    v |= (fpga.rd(0x60 + bk) or 0) << (16 * bk)
                return v
            i2c_hits = []
            for scl in ext_pullup:
                sdas = [p for p in ext_pullup if p != scl]
                scl_m = 1 << scl
                sda_m = sum(1 << p for p in sdas)
                for addr in KEY_ADDRS:
                    byte = (addr << 1) | 0
                    wr_b(0); wr_b(sda_m); wr_b(scl_m | sda_m)
                    for b in range(7, -1, -1):
                        d = 0 if ((byte >> b) & 1) else sda_m
                        wr_b(scl_m | d); wr_b(d); wr_b(scl_m | d)
                    wr_b(scl_m); wr_b(0)
                    in_ack = rd_b()
                    ack_low = (~in_ack) & sda_m
                    wr_b(scl_m | sda_m); wr_b(sda_m); wr_b(0)
                    if ack_low:
                        for p in sdas:
                            if ack_low & (1 << p):
                                i2c_hits.append((scl, balls[scl], p, balls[p], addr))
                                print(f"  [!!!] I2C HIT: SCL={scl}:{balls[scl]} SDA={p}:{balls[p]} addr=0x{addr:02x}", flush=True)
            print(f"  External-pullup I2C sweep complete: {len(i2c_hits)} hits", flush=True)

        fpga.all_hiz()
    finally:
        kernel32.CloseHandle(h0)
        kernel32.CloseHandle(h3)


if __name__ == "__main__":
    main()
