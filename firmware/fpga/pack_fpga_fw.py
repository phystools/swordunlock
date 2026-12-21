"""Pack Lattice iCE40HX8K-CB132 .bin bitstream into official Watchman v3 .fw container (zlib + 56B 0xC0DEA1DE CRC32 footer)."""
import os
import struct
import sys
import zlib

WORK = r"."
V531_BIN = os.path.join(WORK, "v531_cb132.bin")
IN_BIN = os.path.join(WORK, "sword_fpga_probe.bin")
OUT_FW = os.path.join(WORK, "sword_fpga_probe.fw")

# Inspect factory v531 header before 7E AA 99 7E so our inflated payload matches exact 135,180 B format!
v531 = open(V531_BIN, "rb").read()
v531_sync = v531.find(b"\x7e\xaa\x99\x7e")
assert v531_sync > 0
hdr = v531[:v531_sync]

raw = open(IN_BIN, "rb").read()
raw_sync = raw.find(b"\x7e\xaa\x99\x7e")
assert raw_sync != -1, "Missing iCE40 sync word 7E AA 99 7E in icepack output!"

# Prepend identical 84-byte Lattice comment header so Watchman ice40_config_flash_driver sees exact 135,180 B!
full_bitstream = hdr + raw[raw_sync:]
print(f"Factory v531 inflated size : {len(v531)} B (sync@{v531_sync})")
print(f"Custom  probe inflated size: {len(full_bitstream)} B (icepack raw={len(raw)} B, sync@{raw_sync})")

# Compress with zlib level 9 (same 78 DA header as Valve's .fw files!)
comp = zlib.compress(full_bitstream, level=9)
crc = zlib.crc32(comp) & 0xFFFFFFFF

# Check flash slot limit (ice40_image slot = 0x44000..0x57fff = 81,920 B!)
MAX_SLOT = 81920 - 56
assert len(comp) <= MAX_SLOT, f"Compressed bitstream too large ({len(comp)} > {MAX_SLOT})"

# Build exact 56-byte Watchman v3 footer (target_type = 3 for ICE40 FPGA)
label = b"Unknown" + b"\x00" * (36 - 7)
footer = struct.pack("<5I", 0xC0DEA1DE, 3, len(comp), crc, 0) + label
assert len(footer) == 56

fw_bytes = comp + footer
open(OUT_FW, "wb").write(fw_bytes)

# Self-verify decompression + CRC32 round-trip
d = zlib.decompressobj()
dec = d.decompress(fw_bytes[:-56])
assert dec == full_bitstream
assert (zlib.crc32(fw_bytes[:-56]) & 0xFFFFFFFF) == crc
print(f"Wrote {OUT_FW}: {len(fw_bytes)} B (comp={len(comp)} B, CRC32=0x{crc:08x}, slot_usage={len(fw_bytes)*100/81920:.1f}%) — SELF-VERIFIED OK!")
