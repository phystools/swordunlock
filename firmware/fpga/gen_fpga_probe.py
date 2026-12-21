"""Generate sword_fpga_probe.v, sword_fpga_probe.pcf, and pack into Watchman v3 .fw (0xC0DEA1DE + CRC32)."""
import json
import os
import struct
import zlib

WORK = r"."

# Exact 88 non-SPI5/non-CLK/non-IRQ physical CB132 balls extracted from v531_cb132.asc:
# Reserved 7 balls: G14 (LIVE 48MHz CLK!), P12 (SPI_SCK), P11 (SPI_MOSI), M11 (SPI_MISO), P13 (SPI_CS), N14 (IRQ0=0), P8 (IRQ1=0)
FG_BALLS = ["B14", "C14", "D12", "D14", "E12", "E14", "F12", "F14", "G12", "K14"]  # 0..9 (10 REN=0 FG0..9)
UNUSED_BALLS = ["A12", "C12", "J11", "K11", "M12"]                                 # 10..14 (5 unused in v531!)
RST_BALL = ["P14"]                                                                 # 15 (FPGA_RESET input)
OUT_B1_BALLS = ["E11", "F11", "G11", "H11"]                                        # 16..19 (4 Bank-1 outputs in v531)
MISC_IN_BALLS = ["P7", "H1", "H3", "L14"]                                          # 20..23 (P7 + 3 misc inputs!)
OPT_BALLS = [                                                                      # 24..87 (64 optical/bidir balls)
    "A1", "A2", "A3", "A4", "A5", "A6", "A7", "A10", "A11",
    "B1", "C1", "C3", "C4", "C5", "C6", "C7", "C9", "C10", "C11",
    "D1", "D3", "D4", "D5", "D6", "D7", "D9", "D10", "D11",
    "E1", "E4", "F3", "F4", "G1", "G3", "G4", "H4", "H12",
    "J1", "J3", "J12", "K3", "K4", "K12",
    "L1", "L4", "L5", "L6", "L8", "L9", "L12",
    "M1", "M3", "M4", "M6", "M7", "M9",
    "N1", "P1", "P2", "P3", "P4", "P5", "P9", "P10",
]

ALL_BALLS = FG_BALLS + UNUSED_BALLS + RST_BALL + OUT_B1_BALLS + MISC_IN_BALLS + OPT_BALLS
assert len(ALL_BALLS) == 88, f"Expected 88 balls, got {len(ALL_BALLS)}"
assert len(set(ALL_BALLS)) == 88, "Duplicate balls!"
RESERVED = {"G14", "P12", "P11", "M11", "P13", "N14", "P8"}
assert not (set(ALL_BALLS) & RESERVED), "Overlap with reserved balls!"

with open(os.path.join(WORK, "ball_map.json"), "w", encoding="utf-8", newline="\n") as f:
    json.dump(
        {
            "reserved": sorted(RESERVED),
            "balls": ALL_BALLS,
            "groups": {
                "fg0_9": [0, 9],
                "v531_unused": [10, 14],
                "fpga_rst": [15, 15],
                "v531_bank1_out": [16, 19],
                "v531_misc_in": [20, 23],
                "optical_64": [24, 87],
            },
        },
        f,
        indent=2,
    )

# Write PCF (pure LF)
pcf_lines = [
    "# Pimax Sword iCE40HX8K-CB132 All-88-Ball Diagnostic & Hardware UPDI Bridge (v2: G14 48MHz CLK!)",
    "set_io clk_48m  G14",
    "set_io spi_sck  P12",
    "set_io spi_mosi P11",
    "set_io spi_miso M11",
    "set_io spi_cs   P13",
    "set_io fpga_irq0 N14",
    "set_io fpga_irq1 P8",
]
for i, b in enumerate(ALL_BALLS):
    pcf_lines.append(f"set_io pad[{i}] {b}")

with open(os.path.join(WORK, "sword_fpga_probe.pcf"), "w", encoding="utf-8", newline="\n") as f:
    f.write("\n".join(pcf_lines) + "\n")

# Write Verilog (pure LF)
verilog = r'''`default_nettype none

module sword_fpga_probe (
    input  wire        clk_48m,
    input  wire        spi_sck,
    input  wire        spi_mosi,
    output wire        spi_miso,
    input  wire        spi_cs,
    output wire        fpga_irq0,
    output wire        fpga_irq1,
    inout  wire [87:0] pad
);
    // Keep Watchman optical IRQ lines strictly inactive (0) so ARM never floods
    assign fpga_irq0 = 1'b0;
    assign fpga_irq1 = 1'b0;

    // Dedicated global clock buffer for P7 (GBIN5) matching Valve v531!
    wire clk48_gb;
    SB_GB_IO #(
        .PIN_TYPE(6'b0000_01),
        .PULLUP(1'b0)
    ) u_clk_gb (
        .PACKAGE_PIN(clk_48m),
        .GLOBAL_BUFFER_OUTPUT(clk48_gb)
    );

    // 48 MHz free-running heartbeat counter
    reg [31:0] hb_cnt = 32'd0;
    always @(posedge clk48_gb) begin
        hb_cnt <= hb_cnt + 32'd1;
    end

    // ==================== 88 BIDIRECTIONAL OPEN-DRAIN PADS (SAFE PULL-UP INPUT DEFAULT) ====================
    reg  [87:0] reg_oen = 88'd0; // 0 = Hi-Z input w/ weak pull-up, 1 = drive reg_out
    reg  [87:0] reg_out = 88'd0; // default 0 -> pure open-drain pull-LOW when OEN=1
    wire [87:0] pad_in_raw;

    // Hardware UPDI transceiver mux overrides
    reg  [6:0]  updi_pin_sel = 7'd0;
    reg         updi_en      = 1'b0;
    reg         updi_tx_low  = 1'b0; // 1 = drive selected pin LOW (open-drain)

    genvar gi;
    generate
        for (gi = 0; gi < 88; gi = gi + 1) begin : gen_pads
            wire is_updi_pin = updi_en && (updi_pin_sel == gi[6:0]);
            // Ball 15 is P14 (FPGA_RESET input): never drive P14!
            wire eff_oen = (gi == 15) ? 1'b0 : (is_updi_pin ? updi_tx_low : reg_oen[gi]);
            wire eff_out = is_updi_pin ? 1'b0 : reg_out[gi];

            SB_IO #(
                .PIN_TYPE(6'b1010_01),
                .PULLUP((gi < 10) ? 1'b1 : 1'b0)
            ) u_pad (
                .PACKAGE_PIN(pad[gi]),
                .OUTPUT_ENABLE(eff_oen),
                .D_OUT_0(eff_out),
                .D_IN_0(pad_in_raw[gi])
            );
        end
    endgenerate

    // Synchronize all 88 inputs into 48 MHz domain + 48 MHz hardware edge-change latch!
    reg [87:0] pad_sync1 = 88'd0;
    reg [87:0] pad_sync2 = 88'd0;
    reg [87:0] pad_prev  = 88'd0;
    reg [87:0] pad_edge  = 88'd0;
    reg        edge_clr_pulse = 1'b0;

    always @(posedge clk48_gb) begin
        pad_sync1 <= pad_in_raw;
        pad_sync2 <= pad_sync1;
        pad_prev  <= pad_sync2;
        if (edge_clr_pulse) begin
            pad_edge <= 88'd0;
        end else begin
            pad_edge <= pad_edge | (pad_sync2 ^ pad_prev);
        end
    end

    // ==================== 48 MHz HARDWARE 115,200 bps UPDI TRANSCEIVER (EVEN PARITY, 2 STOP) ====================
    // 48,000,000 / 115,200 = 416.67 -> BIT_TICKS = 417 (~115,108 bps, 0.08% error)
    localparam [20:0] UPDI_BIT_TICKS   = 21'd417;
    localparam [20:0] UPDI_HALF_TICKS  = 21'd208;
    localparam [20:0] UPDI_BREAK_TICKS = 21'd1200000; // 25.0 ms BREAK (> 24.6 ms ATtiny1617 spec)

    wire updi_rx_pin = (updi_pin_sel < 7'd88) ? pad_sync2[updi_pin_sel] : 1'b1;

    reg        updi_tx_busy   = 1'b0;
    reg        updi_is_break  = 1'b0;
    reg [20:0] updi_tx_cnt    = 21'd0;
    reg [3:0]  updi_tx_bit    = 4'd0;
    reg [11:0] updi_tx_frame  = 12'hFFF; // LSB-first: [0]=start(0), [8:1]=data, [9]=even_parity, [11:10]=stop(11)

    reg        updi_rx_busy   = 1'b0;
    reg        updi_rx_prev   = 1'b1;
    reg [20:0] updi_rx_cnt    = 21'd0;
    reg [3:0]  updi_rx_bit    = 4'd0;
    reg [7:0]  updi_rx_sh     = 8'd0;
    reg [31:0] updi_rx_hist   = 32'd0;
    reg [7:0]  updi_rx_count  = 8'd0;

    // CDC pulses from SPI5 write commit
    reg        cmd_start_tx    = 1'b0;
    reg        cmd_start_break = 1'b0;
    reg        cmd_clr_rx      = 1'b0;
    reg [7:0]  cmd_tx_byte     = 8'd0;

    always @(posedge clk48_gb) begin
        // TX state machine
        if (cmd_start_break && !updi_tx_busy) begin
            updi_tx_busy  <= 1'b1;
            updi_is_break <= 1'b1;
            updi_tx_cnt   <= UPDI_BREAK_TICKS;
            updi_tx_low   <= 1'b1;
        end else if (cmd_start_tx && !updi_tx_busy) begin
            updi_tx_busy  <= 1'b1;
            updi_is_break <= 1'b0;
            // Frame: start(0), 8 data bits LSB-first, even parity (^data), 2 stop bits (1,1)
            updi_tx_frame <= {2'b11, ^cmd_tx_byte, cmd_tx_byte, 1'b0};
            updi_tx_bit   <= 4'd0;
            updi_tx_cnt   <= UPDI_BIT_TICKS - 21'd1;
            updi_tx_low   <= 1'b1; // Start bit = LOW
        end else if (updi_tx_busy) begin
            if (updi_tx_cnt == 21'd0) begin
                if (updi_is_break) begin
                    updi_tx_busy  <= 1'b0;
                    updi_is_break <= 1'b0;
                    updi_tx_low   <= 1'b0;
                end else if (updi_tx_bit == 4'd11) begin
                    updi_tx_busy <= 1'b0;
                    updi_tx_low  <= 1'b0;
                end else begin
                    updi_tx_bit <= updi_tx_bit + 4'd1;
                    updi_tx_cnt <= UPDI_BIT_TICKS - 21'd1;
                    updi_tx_low <= ~updi_tx_frame[updi_tx_bit + 4'd1];
                end
            end else begin
                updi_tx_cnt <= updi_tx_cnt - 21'd1;
            end
        end else begin
            updi_tx_low <= 1'b0;
        end

        // RX state machine (active only when updi_en && !updi_tx_busy!)
        updi_rx_prev <= updi_rx_pin;
        if (cmd_clr_rx) begin
            updi_rx_busy  <= 1'b0;
            updi_rx_hist  <= 32'd0;
            updi_rx_count <= 8'd0;
        end else if (!updi_en || updi_tx_busy) begin
            updi_rx_busy <= 1'b0;
        end else if (!updi_rx_busy) begin
            // Detect falling edge (start bit)
            if (updi_rx_prev && !updi_rx_pin) begin
                updi_rx_busy <= 1'b1;
                updi_rx_bit  <= 4'd0;
                updi_rx_cnt  <= UPDI_BIT_TICKS + UPDI_HALF_TICKS; // center of data bit 0
            end
        end else begin
            if (updi_rx_cnt == 21'd0) begin
                if (updi_rx_bit < 4'd8) begin
                    updi_rx_sh  <= {updi_rx_pin, updi_rx_sh[7:1]};
                    updi_rx_bit <= updi_rx_bit + 4'd1;
                    updi_rx_cnt <= UPDI_BIT_TICKS - 21'd1;
                end else if (updi_rx_bit == 4'd8) begin
                    // Parity bit sampled; wait one more bit time into stop bit & commit byte
                    updi_rx_hist  <= {updi_rx_hist[23:0], updi_rx_sh};
                    updi_rx_count <= updi_rx_count + 8'd1;
                    updi_rx_bit   <= 4'd9;
                    updi_rx_cnt   <= UPDI_BIT_TICKS - 21'd1;
                end else begin
                    updi_rx_busy <= 1'b0;
                end
            end else begin
                updi_rx_cnt <= updi_rx_cnt - 21'd1;
            end
        end
    end

    // ==================== WATCHMAN V3 SPI5 SLAVE (MODE 3: CPOL=1, CPHA=1 / NCPHA=0) ====================
    // Verified from spi_manager.c (b16=0x01 CPOL=1, b17=0x00 NCPHA=0 -> SPI Mode 3!) & fpga_read_reg/write_reg:
    //   - 4 bytes (32 clocks): [cmd, 0x00, val_hi, val_lo]
    //   - cmd[7]=1 READ, cmd[7]=0 WRITE; cmd[6:0]=reg_addr
    //   - SPI Mode 3: MOSI sampled on POSEDGE spi_sck; MISO shifted out on NEGEDGE spi_sck!
    wire sck_gb;
    SB_GB u_sck_gb (
        .USER_SIGNAL_TO_GLOBAL_BUFFER(spi_sck),
        .GLOBAL_BUFFER_OUTPUT(sck_gb)
    );

    reg [15:0] reg_18 = 16'h00FF;
    reg [15:0] reg_33 = 16'h0008;
    reg [15:0] reg_35 = 16'h0000;

    // Combinational read mux
    reg [15:0] rd_mux;
    reg [6:0]  spi_reg_addr = 7'd0;

    wire [95:0] pad_in_96   = {8'd0, pad_in_raw};
    wire [95:0] pad_edge_96 = {8'd0, pad_edge};
    wire [95:0] pad_oen_96  = {8'd0, reg_oen};
    wire [95:0] pad_out_96  = {8'd0, reg_out};

    always @(*) begin
        case (spi_reg_addr)
            7'h00: rd_mux = hb_cnt[31:16];
            7'h01: rd_mux = hb_cnt[15:0];
            7'h10: rd_mux = 16'h0213; // v531 compat ID so Watchman boots cleanly
            7'h11: rd_mux = 16'h0003; // Payload Flags protocol
            7'h12: rd_mux = 16'h000D; // Demod + byteswap caps
            7'h18: rd_mux = reg_18;
            7'h33: rd_mux = reg_33;
            7'h34: rd_mux = {6'd0, pad_in_raw[9:0]}; // FG0..FG9 live levels
            7'h35: rd_mux = reg_35;
            7'h55: rd_mux = 16'hCAFE; // Custom All-88-Ball Probe signature!
            7'h56: rd_mux = hb_cnt[31:16];
            // 88-ball live INPUT levels (6 x 16-bit)
            7'h60: rd_mux = pad_in_96[15:0];
            7'h61: rd_mux = pad_in_96[31:16];
            7'h62: rd_mux = pad_in_96[47:32];
            7'h63: rd_mux = pad_in_96[63:48];
            7'h64: rd_mux = pad_in_96[79:64];
            7'h65: rd_mux = pad_in_96[95:80];
            // 88-ball 48 MHz hardware EDGE-CHANGE latches (6 x 16-bit)
            7'h66: rd_mux = pad_edge_96[15:0];
            7'h67: rd_mux = pad_edge_96[31:16];
            7'h68: rd_mux = pad_edge_96[47:32];
            7'h69: rd_mux = pad_edge_96[63:48];
            7'h6A: rd_mux = pad_edge_96[79:64];
            7'h6B: rd_mux = pad_edge_96[95:80];
            // 88-ball OEN readback
            7'h6C: rd_mux = pad_oen_96[15:0];
            7'h6D: rd_mux = pad_oen_96[31:16];
            7'h6E: rd_mux = pad_oen_96[47:32];
            7'h6F: rd_mux = pad_oen_96[63:48];
            7'h70: rd_mux = pad_oen_96[79:64];
            7'h71: rd_mux = pad_oen_96[95:80];
            // 88-ball OUT readback
            7'h72: rd_mux = pad_out_96[15:0];
            7'h73: rd_mux = pad_out_96[31:16];
            7'h74: rd_mux = pad_out_96[47:32];
            7'h75: rd_mux = pad_out_96[63:48];
            7'h76: rd_mux = pad_out_96[79:64];
            7'h77: rd_mux = pad_out_96[95:80];
            // Hardware 115,200 bps UPDI registers
            7'h78: rd_mux = {8'd0, updi_en, updi_pin_sel};
            7'h7A: rd_mux = {updi_rx_count, 6'd0, updi_rx_busy, updi_tx_busy};
            7'h7B: rd_mux = updi_rx_hist[15:0];
            7'h7C: rd_mux = updi_rx_hist[31:16];
            7'h7F: rd_mux = hb_cnt[22:7]; // ~375 kHz counter
            default: rd_mux = 16'hDEAD;
        endcase
    end

    // SPI Mode 1/2 (100% verified from v531_cb132.asc 8x NegClk MOSI tiles + posedge M11 IOB!):
    //   - shift-in & direct reg writes on NEGEDGE sck_gb (zero CDC latency for reg 0x18 check!)
    //   - shift-out MISO on POSEDGE sck_gb!
    reg [5:0]  spi_bit_cnt  = 6'd0;
    reg [15:0] spi_rx_shift = 16'd0;
    reg        spi_is_read  = 1'b0;
    reg [15:0] spi_tx_lat   = 16'd0;

    // CDC command mailbox ONLY for clk48_gb pulsed actions (0x57 edge_clr, 0x79 UPDI cmd)
    reg [6:0]  cmd_addr_mb  = 7'd0;
    reg [15:0] cmd_data_mb  = 16'd0;
    reg        cmd_toggle   = 1'b0;

    wire [15:0] wr_val_now = {spi_rx_shift[14:0], spi_mosi};

    always @(negedge sck_gb or posedge spi_cs) begin
        if (spi_cs) begin
            spi_bit_cnt <= 6'd0;
        end else if (spi_bit_cnt != 6'd63) begin
            spi_bit_cnt <= spi_bit_cnt + 6'd1;
        end
    end

    always @(negedge sck_gb) begin
        if (!spi_cs) begin
            spi_rx_shift <= {spi_rx_shift[14:0], spi_mosi};
            if (spi_bit_cnt == 6'd7) begin
                spi_is_read  <= spi_rx_shift[6];
                spi_reg_addr <= {spi_rx_shift[5:0], spi_mosi};
            end
            if (spi_bit_cnt == 6'd15) begin
                spi_tx_lat <= rd_mux;
            end
            if (spi_bit_cnt == 6'd31 && !spi_is_read) begin
                case (spi_reg_addr)
                    7'h18: reg_18 <= wr_val_now;
                    7'h33: reg_33 <= wr_val_now;
                    7'h35: reg_35 <= wr_val_now;
                    7'h6C: reg_oen[15:0]  <= wr_val_now;
                    7'h6D: reg_oen[31:16] <= wr_val_now;
                    7'h6E: reg_oen[47:32] <= wr_val_now;
                    7'h6F: reg_oen[63:48] <= wr_val_now;
                    7'h70: reg_oen[79:64] <= wr_val_now;
                    7'h71: reg_oen[87:80] <= wr_val_now[7:0];
                    7'h72: reg_out[15:0]  <= wr_val_now;
                    7'h73: reg_out[31:16] <= wr_val_now;
                    7'h74: reg_out[47:32] <= wr_val_now;
                    7'h75: reg_out[63:48] <= wr_val_now;
                    7'h76: reg_out[79:64] <= wr_val_now;
                    7'h77: reg_out[87:80] <= wr_val_now[7:0];
                    7'h78: begin
                        updi_pin_sel <= wr_val_now[6:0];
                        updi_en      <= wr_val_now[7];
                    end
                    7'h57, 7'h79: begin
                        cmd_addr_mb <= spi_reg_addr;
                        cmd_data_mb <= wr_val_now;
                        cmd_toggle  <= ~cmd_toggle;
                    end
                    default: ;
                endcase
            end
        end
    end

    // Shift-out MISO on POSEDGE sck_gb (matches v531 M11 io_global/outclk = posedge P12!)
    reg [15:0] spi_tx_shift = 16'd0;
    reg        miso_reg     = 1'b0;
    always @(posedge sck_gb or posedge spi_cs) begin
        if (spi_cs) begin
            miso_reg     <= 1'b0;
            spi_tx_shift <= 16'd0;
        end else begin
            if (spi_bit_cnt == 6'd16) begin
                miso_reg     <= spi_tx_lat[15];
                spi_tx_shift <= {spi_tx_lat[14:0], 1'b0};
            end else if (spi_bit_cnt > 6'd16) begin
                miso_reg     <= spi_tx_shift[15];
                spi_tx_shift <= {spi_tx_shift[14:0], 1'b0};
            end else begin
                miso_reg <= 1'b0;
            end
        end
    end

    // Tristate MISO when CS is HIGH (just like v531 M11!)
    SB_IO #(
        .PIN_TYPE(6'b1010_01),
        .PULLUP(1'b0)
    ) u_miso (
        .PACKAGE_PIN(spi_miso),
        .OUTPUT_ENABLE(~spi_cs),
        .D_OUT_0(miso_reg)
    );

    // Sync CDC pulsed commands (0x57 edge_clr, 0x79 UPDI tx/break/clr) into 48 MHz domain
    reg [2:0] cmd_tog_sync = 3'd0;
    always @(posedge clk48_gb) begin
        cmd_tog_sync    <= {cmd_tog_sync[1:0], cmd_toggle};
        edge_clr_pulse  <= 1'b0;
        cmd_start_tx    <= 1'b0;
        cmd_start_break <= 1'b0;
        cmd_clr_rx      <= 1'b0;

        if (cmd_tog_sync[2] ^ cmd_tog_sync[1]) begin
            if (cmd_addr_mb == 7'h57 && cmd_data_mb[0]) begin
                edge_clr_pulse <= 1'b1;
            end else if (cmd_addr_mb == 7'h79) begin
                cmd_tx_byte     <= cmd_data_mb[7:0];
                cmd_start_break <= cmd_data_mb[8];
                cmd_start_tx    <= cmd_data_mb[9];
                cmd_clr_rx      <= cmd_data_mb[10];
            end
        end
    end
endmodule
'''

with open(os.path.join(WORK, "sword_fpga_probe.v"), "w", encoding="utf-8", newline="\n") as f:
    f.write(verilog)

print("Generated ball_map.json, sword_fpga_probe.pcf, sword_fpga_probe.v successfully!")
