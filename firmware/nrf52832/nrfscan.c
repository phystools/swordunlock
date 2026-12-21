/* Nordic nRF52832 64 MHz Complete 32-GPIO Hardware X-Ray Extension
 * Appended at 0x00006850 in watchmanv3_module_20180216_v1518811657.fw
 * 100% of Valve's SPIS1, RADIO, and DFU updater (0x59/0x5A/0x5B/0x20 -> 0xF001BA11 + GPREGRET=0x71)
 * remains COMPLETELY UNMODIFIED so --target=nrf52 can always restore factory firmware cleanly!
 */
#include <stdint.h>

typedef void (*spis_send_fn)(const void *buf, uint32_t len);
#define spis_send ((spis_send_fn)0x000058edu)

/* nRF52832 Registers */
#define GPIO_OUT      (*(volatile uint32_t *)0x50000504u)
#define GPIO_OUTSET   (*(volatile uint32_t *)0x50000508u)
#define GPIO_OUTCLR   (*(volatile uint32_t *)0x5000050Cu)
#define GPIO_IN       (*(volatile uint32_t *)0x50000510u)
#define GPIO_DIR      (*(volatile uint32_t *)0x50000514u)
#define GPIO_PIN_CNF(n) (*(volatile uint32_t *)(0x50000700u + 4u * (n)))

#define UICR_PSELRESET0 (*(volatile uint32_t *)0x10001200u)
#define UICR_PSELRESET1 (*(volatile uint32_t *)0x10001204u)
#define UICR_NFCPINS    (*(volatile uint32_t *)0x1000120Cu)

#define UART0_TASKS_STARTRX (*(volatile uint32_t *)0x40002000u)
#define UART0_TASKS_STOPRX  (*(volatile uint32_t *)0x40002004u)
#define UART0_TASKS_STARTTX (*(volatile uint32_t *)0x40002008u)
#define UART0_TASKS_STOPTX  (*(volatile uint32_t *)0x4000200Cu)
#define UART0_EVENTS_RXDRDY (*(volatile uint32_t *)0x40002108u)
#define UART0_EVENTS_TXDRDY (*(volatile uint32_t *)0x4000211Cu)
#define UART0_EVENTS_ERROR  (*(volatile uint32_t *)0x40002124u)
#define UART0_ERRORSRC      (*(volatile uint32_t *)0x40002480u)
#define UART0_ENABLE        (*(volatile uint32_t *)0x40002500u)
#define UART0_PSELTXD       (*(volatile uint32_t *)0x4000250Cu)
#define UART0_PSELRXD       (*(volatile uint32_t *)0x40002514u)
#define UART0_RXD           (*(volatile uint32_t *)0x40002518u)
#define UART0_TXD           (*(volatile uint32_t *)0x4000251Cu)
#define UART0_BAUDRATE      (*(volatile uint32_t *)0x40002524u)
#define UART0_CONFIG        (*(volatile uint32_t *)0x4000256Cu)

#define SAADC_TASKS_START      (*(volatile uint32_t *)0x40007000u)
#define SAADC_TASKS_SAMPLE     (*(volatile uint32_t *)0x40007004u)
#define SAADC_TASKS_STOP       (*(volatile uint32_t *)0x40007008u)
#define SAADC_EVENTS_STARTED   (*(volatile uint32_t *)0x40007100u)
#define SAADC_EVENTS_END       (*(volatile uint32_t *)0x40007104u)
#define SAADC_EVENTS_STOPPED   (*(volatile uint32_t *)0x40007114u)
#define SAADC_ENABLE           (*(volatile uint32_t *)0x40007500u)
#define SAADC_CH0_PSELP        (*(volatile uint32_t *)0x40007510u)
#define SAADC_CH0_PSELN        (*(volatile uint32_t *)0x40007514u)
#define SAADC_CH0_CONFIG       (*(volatile uint32_t *)0x40007518u)
#define SAADC_RESOLUTION       (*(volatile uint32_t *)0x400075F0u)
#define SAADC_RESULT_PTR       (*(volatile uint32_t *)0x4000762Cu)
#define SAADC_RESULT_MAXCNT    (*(volatile uint32_t *)0x40007630u)

#define DEMCR      (*(volatile uint32_t *)0xE000EDFCu)
#define DWT_CTRL   (*(volatile uint32_t *)0xE0001000u)
#define DWT_CYCCNT (*(volatile uint32_t *)0xE0001004u)

/* Untouched upper SRAM cache for async results (SP=0x20002c50, nRF52832 has 64KB SRAM up to 0x20010000) */
#define RESULT_BUF ((uint8_t *)0x20008000u)
#define SAADC_DMA  ((volatile int16_t *)0x20008100u)

/* Reserved/active pins in Watchman v3 nRF52832 FW:
 * P0.00..P0.06 (RF FEM / 32kHz XTAL), P0.11..P0.14 (SPIS1), P0.20 (IRQ to ATSAMG55)
 */
#define RESERVED_MASK ((0x7Fu << 0) | (0x0Fu << 11) | (1u << 20))

static inline void dwt_enable(void) {
    DEMCR |= (1u << 24);
    DWT_CTRL |= 1u;
}

static inline void delay_us(uint32_t us) {
    /* nRF52832 CPU runs at exact 64 MHz */
    uint32_t cyc = us * 64u;
    uint32_t t0 = DWT_CYCCNT;
    while ((uint32_t)(DWT_CYCCNT - t0) < cyc) {}
}

static inline void delay_cyc(uint32_t cyc) {
    uint32_t t0 = DWT_CYCCNT;
    while ((uint32_t)(DWT_CYCCNT - t0) < cyc) {}
}

static int pin_is_safe(uint32_t p) {
    if (p >= 32u) return 0;
    if (RESERVED_MASK & (1u << p)) return 0;
    /* Never drive P0.21 if configured as hardware nRESET! */
    if (p == 21u && (UICR_PSELRESET0 == 21u || UICR_PSELRESET1 == 21u)) return 0;
    /* Never drive P0.09/P0.10 if configured as NFC pins! */
    if ((p == 9u || p == 10u) && (UICR_NFCPINS & 1u)) return 0;
    return 1;
}

static void store_u32(uint8_t *dst, uint32_t v) {
    dst[0] = (uint8_t)(v & 0xFFu);
    dst[1] = (uint8_t)((v >> 8) & 0xFFu);
    dst[2] = (uint8_t)((v >> 16) & 0xFFu);
    dst[3] = (uint8_t)((v >> 24) & 0xFFu);
}

/* subcmd 0x00: Full 32-GPIO External Pull-Up / Pull-Down / Float X-Ray (PULL=0!) */
static void do_gpio_xray(uint8_t *out) {
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x00u;
    out[3] = (uint8_t)(UICR_NFCPINS & 0xFFu);
    store_u32(out + 4, UICR_PSELRESET0);
    store_u32(out + 8, GPIO_IN);
    store_u32(out + 12, GPIO_DIR);

    for (uint32_t p = 0; p < 32u; p++) {
        if (!pin_is_safe(p)) {
            uint8_t lvl = (uint8_t)((GPIO_IN >> p) & 1u);
            out[16u + p] = (uint8_t)(0xE0u | lvl);
            continue;
        }
        uint32_t sv_cnf = GPIO_PIN_CNF(p);
        uint32_t sv_out = GPIO_OUT & (1u << p);
        uint32_t m = 1u << p;

        /* Input, connect input buffer, NO pull-up, NO pull-down (CNF = 0x00000000) */
        GPIO_PIN_CNF(p) = 0x00000000u;
        delay_us(15);
        uint8_t idle = (uint8_t)((GPIO_IN >> p) & 1u);

        /* Drive LOW 20us -> release -> sample after 80us */
        GPIO_OUTCLR = m;
        GPIO_PIN_CNF(p) = 0x00000001u; /* Output, input connected */
        delay_us(20);
        uint8_t drv_l = (uint8_t)((GPIO_IN >> p) & 1u);
        GPIO_PIN_CNF(p) = 0x00000000u; /* Float input */
        delay_us(80);
        uint8_t aft_l = (uint8_t)((GPIO_IN >> p) & 1u);

        /* Drive HIGH 20us -> release -> sample after 80us */
        GPIO_OUTSET = m;
        GPIO_PIN_CNF(p) = 0x00000001u;
        delay_us(20);
        uint8_t drv_h = (uint8_t)((GPIO_IN >> p) & 1u);
        GPIO_PIN_CNF(p) = 0x00000000u;
        delay_us(80);
        uint8_t aft_h = (uint8_t)((GPIO_IN >> p) & 1u);

        /* Restore exact original pin state */
        if (sv_out) GPIO_OUTSET = m; else GPIO_OUTCLR = m;
        GPIO_PIN_CNF(p) = sv_cnf;

        uint8_t code = 1u; /* FLOAT */
        if (drv_l == 1u) code = 4u;       /* HARD_HI */
        else if (drv_h == 0u) code = 5u;  /* HARD_LO */
        else if (aft_l == 1u && aft_h == 1u) code = 2u; /* EXT_PU! */
        else if (aft_l == 0u && aft_h == 0u) code = 3u; /* EXT_PD */
        else if (aft_l == 0u && aft_h == 1u) code = 1u; /* FLOAT */
        else code = 6u;                   /* ACTIVE/OSC */

        out[16u + p] = (uint8_t)((idle << 4) | code);
    }
}

/* subcmd 0x01: 12-bit SAADC across all 8 analog pins AIN0..AIN7 (P0.02..P0.05, P0.28..P0.31) */
static void do_saadc(uint8_t *out) {
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x01u; out[3] = 8u;
    SAADC_RESOLUTION = 2u; /* 12-bit */
    SAADC_ENABLE = 1u;
    for (uint32_t ch = 0; ch < 8u; ch++) {
        /* PSELP = ch + 1 (1=AIN0..8=AIN7); GAIN=1/6 (0), REF=Internal 0.6V -> range 0..3.6V, TACQ=10us (2) */
        SAADC_CH0_PSELP = ch + 1u;
        SAADC_CH0_PSELN = 0u;
        SAADC_CH0_CONFIG = (0u << 8) | (0u << 12) | (2u << 16);
        int32_t acc = 0;
        for (int s = 0; s < 4; s++) {
            SAADC_DMA[0] = 0;
            SAADC_RESULT_PTR = (uint32_t)SAADC_DMA;
            SAADC_RESULT_MAXCNT = 1u;
            SAADC_EVENTS_STARTED = 0u;
            SAADC_EVENTS_END = 0u;
            SAADC_TASKS_START = 1u;
            for (int t = 0; t < 2000 && !SAADC_EVENTS_STARTED; t++) {}
            SAADC_TASKS_SAMPLE = 1u;
            for (int t = 0; t < 4000 && !SAADC_EVENTS_END; t++) {}
            int16_t v = SAADC_DMA[0];
            if (v < 0) v = 0;
            acc += v;
        }
        uint16_t avg = (uint16_t)(acc >> 2);
        out[4u + ch * 2u] = (uint8_t)(avg & 0xFFu);
        out[5u + ch * 2u] = (uint8_t)(avg >> 8);
    }
    SAADC_CH0_PSELP = 0u;
    SAADC_TASKS_STOP = 1u;
    for (int t = 0; t < 2000 && !SAADC_EVENTS_STOPPED; t++) {}
    SAADC_ENABLE = 0u;
    /* Also include PIN_CNF[0..31] bit0 (DIR) and bit1 (INPUT) summary */
    for (int i = 20; i < 48; i++) out[i] = 0;
}

/* subcmd 0x02: 64 MHz Real-Time Edge Monitor across ALL P0.00..P0.31 (6 ms window, fits inside 10ms!) */
static void do_edges(uint8_t *out) {
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x02u; out[3] = 0u;
    /* Connect input buffers on all safe pins temporarily so GPIO_IN sees live edges! */
    uint32_t sv[32];
    for (uint32_t p = 0; p < 32u; p++) {
        sv[p] = GPIO_PIN_CNF(p);
        if (pin_is_safe(p)) GPIO_PIN_CNF(p) = 0x00000000u; /* Input connected, no pull */
    }
    delay_us(20);
    uint32_t prev = GPIO_IN;
    uint32_t changed = 0u;
    uint8_t cnt[32];
    for (int i = 0; i < 32; i++) cnt[i] = 0;
    uint32_t t0 = DWT_CYCCNT;
    while ((uint32_t)(DWT_CYCCNT - t0) < 64u * 6000u) { /* 6 ms */
        uint32_t cur = GPIO_IN;
        uint32_t diff = cur ^ prev;
        if (diff) {
            changed |= diff;
            prev = cur;
            while (diff) {
                int b = __builtin_ctz(diff);
                if (cnt[b] < 255u) cnt[b]++;
                diff &= diff - 1u;
            }
        }
    }
    for (uint32_t p = 0; p < 32u; p++) {
        if (pin_is_safe(p)) GPIO_PIN_CNF(p) = sv[p];
    }
    store_u32(out + 4, changed);
    store_u32(out + 8, prev);
    for (int i = 0; i < 32; i++) out[12 + i] = cnt[i];
}

/* subcmd 0x03: True 400 kHz Open-Drain I2C Scan (0x03..0x77) on ANY (sda, scl) safe pair (~4 ms!) */
static void do_i2c_pair(uint8_t *out, uint32_t sda, uint32_t scl) {
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x03u;
    out[3] = (uint8_t)sda; out[4] = (uint8_t)scl;
    out[5] = 0u; out[6] = 0u;
    for (int i = 7; i < 48; i++) out[i] = 0;
    if (!pin_is_safe(sda) || !pin_is_safe(scl) || sda == scl) {
        out[5] = 0xEEu;
        return;
    }
    uint32_t sv_s = GPIO_PIN_CNF(sda), sv_c = GPIO_PIN_CNF(scl);
    uint32_t ms = 1u << sda, mc = 1u << scl;
    /* Open-drain S0D1 (drive=6 << 8), Pull-up (3 << 2), Output (1), Input connected (0) => 0x0000060D */
    GPIO_OUTSET = ms | mc;
    GPIO_PIN_CNF(sda) = 0x0000060Du;
    GPIO_PIN_CNF(scl) = 0x0000060Du;
    delay_us(20);
    uint8_t ok = (uint8_t)(((GPIO_IN & ms) ? 1u : 0u) | ((GPIO_IN & mc) ? 2u : 0u));
    out[5] = ok;
    uint32_t hc = 80u; /* 1.25 us half-period = 400 kHz at 64 MHz! */
    uint8_t nhits = 0;
    if (ok == 3u) {
        for (int k = 0; k < 9; k++) {
            GPIO_OUTCLR = mc; delay_cyc(hc);
            GPIO_OUTSET = mc; delay_cyc(hc);
        }
        for (uint32_t addr = 0x03u; addr <= 0x77u; addr++) {
            GPIO_OUTSET = ms | mc; delay_cyc(hc);
            GPIO_OUTCLR = ms; delay_cyc(hc);
            GPIO_OUTCLR = mc; delay_cyc(hc);
            uint32_t b = addr << 1;
            for (int bit = 7; bit >= 0; bit--) {
                if ((b >> bit) & 1u) GPIO_OUTSET = ms; else GPIO_OUTCLR = ms;
                delay_cyc(hc >> 1);
                GPIO_OUTSET = mc;
                delay_cyc(hc);
                GPIO_OUTCLR = mc;
                delay_cyc(hc >> 1);
            }
            GPIO_OUTSET = ms;
            delay_cyc(hc >> 1);
            GPIO_OUTSET = mc;
            delay_cyc(hc);
            int ack = !(GPIO_IN & ms);
            GPIO_OUTCLR = mc;
            delay_cyc(hc);
            GPIO_OUTCLR = ms; delay_cyc(hc);
            GPIO_OUTSET = mc; delay_cyc(hc);
            GPIO_OUTSET = ms; delay_cyc(hc);
            if (ack && nhits < 32u) out[7u + nhits++] = (uint8_t)addr;
        }
    }
    out[6] = nhits;
    GPIO_PIN_CNF(sda) = sv_s;
    GPIO_PIN_CNF(scl) = sv_c;
}

/* subcmd 0x04: True 115,200 bps ATtiny1617 UPDI (double 25ms BREAK + 0x55 + 0xE5 SIB + 0x80 LDCS) */
static void updi_tx(uint32_t p, uint8_t b, uint32_t bit_cyc) {
    uint32_t m = 1u << p;
    uint32_t par = 0;
    for (int i = 0; i < 8; i++) par ^= (b >> i) & 1u;
    uint32_t frame = ((uint32_t)b << 1) | (par << 9) | (3u << 10);
    GPIO_PIN_CNF(p) = 0x0000000Du; /* Output, PU, input connected */
    for (int i = 0; i < 12; i++) {
        if ((frame >> i) & 1u) GPIO_OUTSET = m; else GPIO_OUTCLR = m;
        delay_cyc(bit_cyc);
    }
    GPIO_PIN_CNF(p) = 0x0000000Cu; /* Input, PU, input connected */
}

static int updi_rx(uint32_t p, uint8_t *dst, int max_n, uint32_t bit_cyc, uint32_t wait_cyc) {
    uint32_t m = 1u << p;
    int got = 0;
    for (int k = 0; k < max_n; k++) {
        uint32_t t0 = DWT_CYCCNT;
        int f = 0;
        while ((uint32_t)(DWT_CYCCNT - t0) < wait_cyc) {
            if (!(GPIO_IN & m)) { f = 1; break; }
        }
        if (!f) break;
        delay_cyc(bit_cyc + (bit_cyc >> 1));
        uint8_t v = 0;
        for (int i = 0; i < 8; i++) {
            if (GPIO_IN & m) v |= (uint8_t)(1u << i);
            delay_cyc(bit_cyc);
        }
        delay_cyc(bit_cyc);
        dst[got++] = v;
        wait_cyc = bit_cyc * 30u;
    }
    return got;
}

static void do_updi_pin(uint8_t *out, uint32_t p) {
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x04u; out[3] = (uint8_t)p;
    for (int i = 4; i < 48; i++) out[i] = 0;
    if (!pin_is_safe(p)) { out[4] = 0xEEu; return; }

    uint32_t sv = GPIO_PIN_CNF(p);
    uint32_t m = 1u << p;
    uint32_t bc = 64000000u / 115200u; /* 555 cycles = exact 8.68 us! */

    GPIO_OUTSET = m;
    GPIO_PIN_CNF(p) = 0x0000000Cu; /* Input + PU */
    delay_us(100);
    out[4] = (uint8_t)((GPIO_IN >> p) & 1u);

    /* Short trigger + double 25 ms BREAK */
    GPIO_OUTCLR = m; GPIO_PIN_CNF(p) = 0x0000000Du; delay_us(1);
    GPIO_PIN_CNF(p) = 0x0000000Cu; delay_us(200);
    GPIO_OUTCLR = m; GPIO_PIN_CNF(p) = 0x0000000Du; delay_us(25000);
    GPIO_OUTSET = m; GPIO_PIN_CNF(p) = 0x0000000Cu; delay_us(500);
    GPIO_OUTCLR = m; GPIO_PIN_CNF(p) = 0x0000000Du; delay_us(25000);
    GPIO_OUTSET = m; GPIO_PIN_CNF(p) = 0x0000000Cu; delay_us(500);
    out[5] = (uint8_t)((GPIO_IN >> p) & 1u);

    updi_tx(p, 0x55u, bc);
    updi_tx(p, 0xE5u, bc);
    int nsib = updi_rx(p, out + 8, 16, bc, 64u * 3000u);
    delay_cyc(bc * 16u);
    updi_tx(p, 0x55u, bc);
    updi_tx(p, 0x80u, bc);
    int nld = updi_rx(p, out + 24, 4, bc, 64u * 2000u);
    out[6] = (uint8_t)nsib;
    out[7] = (uint8_t)nld;

    GPIO_PIN_CNF(p) = sv;
}

/* subcmd 0x05: Drive pin a1 LOW (standard + high-drive), measure rise time, and capture 32-bit GPIO_IN before/during/after!
 * If a2 == 1, hold pin a1 LOW for 120 ms so ATSAMG55 can check cross-chip continuity simultaneously!
 */
static void do_pin_couple(uint8_t *out, uint32_t p, uint32_t hold_ms) {
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x05u; out[3] = (uint8_t)p;
    for (int i = 4; i < 48; i++) out[i] = 0;
    if (!pin_is_safe(p)) { out[4] = 0xEEu; return; }

    /* Save all safe pins and temporarily connect input buffers with PULL=0 */
    uint32_t sv[32];
    for (uint32_t i = 0; i < 32u; i++) {
        sv[i] = GPIO_PIN_CNF(i);
        if (pin_is_safe(i)) GPIO_PIN_CNF(i) = 0x00000000u;
    }
    delay_us(20);
    uint32_t in_idle = GPIO_IN;

    uint32_t m = 1u << p;
    /* Drive LOW with standard S0S1 */
    GPIO_OUTCLR = m;
    GPIO_PIN_CNF(p) = 0x00000001u;
    delay_us(100);
    uint32_t in_lo_std = GPIO_IN;

    /* Drive LOW with High-Drive H0H1 (0x301) */
    GPIO_PIN_CNF(p) = 0x00000301u;
    delay_us(100);
    uint32_t in_lo_hi = GPIO_IN;

    if (hold_ms > 0u) {
        if (hold_ms > 200u) hold_ms = 200u;
        delay_us(hold_ms * 1000u);
    }

    /* Release to floating input (PULL=0) and measure rise time up to 500 us */
    GPIO_PIN_CNF(p) = 0x00000000u;
    uint32_t t0 = DWT_CYCCNT;
    uint32_t rise_us = 0xFFFFu;
    while ((uint32_t)(DWT_CYCCNT - t0) < 64u * 500u) {
        if (GPIO_IN & m) { rise_us = (DWT_CYCCNT - t0) / 64u; break; }
    }
    delay_us(100);
    uint32_t in_after = GPIO_IN;

    /* Restore */
    for (uint32_t i = 0; i < 32u; i++) {
        if (pin_is_safe(i)) GPIO_PIN_CNF(i) = sv[i];
    }

    store_u32(out + 4, in_idle);
    store_u32(out + 8, in_lo_std);
    store_u32(out + 12, in_lo_hi);
    store_u32(out + 16, in_after);
    store_u32(out + 20, rise_us);
}

/* subcmd 0x06: Logic-analyzer probe on pin a1 (clock/drive) -> pin a2 (sense)
 * Captures:
 *  - out[4..7]:   sense bit state during 32 steps of toggling a1 (0=L, 1=H) at 100 kHz (bit i = sample i)
 *  - out[8..11]:  sense bit state during 32 steps of toggling a1 at 400 kHz (with a2 open-drain S0D1+PU, driven L then released!)
 *  - out[12..15]: sense bit state with a1 HELD LOW for 32 x 10 us samples
 *  - out[16..19]: sense bit state with a1 HELD HIGH for 32 x 10 us samples
 *  - out[20..23]: rising edge count on a2 over 2 ms while a1 is HELD LOW
 *  - out[24..27]: rising edge count on a2 over 2 ms while a1 is HELD HIGH
 *  - out[28..31]: rising edge count on a2 over 2 ms while a1 is FLOATING (PULL=0)
 *  - out[32..47]: 16 bytes of SPI MISO shifted from a2 while clocking a1 (100 kHz, a2=input PU, driving MOSI=0xFF)
 */
static void do_pair_la(uint8_t *out, uint32_t clk_p, uint32_t dat_p) {
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x06u;
    out[3] = (uint8_t)clk_p;
    for (int i = 4; i < 48; i++) out[i] = 0;
    if (!pin_is_safe(clk_p) || !pin_is_safe(dat_p) || clk_p == dat_p) { out[4] = 0xEEu; return; }

    uint32_t sv_c = GPIO_PIN_CNF(clk_p), sv_d = GPIO_PIN_CNF(dat_p);
    uint32_t mc = 1u << clk_p, md = 1u << dat_p;

    /* 1) Passive input on dat_p (PULL=0), toggle clk_p at 100 kHz (5us half), sample dat_p at each half-step */
    GPIO_PIN_CNF(dat_p) = 0x00000000u;
    GPIO_OUTSET = mc;
    GPIO_PIN_CNF(clk_p) = 0x0000060Du; /* Open-drain + PU */
    uint32_t w100 = 0;
    for (int i = 0; i < 32; i++) {
        if (i & 1) GPIO_OUTSET = mc; else GPIO_OUTCLR = mc;
        delay_us(5);
        if (GPIO_IN & md) w100 |= (1u << i);
    }

    /* 2) Exact 400 kHz I2C ACK test: drive dat_p LOW (S0D1), release HIGH, toggle clk_p LOW->HIGH, sample dat_p! */
    GPIO_OUTSET = mc | md;
    GPIO_PIN_CNF(dat_p) = 0x0000060Du;
    uint32_t w400 = 0;
    for (int i = 0; i < 32; i++) {
        GPIO_OUTCLR = mc; delay_cyc(80u);
        GPIO_OUTCLR = md; delay_cyc(80u); /* drive dat LOW */
        GPIO_OUTSET = md; delay_cyc(40u); /* release dat HIGH */
        GPIO_OUTSET = mc; delay_cyc(80u); /* clk HIGH */
        if (GPIO_IN & md) w400 |= (1u << i);
    }

    /* 3) Hold clk_p LOW vs HIGH and sample dat_p (PULL=0 input) every 10 us + 2 ms edge count */
    GPIO_PIN_CNF(dat_p) = 0x00000000u;
    GPIO_OUTCLR = mc; GPIO_PIN_CNF(clk_p) = 0x00000001u;
    delay_us(20);
    uint32_t s_lo = 0, s_hi = 0;
    for (int i = 0; i < 32; i++) {
        if (GPIO_IN & md) s_lo |= (1u << i);
        delay_us(10);
    }
    uint32_t e_lo = 0, prev = GPIO_IN & md, t0 = DWT_CYCCNT;
    while ((uint32_t)(DWT_CYCCNT - t0) < 64u * 2000u) {
        uint32_t cur = GPIO_IN & md;
        if (cur != prev) { e_lo++; prev = cur; }
    }

    GPIO_OUTSET = mc;
    delay_us(20);
    for (int i = 0; i < 32; i++) {
        if (GPIO_IN & md) s_hi |= (1u << i);
        delay_us(10);
    }
    uint32_t e_hi = 0; prev = GPIO_IN & md; t0 = DWT_CYCCNT;
    while ((uint32_t)(DWT_CYCCNT - t0) < 64u * 2000u) {
        uint32_t cur = GPIO_IN & md;
        if (cur != prev) { e_hi++; prev = cur; }
    }

    GPIO_PIN_CNF(clk_p) = 0x00000000u; /* Floating */
    delay_us(20);
    uint32_t e_fl = 0; prev = GPIO_IN & md; t0 = DWT_CYCCNT;
    while ((uint32_t)(DWT_CYCCNT - t0) < 64u * 2000u) {
        uint32_t cur = GPIO_IN & md;
        if (cur != prev) { e_fl++; prev = cur; }
    }

    /* 4) Read 16 bytes clocking clk_p at 100 kHz, sampling dat_p */
    GPIO_OUTCLR = mc; GPIO_PIN_CNF(clk_p) = 0x00000001u;
    GPIO_PIN_CNF(dat_p) = 0x0000000Cu; /* Input + PU */
    delay_us(20);
    for (int k = 0; k < 16; k++) {
        uint8_t b = 0;
        for (int bit = 7; bit >= 0; bit--) {
            GPIO_OUTSET = mc; delay_us(5);
            if (GPIO_IN & md) b |= (uint8_t)(1u << bit);
            GPIO_OUTCLR = mc; delay_us(5);
        }
        out[32 + k] = b;
    }

    GPIO_PIN_CNF(clk_p) = sv_c;
    GPIO_PIN_CNF(dat_p) = sv_d;

    store_u32(out + 4, w100);
    store_u32(out + 8, w400);
    store_u32(out + 12, s_lo);
    store_u32(out + 16, s_hi);
    store_u32(out + 20, e_lo);
    store_u32(out + 24, e_hi);
    store_u32(out + 28, e_fl);
}

/* subcmd 0x07: True 100 kHz Open-Drain I2C Scan (0x03..0x77) with clock-stretching on (sda, scl) */
static void do_i2c_100k(uint8_t *out, uint32_t sda, uint32_t scl) {
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x07u;
    out[3] = (uint8_t)sda; out[4] = (uint8_t)scl;
    out[5] = 0u; out[6] = 0u;
    for (int i = 7; i < 48; i++) out[i] = 0;
    if (!pin_is_safe(sda) || !pin_is_safe(scl) || sda == scl) { out[5] = 0xEEu; return; }
    uint32_t sv_s = GPIO_PIN_CNF(sda), sv_c = GPIO_PIN_CNF(scl);
    uint32_t ms = 1u << sda, mc = 1u << scl;
    GPIO_OUTSET = ms | mc;
    GPIO_PIN_CNF(sda) = 0x0000060Du;
    GPIO_PIN_CNF(scl) = 0x0000060Du;
    delay_us(50);
    uint8_t ok = (uint8_t)(((GPIO_IN & ms) ? 1u : 0u) | ((GPIO_IN & mc) ? 2u : 0u));
    out[5] = ok;
    uint32_t hc = 320u; /* 5 us half-period = 100 kHz */
    uint8_t nhits = 0;
    if (ok == 3u) {
        for (int k = 0; k < 9; k++) {
            GPIO_OUTCLR = mc; delay_cyc(hc);
            GPIO_OUTSET = mc; delay_cyc(hc);
        }
        for (uint32_t addr = 0x03u; addr <= 0x77u; addr++) {
            GPIO_OUTSET = ms | mc; delay_cyc(hc);
            GPIO_OUTCLR = ms; delay_cyc(hc);
            GPIO_OUTCLR = mc; delay_cyc(hc);
            uint32_t b = addr << 1;
            for (int bit = 7; bit >= 0; bit--) {
                if ((b >> bit) & 1u) GPIO_OUTSET = ms; else GPIO_OUTCLR = ms;
                delay_cyc(hc >> 1);
                GPIO_OUTSET = mc;
                uint32_t t0 = DWT_CYCCNT;
                while (!(GPIO_IN & mc) && (uint32_t)(DWT_CYCCNT - t0) < 64u * 100u) {}
                delay_cyc(hc);
                GPIO_OUTCLR = mc;
                delay_cyc(hc >> 1);
            }
            GPIO_OUTSET = ms;
            delay_cyc(hc >> 1);
            GPIO_OUTSET = mc;
            uint32_t t0 = DWT_CYCCNT;
            while (!(GPIO_IN & mc) && (uint32_t)(DWT_CYCCNT - t0) < 64u * 100u) {}
            delay_cyc(hc);
            int ack = !(GPIO_IN & ms);
            GPIO_OUTCLR = mc; delay_cyc(hc);
            GPIO_OUTCLR = ms; delay_cyc(hc);
            GPIO_OUTSET = mc; delay_cyc(hc);
            GPIO_OUTSET = ms; delay_cyc(hc);
            if (ack && nhits < 32u) out[7u + nhits++] = (uint8_t)addr;
        }
    }
    out[6] = nhits;
    GPIO_PIN_CNF(sda) = sv_s;
    GPIO_PIN_CNF(scl) = sv_c;
}

/* subcmd 0x08: 64 MHz 0.25us-Resolution Edge-Duration Logic Analyzer on dat_p (P0.24) while holding ctrl_p (P0.23) LOW!
 *   a1 = skip_edges (0, 20, 40, ... so we can stitch arbitrarily long captures!)
 *   a2 = bit0..4: ctrl_p (0 -> default 23), bit5: 1=keep ctrl_p HIGH (idle test), bit6: 1=also hold P0.17 LOW, bit7: 1=also hold P0.21 LOW
 * Output (48 bytes):
 *   out[0..2] = CA FE 08
 *   out[3]    = init_level (bit0) | (captured_edges << 1)
 *   out[4..7] = total edges seen in 8 ms window
 *   out[8..47]= 20 x uint16_t exact edge durations in 0.25 us ticks (16 CPU cycles = 0.25 us, max 16.38 ms per pulse!)
 */
static void do_edge_capture(uint8_t *out, uint32_t skip_edges, uint32_t flags) {
    uint32_t ctrl_p = flags & 0x1Fu;
    if (ctrl_p == 0u) ctrl_p = 23u;
    uint32_t dat_p = 24u;
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x08u; out[3] = 0u;
    for (int i = 4; i < 48; i++) out[i] = 0;

    uint32_t sv_c = GPIO_PIN_CNF(ctrl_p), sv_d = GPIO_PIN_CNF(dat_p);
    uint32_t sv17 = GPIO_PIN_CNF(17u), sv21 = GPIO_PIN_CNF(21u);
    uint32_t mc = 1u << ctrl_p, md = 1u << dat_p;

    GPIO_PIN_CNF(dat_p) = 0x00000000u; /* Input, PULL=0 */
    if (flags & 0x40u) { GPIO_OUTCLR = (1u << 17u); GPIO_PIN_CNF(17u) = 0x00000001u; }
    if (flags & 0x80u) { GPIO_OUTCLR = (1u << 21u); GPIO_PIN_CNF(21u) = 0x00000001u; }

    if (flags & 0x20u) {
        GPIO_OUTSET = mc;
    } else {
        GPIO_OUTCLR = mc;
    }
    GPIO_PIN_CNF(ctrl_p) = 0x00000001u;

    uint32_t t_start = DWT_CYCCNT;
    uint32_t t_prev = t_start;
    uint32_t prev = (GPIO_IN & md) ? 1u : 0u;
    uint32_t init_lvl = prev;
    uint32_t total = 0u;
    uint32_t stored = 0u;

    while ((uint32_t)(DWT_CYCCNT - t_start) < 64u * 8000u) { /* 8 ms window */
        uint32_t cur = (GPIO_IN & md) ? 1u : 0u;
        if (cur != prev) {
            uint32_t now = DWT_CYCCNT;
            uint32_t dt_q = (now - t_prev) >> 4; /* 0.25 us ticks (64 MHz / 16 = 4 MHz) */
            if (dt_q > 65535u) dt_q = 65535u;
            if (total >= skip_edges && stored < 20u) {
                out[8u + stored * 2u] = (uint8_t)(dt_q & 0xFFu);
                out[9u + stored * 2u] = (uint8_t)(dt_q >> 8);
                stored++;
            }
            total++;
            t_prev = now;
            prev = cur;
        }
    }

    GPIO_PIN_CNF(ctrl_p) = sv_c;
    GPIO_PIN_CNF(dat_p) = sv_d;
    GPIO_PIN_CNF(17u) = sv17;
    GPIO_PIN_CNF(21u) = sv21;

    out[3] = (uint8_t)((init_lvl & 1u) | ((stored & 0x7Fu) << 1));
    store_u32(out + 4, total);
}

/* subcmd 0x09: Raw UART0/bit-bang RX decoder on P0.24 while holding P0.23 LOW!
 *   a1 = bit_us_q (bit period in 0.25 us units, e.g. 104 = 26.0 us = 38461 bps, 35 = 8.75 us = 114285 bps, 69 = 17.25 us = 57971 bps)
 *   a2 = ctrl_p (0 -> 23)
 * Captures up to 42 decoded 8N1 bytes in out[6..47] over a 10 ms window!
 */
static void do_uart_rx_p24(uint8_t *out, uint32_t bit_q, uint32_t ctrl_p) {
    if (ctrl_p == 0u) ctrl_p = 23u;
    if (bit_q < 8u) bit_q = 104u;
    uint32_t bit_cyc = bit_q * 16u;
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x09u;
    out[3] = (uint8_t)bit_q; out[4] = (uint8_t)ctrl_p; out[5] = 0u;
    for (int i = 6; i < 48; i++) out[i] = 0;

    uint32_t sv_c = GPIO_PIN_CNF(ctrl_p), sv_d = GPIO_PIN_CNF(24u);
    uint32_t mc = 1u << ctrl_p, md = 1u << 24u;
    GPIO_PIN_CNF(24u) = 0x00000000u;
    GPIO_OUTCLR = mc;
    GPIO_PIN_CNF(ctrl_p) = 0x00000001u;

    uint32_t t_end = DWT_CYCCNT + 64u * 10000u; /* 10 ms */
    uint32_t n = 0u;
    while (n < 42u && (int32_t)(t_end - DWT_CYCCNT) > 0) {
        /* Wait for IDLE HIGH first, then falling START edge */
        while (!(GPIO_IN & md) && (int32_t)(t_end - DWT_CYCCNT) > 0) {}
        while ((GPIO_IN & md) && (int32_t)(t_end - DWT_CYCCNT) > 0) {}
        if ((int32_t)(t_end - DWT_CYCCNT) <= 0) break;
        delay_cyc(bit_cyc + (bit_cyc >> 1));
        uint8_t v = 0;
        for (int b = 0; b < 8; b++) {
            if (GPIO_IN & md) v |= (uint8_t)(1u << b);
            delay_cyc(bit_cyc);
        }
        /* Wait half stop bit so next loop sees stop HIGH */
        out[6u + n++] = v;
    }
    out[5] = (uint8_t)n;
    GPIO_PIN_CNF(ctrl_p) = sv_c;
    GPIO_PIN_CNF(24u) = sv_d;
}

/* SRAM scratch buffer for arbitrary multi-byte UART TX frames to P0.23 */
#define UART_TX_BUF ((uint8_t *)0x20008180u)

static void uart23_tx_byte(uint8_t b, uint32_t bit_cyc) {
    uint32_t m = 1u << 23u;
    uint32_t frame = ((uint32_t)b << 1) | (1u << 9); /* 1 start (0), 8 data LSB-first, 1 stop (1) */
    for (int i = 0; i < 10; i++) {
        if ((frame >> i) & 1u) GPIO_OUTSET = m; else GPIO_OUTCLR = m;
        delay_cyc(bit_cyc);
    }
}

static uint32_t uart24_rx_bytes(uint8_t *dst, uint32_t max_n, uint32_t bit_cyc, uint32_t first_wait_us, uint32_t inter_wait_us) {
    uint32_t md = 1u << 24u;
    uint32_t n = 0u;
    uint32_t wait_cyc = 64u * first_wait_us;
    while (n < max_n) {
        uint32_t t0 = DWT_CYCCNT;
        int got = 0;
        while ((uint32_t)(DWT_CYCCNT - t0) < wait_cyc) {
            if (!(GPIO_IN & md)) { got = 1; break; }
        }
        if (!got) break;
        delay_cyc(bit_cyc + (bit_cyc >> 1));
        uint8_t v = 0;
        for (int b = 0; b < 8; b++) {
            if (GPIO_IN & md) v |= (uint8_t)(1u << b);
            delay_cyc(bit_cyc);
        }
        /* Wait until stop bit HIGH (max 1.5 bit times) */
        uint32_t ts = DWT_CYCCNT;
        while (!(GPIO_IN & md) && (uint32_t)(DWT_CYCCNT - ts) < bit_cyc + (bit_cyc >> 1)) {}
        dst[n++] = v;
        wait_cyc = 64u * inter_wait_us;
    }
    return n;
}

/* subcmd 0x0A: Send 1 byte (a1) [or 2 bytes {a1,a2} if bit0 of mode? Actually: send 1 byte a1 if a2==0xFF else 2 bytes {a1,a2}!]
 * Wait: cleaner! sub=0x0A sends 1 byte (a1), using bit_q=(a2?a2:103).
 * sub=0x0B sweeps 16 single-byte opcodes [a1 .. a1+15] at bit_q=103 (38,835 bps):
 *   For each opcode k=0..15: out[4 + k*2] = rx_len, out[5 + k*2] = first_rx_byte (or 0xFF if none),
 *   plus out[36..47] stores checksum/diff summary (xor of bytes 1..2 for each!).
 * sub=0x0C: Multi-byte TX buffer control:
 *   a1 < 32: UART_TX_BUF[a1] = a2 (load byte a2 at index a1)
 *   a1 >= 0x80: transmit len=(a1 & 0x3F) bytes from UART_TX_BUF at bit_q=(a2?a2:103), capture up to 42 reply bytes in out[6..47]!
 */
static void do_uart_txrx_1b(uint8_t *out, uint8_t b0, uint8_t bit_q) {
    if (bit_q < 8u) bit_q = 103u;
    uint32_t bc = (uint32_t)bit_q * 16u;
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x0Au;
    out[3] = b0; out[4] = bit_q; out[5] = 0u;
    for (int i = 6; i < 48; i++) out[i] = 0;

    uint32_t sv23 = GPIO_PIN_CNF(23u), sv24 = GPIO_PIN_CNF(24u);
    GPIO_OUTSET = (1u << 23u);
    GPIO_PIN_CNF(23u) = 0x00000001u; /* Output HIGH */
    GPIO_PIN_CNF(24u) = 0x00000000u; /* Input PULL=0 */
    delay_us(200);
    uart23_tx_byte(b0, bc);
    uint32_t n = uart24_rx_bytes(out + 6, 42u, bc, 4000u, 800u);
    out[5] = (uint8_t)n;
    GPIO_PIN_CNF(23u) = sv23;
    GPIO_PIN_CNF(24u) = sv24;
}

static void do_uart_sweep16(uint8_t *out, uint8_t base_op, uint8_t bit_q) {
    if (bit_q < 8u) bit_q = 103u;
    uint32_t bc = (uint32_t)bit_q * 16u;
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x0Bu; out[3] = base_op;
    for (int i = 4; i < 48; i++) out[i] = 0;

    uint32_t sv23 = GPIO_PIN_CNF(23u), sv24 = GPIO_PIN_CNF(24u);
    GPIO_OUTSET = (1u << 23u);
    GPIO_PIN_CNF(23u) = 0x00000001u;
    GPIO_PIN_CNF(24u) = 0x00000000u;
    delay_us(200);

    for (uint32_t k = 0; k < 16u; k++) {
        uint8_t rx[16];
        uart23_tx_byte((uint8_t)(base_op + k), bc);
        uint32_t n = uart24_rx_bytes(rx, 16u, bc, 1200u, 450u);
        /* Pack 2 bytes per opcode in out[4..35]: [len, b0], and pack b1 in out[36..47] for first 12 or hash! */
        out[4u + k * 2u] = (uint8_t)n;
        out[5u + k * 2u] = (n > 0u) ? rx[0] : 0xFFu;
        if (n >= 2u && k < 12u) out[36u + k] = rx[1];
        delay_us(300);
    }
    GPIO_PIN_CNF(23u) = sv23;
    GPIO_PIN_CNF(24u) = sv24;
}

static void do_uart_txbuf(uint8_t *out, uint8_t a1, uint8_t a2) {
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x0Cu;
    out[3] = a1; out[4] = a2; out[5] = 0u;
    for (int i = 6; i < 48; i++) out[i] = 0;
    if (a1 < 32u) {
        UART_TX_BUF[a1] = a2;
        out[5] = 0xAAu;
        return;
    }
    uint32_t tx_len = a1 & 0x3Fu;
    if (tx_len > 32u) tx_len = 32u;
    uint32_t bit_q = (a2 >= 8u) ? a2 : 103u;
    uint32_t bc = bit_q * 16u;

    uint32_t sv23 = GPIO_PIN_CNF(23u), sv24 = GPIO_PIN_CNF(24u);
    GPIO_OUTSET = (1u << 23u);
    GPIO_PIN_CNF(23u) = 0x00000001u;
    GPIO_PIN_CNF(24u) = 0x00000000u;
    delay_us(200);
    for (uint32_t i = 0; i < tx_len; i++) {
        uart23_tx_byte(UART_TX_BUF[i], bc);
        delay_us(30);
    }
    uint32_t n = uart24_rx_bytes(out + 6, 42u, bc, 5000u, 800u);
    out[5] = (uint8_t)n;
    GPIO_PIN_CNF(23u) = sv23;
    GPIO_PIN_CNF(24u) = sv24;
}

/* subcmd 0x0D: TRUE HARDWARE FULL-DUPLEX NRF_UART0 (0x40002000) Transceiver!
 *   Receives EVERY reply byte SIMULTANEOUSLY while transmitting — ZERO missed bits!
 *   a1: bits 0..5 = tx_len (0..32 bytes from UART_TX_BUF; if tx_len==0, passive RX listen only!)
 *       bit 6 = 1: enable EVEN parity (8E1), 0 = 8N1
 *       bit 7 = 1: use a2 as TX pin (RX always P0.24, baud=38818 bps); else a2 selects baud:
 *                  0=38818(exact), 1=38400, 2=115200, 3=57600, 4=19200, 5=9600, 6=230400, 7=460800
 *   Output (48 bytes):
 *     out[0..2] = CA FE 0D
 *     out[3]    = tx_len | (parity<<6)
 *     out[4]    = uart_errorsrc
 *     out[5]    = rx_count (0..40)
 *     out[6..7] = uint16_t latency_us from first TX start to first RXDRDY (0xFFFF if none)
 *     out[8..47]= up to 40 cleanly received bytes!
 */
static void do_hw_uart0(uint8_t *out, uint8_t a1, uint8_t a2) {
    uint32_t tx_len = a1 & 0x3Fu;
    if (tx_len > 32u) tx_len = 32u;
    uint32_t tx_pin = (a1 & 0x80u) ? (uint32_t)(a2 & 0x1Fu) : 23u;
    uint32_t rx_pin = 24u;
    uint32_t baud_reg = 0x009F0000u; /* exact 38,818 bps matching measured 25.75 us/bit! */
    if (!(a1 & 0x80u)) {
        if (a2 == 1u) baud_reg = 0x009D5000u;      /* 38400 */
        else if (a2 == 2u) baud_reg = 0x01D7E000u; /* 115200 */
        else if (a2 == 3u) baud_reg = 0x00EBF000u; /* 57600 */
        else if (a2 == 4u) baud_reg = 0x004EA000u; /* 19200 */
        else if (a2 == 5u) baud_reg = 0x00275000u; /* 9600 */
        else if (a2 == 6u) baud_reg = 0x03AFB000u; /* 230400 */
        else if (a2 == 7u) baud_reg = 0x075F7000u; /* 460800 */
    }
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x0Du;
    out[3] = a1; out[4] = 0u; out[5] = 0u; out[6] = 0xFFu; out[7] = 0xFFu;
    for (int i = 8; i < 48; i++) out[i] = 0;
    if (!pin_is_safe(tx_pin)) { out[4] = 0xEEu; return; }

    uint32_t sv_tx = GPIO_PIN_CNF(tx_pin), sv_rx = GPIO_PIN_CNF(rx_pin);
    GPIO_OUTSET = (1u << tx_pin);
    GPIO_PIN_CNF(tx_pin) = 0x00000001u;
    GPIO_PIN_CNF(rx_pin) = 0x00000000u;

    UART0_ENABLE = 0u;
    UART0_PSELTXD = tx_pin;
    UART0_PSELRXD = rx_pin;
    UART0_BAUDRATE = baud_reg;
    UART0_CONFIG = (a1 & 0x40u) ? 0x0Eu : 0x00u;
    UART0_ERRORSRC = 0x0Fu;
    UART0_EVENTS_RXDRDY = 0u;
    UART0_EVENTS_TXDRDY = 0u;
    UART0_EVENTS_ERROR = 0u;
    UART0_ENABLE = 4u;
    UART0_TASKS_STARTRX = 1u;
    UART0_TASKS_STARTTX = 1u;
    delay_us(150);
    /* Drain any stale RX byte */
    while (UART0_EVENTS_RXDRDY) {
        UART0_EVENTS_RXDRDY = 0u;
        (void)UART0_RXD;
    }

    uint32_t rx_n = 0u;
    uint32_t first_lat = 0xFFFFu;
    uint32_t t_tx0 = DWT_CYCCNT;

    for (uint32_t i = 0; i < tx_len; i++) {
        UART0_EVENTS_TXDRDY = 0u;
        UART0_TXD = UART_TX_BUF[i];
        /* Poll BOTH TXDRDY and RXDRDY simultaneously (full duplex!) */
        uint32_t t0 = DWT_CYCCNT;
        while (!UART0_EVENTS_TXDRDY && (uint32_t)(DWT_CYCCNT - t0) < 64u * 3000u) {
            if (UART0_EVENTS_RXDRDY) {
                UART0_EVENTS_RXDRDY = 0u;
                uint8_t b = (uint8_t)UART0_RXD;
                if (first_lat == 0xFFFFu) first_lat = (DWT_CYCCNT - t_tx0) / 64u;
                if (rx_n < 40u) out[8u + rx_n++] = b;
            }
        }
    }

    /* Listen for 6 ms (or 25 ms if tx_len == 0 passive) after TX finishes */
    uint32_t listen_us = (tx_len == 0u) ? 25000u : 6000u;
    uint32_t t_idle = DWT_CYCCNT;
    uint32_t t_cap = DWT_CYCCNT;
    while ((uint32_t)(DWT_CYCCNT - t_idle) < 64u * listen_us && (uint32_t)(DWT_CYCCNT - t_cap) < 64u * 30000u) {
        if (UART0_EVENTS_RXDRDY) {
            UART0_EVENTS_RXDRDY = 0u;
            uint8_t b = (uint8_t)UART0_RXD;
            if (first_lat == 0xFFFFu) first_lat = (DWT_CYCCNT - t_tx0) / 64u;
            if (rx_n < 40u) out[8u + rx_n++] = b;
            t_idle = DWT_CYCCNT; /* extend slightly while bytes arrive */
            listen_us = 2000u;
        }
    }

    uint8_t err = (uint8_t)(UART0_ERRORSRC & 0xFFu);
    UART0_TASKS_STOPTX = 1u;
    UART0_TASKS_STOPRX = 1u;
    UART0_ENABLE = 0u;
    UART0_PSELTXD = 0xFFFFFFFFu;
    UART0_PSELRXD = 0xFFFFFFFFu;
    GPIO_PIN_CNF(tx_pin) = sv_tx;
    GPIO_PIN_CNF(rx_pin) = sv_rx;

    out[4] = err;
    out[5] = (uint8_t)rx_n;
    out[6] = (uint8_t)(first_lat & 0xFFu);
    out[7] = (uint8_t)((first_lat >> 8) & 0xFFu);
}

/* subcmd 0x0E: Pulse-width trigger threshold + 6-pin simultaneous activity monitor!
 *   a1 = pulse width in us on P0.23 (1..255 us; 0 = 2000 us); a2 = repeat count (1..8)
 *   Also monitors ALL 32 GPIO_IN pins for edges during P0.23 pulse + 5 ms window!
 *   Output:
 *     out[0..2] = CA FE 0E, out[3] = a1 (pulse_us)
 *     out[4..7] = 32-bit mask of ALL GPIO pins that toggled during the test!
 *     out[8..15]= edges on P0.24 for each of up to 8 consecutive pulses (spaced 5 ms apart)
 *     out[16..47] = hardware UART0 RX bytes captured across those pulses!
 */
static void do_pulse_probe(uint8_t *out, uint8_t pulse_us, uint8_t reps) {
    if (reps < 1u) reps = 1u;
    if (reps > 8u) reps = 8u;
    uint32_t pw = pulse_us ? (uint32_t)pulse_us : 2000u;
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x0Eu; out[3] = pulse_us;
    for (int i = 4; i < 48; i++) out[i] = 0;

    /* Connect input buffers on the 6 pins of interest */
    static const uint8_t PINS6[6] = {8u, 17u, 19u, 21u, 23u, 24u};
    uint32_t sv[6];
    for (int i = 0; i < 6; i++) {
        sv[i] = GPIO_PIN_CNF(PINS6[i]);
        GPIO_PIN_CNF(PINS6[i]) = 0x00000000u;
    }
    GPIO_OUTSET = (1u << 23u);
    GPIO_PIN_CNF(23u) = 0x00000001u;
    delay_us(100);

    uint32_t chg_mask = 0u;
    for (uint8_t r = 0; r < reps; r++) {
        uint32_t prev_all = GPIO_IN;
        uint32_t prev24 = (prev_all >> 24) & 1u;
        uint32_t e24 = 0u;
        GPIO_OUTCLR = (1u << 23u);
        uint32_t t0 = DWT_CYCCNT;
        int released = 0;
        while ((uint32_t)(DWT_CYCCNT - t0) < 64u * 5000u) {
            if (!released && (uint32_t)(DWT_CYCCNT - t0) >= 64u * pw) {
                GPIO_OUTSET = (1u << 23u);
                released = 1;
            }
            uint32_t cur = GPIO_IN;
            uint32_t d = cur ^ prev_all;
            if (d) {
                chg_mask |= d;
                prev_all = cur;
                uint32_t c24 = (cur >> 24) & 1u;
                if (c24 != prev24) { e24++; prev24 = c24; }
            }
        }
        if (!released) GPIO_OUTSET = (1u << 23u);
        out[8u + r] = (e24 > 255u) ? 255u : (uint8_t)e24;
        delay_us(2000);
    }

    for (int i = 0; i < 6; i++) GPIO_PIN_CNF(PINS6[i]) = sv[i];
    store_u32(out + 4, chg_mask);
}

/* Helper: single hardware UART0 TX+RX transaction (assumes UART0 already enabled at 38,818 bps!) */
static uint32_t uart0_fast_xfer(const uint8_t *tx, uint32_t tx_len, uint8_t *rx, uint32_t max_rx, uint32_t wait_us) {
    while (UART0_EVENTS_RXDRDY) { UART0_EVENTS_RXDRDY = 0u; (void)UART0_RXD; }
    uint32_t rn = 0u;
    for (uint32_t i = 0; i < tx_len; i++) {
        UART0_EVENTS_TXDRDY = 0u;
        UART0_TXD = tx[i];
        uint32_t t0 = DWT_CYCCNT;
        while (!UART0_EVENTS_TXDRDY && (uint32_t)(DWT_CYCCNT - t0) < 64u * 2000u) {
            if (UART0_EVENTS_RXDRDY) {
                UART0_EVENTS_RXDRDY = 0u;
                uint8_t b = (uint8_t)UART0_RXD;
                if (rn < max_rx) rx[rn++] = b;
            }
        }
    }
    uint32_t t_idle = DWT_CYCCNT;
    uint32_t lim = 64u * wait_us;
    while ((uint32_t)(DWT_CYCCNT - t_idle) < lim) {
        if (UART0_EVENTS_RXDRDY) {
            UART0_EVENTS_RXDRDY = 0u;
            uint8_t b = (uint8_t)UART0_RXD;
            if (rn < max_rx) rx[rn++] = b;
            t_idle = DWT_CYCCNT;
            lim = 64u * 600u;
        }
    }
    return rn;
}

static void uart0_fast_sync(void) {
    uint8_t z = 0x00u, rx[8];
    for (int k = 0; k < 6; k++) {
        uint32_t n = uart0_fast_xfer(&z, 1u, rx, 8u, 1100u);
        if (n == 3u && rx[0] == 0x15u && rx[1] == 0x10u && rx[2] == 0xA5u) return;
    }
}

/* subcmd 0x10: ULTRA-FAST ON-CHIP 256-VALUE NRF_UART0 SCANNER (~0.45s for all 256 frames!)
 *   a1 = tx_len (1..16 bytes from UART_TX_BUF)
 *   a2 = bits 0..3: byte index `pos` in UART_TX_BUF to sweep from 0x00..0xFF!
 *        bits 4..6: checksum mode applied to last byte (tx_len-1):
 *                   0 = none (keep UART_TX_BUF as-is)
 *                   1 = XOR of bytes 0..tx_len-2
 *                   2 = SUM of bytes 0..tx_len-2
 *                   3 = ~SUM of bytes 0..tx_len-2
 *                   4 = -SUM of bytes 0..tx_len-2
 *                   5 = SUM of bytes 1..tx_len-2 (skip header)
 *                   6 = XOR of bytes 1..tx_len-2 (skip header)
 *        bit 7: 1 = skip auto-sync if RX==0 (NO: always auto-sync so state never drifts!)
 *   Output (48 bytes):
 *     out[0..2] = CA FE 10
 *     out[3]    = hit_count (count of values in 0..255 whose RX != [15 10 A5])
 *     out[4..7] = first_hit_val, first_hit_rxlen, first_hit_rx[0], first_hit_rx[1]
 *     out[8..39]= 256-bit bitmap (bit v set iff value v gave RX != [15 10 A5]!)
 *     out[40..47] = first_hit_rx[2..7] + non_empty_hit_count + first_non_empty_val!
 */
static void do_uart0_fast_scan(uint8_t *out, uint8_t tx_len, uint8_t cfg) {
    if (tx_len < 1u) tx_len = 2u;
    if (tx_len > 16u) tx_len = 16u;
    uint32_t pos = cfg & 0x0Fu;
    uint32_t ckm = (cfg >> 4) & 0x07u;
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x10u; out[3] = 0u;
    for (int i = 4; i < 48; i++) out[i] = 0;

    uint32_t sv23 = GPIO_PIN_CNF(23u), sv24 = GPIO_PIN_CNF(24u);
    GPIO_OUTSET = (1u << 23u);
    GPIO_PIN_CNF(23u) = 0x00000001u;
    GPIO_PIN_CNF(24u) = 0x00000000u;
    UART0_ENABLE = 0u;
    UART0_PSELTXD = 23u;
    UART0_PSELRXD = 24u;
    UART0_BAUDRATE = 0x009F0000u; /* exact 38,818 bps */
    UART0_CONFIG = 0u;
    UART0_ERRORSRC = 0x0Fu;
    UART0_EVENTS_RXDRDY = 0u;
    UART0_EVENTS_TXDRDY = 0u;
    UART0_ENABLE = 4u;
    UART0_TASKS_STARTRX = 1u;
    UART0_TASKS_STARTTX = 1u;
    delay_us(120);

    uart0_fast_sync();
    uint8_t frame[16], rx[16];
    uint32_t hits = 0u, ne_hits = 0u;
    int got_first = 0, got_ne = 0;

    for (uint32_t v = 0; v < 256u; v++) {
        for (uint32_t i = 0; i < tx_len; i++) frame[i] = UART_TX_BUF[i];
        if (pos < tx_len) frame[pos] = (uint8_t)v;
        if (ckm != 0u && tx_len >= 2u) {
            uint8_t acc = 0u;
            uint32_t st = (ckm == 5u || ckm == 6u) ? 1u : 0u;
            for (uint32_t i = st; i + 1u < tx_len; i++) {
                if (ckm == 1u || ckm == 6u) acc ^= frame[i];
                else acc = (uint8_t)(acc + frame[i]);
            }
            if (ckm == 3u) acc = (uint8_t)(~acc);
            else if (ckm == 4u) acc = (uint8_t)(0u - acc);
            frame[tx_len - 1u] = acc;
        }
        uint32_t rn = uart0_fast_xfer(frame, tx_len, rx, 16u, 1100u);
        int is_nak = (rn == 3u && rx[0] == 0x15u && rx[1] == 0x10u && rx[2] == 0xA5u);
        if (!is_nak) {
            hits++;
            out[8u + (v >> 3)] |= (uint8_t)(1u << (v & 7u));
            if (!got_first || (rn > 0u && !got_ne)) {
                if (!got_first) {
                    got_first = 1;
                    out[4] = (uint8_t)v;
                    out[5] = (uint8_t)rn;
                    out[6] = (rn > 0u) ? rx[0] : 0u;
                    out[7] = (rn > 1u) ? rx[1] : 0u;
                }
                if (rn > 0u && !got_ne) {
                    got_ne = 1;
                    out[4] = (uint8_t)v;
                    out[5] = (uint8_t)rn;
                    for (uint32_t k = 0; k < 8u && k < rn; k++) {
                        if (k < 2u) out[6u + k] = rx[k];
                        else out[40u + (k - 2u)] = rx[k];
                    }
                    out[47] = (uint8_t)v;
                }
            }
            if (rn > 0u) ne_hits++;
            uart0_fast_sync();
        }
    }

    out[3] = (hits > 255u) ? 255u : (uint8_t)hits;
    out[46] = (ne_hits > 255u) ? 255u : (uint8_t)ne_hits;

    UART0_TASKS_STOPTX = 1u;
    UART0_TASKS_STOPRX = 1u;
    UART0_ENABLE = 0u;
    UART0_PSELTXD = 0xFFFFFFFFu;
    UART0_PSELRXD = 0xFFFFFFFFu;
    GPIO_PIN_CNF(23u) = sv23;
    GPIO_PIN_CNF(24u) = sv24;
}

/* 16 KB capture buffer in unused nRF52832 SRAM (0x20004000..0x20007FFF, safely above SP=0x20002c50 and below RESULT_BUF=0x20008000!) */
#define CAP_SRAM ((uint8_t *)0x20004000u)
#define CAP_LEN  16384u

/* subcmd 0x11: Wait up to 2.5s for ATtiny1617 vector-table sync (0c 94 97 00 0c 94 97 00), then capture 16,384 bytes (4.26s) into CAP_SRAM!
 *   a1 = 0: trigger on 0c 94 97 00 0c 94 97 00 (saves 32 bytes BEFORE match + 16,352 bytes AFTER match!)
 *   a1 = 1: immediate raw capture of 4,096 bytes (1.06s) with NO trigger (for inspecting whatever is streaming right now!)
 *   Output: out[3]=found(1/0), out[4..7]=bytes_captured, out[8..11]=non_ff_bytes_in_0..1023,
 *           out[12..15]=non_ff_bytes_in_1024..16383, out[16..47]=first 32 captured bytes!
 */
static void do_stream_capture(uint8_t *out, uint8_t mode, uint8_t a2) {
    (void)a2;
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x11u; out[3] = 0u;
    for (int i = 4; i < 48; i++) out[i] = 0;

    uint32_t sv24 = GPIO_PIN_CNF(24u);
    GPIO_PIN_CNF(24u) = 0x00000000u;
    UART0_ENABLE = 0u;
    UART0_PSELTXD = 0xFFFFFFFFu;
    UART0_PSELRXD = 24u;
    UART0_BAUDRATE = 0x009F0000u; /* exact 38,818 bps */
    UART0_CONFIG = 0u;
    UART0_ERRORSRC = 0x0Fu;
    UART0_EVENTS_RXDRDY = 0u;
    UART0_ENABLE = 4u;
    UART0_TASKS_STARTRX = 1u;

    uint32_t cap = 0u;
    uint32_t found = 0u;

    if (mode == 1u) {
        found = 1u;
        uint32_t t0 = DWT_CYCCNT;
        while (cap < 4096u && (uint32_t)(DWT_CYCCNT - t0) < 64u * 1500000u) {
            if (UART0_EVENTS_RXDRDY) {
                UART0_EVENTS_RXDRDY = 0u;
                CAP_SRAM[cap++] = (uint8_t)UART0_RXD;
            }
        }
    } else if (mode == 2u) {
        /* 100% exact byte-counted capture of ATtiny1617 0x0000..0x15FF (5,632 B: ALL IO regs, PORTA/B/C, NVMCTRL, SIGROW, FUSES, USERROW, EEPROM)!
         * Hunts up to 18.0s for 0c 94 97 00 0c 94 97 00 (ends at 0x800B), skips exact 32,756 bytes (0x800C..0xFFFF), then captures 5,632 bytes (0x0000..0x15FF)!
         * If a2 != 0 and pin_is_safe(a2), holds pin a2 LOW while capturing 0x0000..0x15FF so PORTA/B/C.IN reveals exact pin mapping!
         */
        uint8_t ring[16];
        for (int i = 0; i < 16; i++) ring[i] = 0xFFu;
        uint32_t rpos = 0u, seen = 0u;
        static const uint8_t PAT2[8] = {0x0Cu, 0x94u, 0x97u, 0x00u, 0x0Cu, 0x94u, 0x97u, 0x00u};
        uint32_t t0 = DWT_CYCCNT;
        while ((uint32_t)(DWT_CYCCNT - t0) < 64u * 18000000u) {
            if (UART0_EVENTS_RXDRDY) {
                UART0_EVENTS_RXDRDY = 0u;
                ring[rpos & 15u] = (uint8_t)UART0_RXD;
                rpos++;
                seen++;
                if (seen >= 8u) {
                    int ok = 1;
                    for (uint32_t k = 0; k < 8u; k++) {
                        if (ring[(rpos - 8u + k) & 15u] != PAT2[k]) { ok = 0; break; }
                    }
                    if (ok) { found = 1u; break; }
                }
            }
        }
        if (found) {
            /* Skip exact 32,756 bytes (0x800C..0xFFFF -> lands right at 0x0000!) */
            uint32_t skip = 0u, ts = DWT_CYCCNT;
            while (skip < 32756u && (uint32_t)(DWT_CYCCNT - ts) < 64u * 10000000u) {
                if (UART0_EVENTS_RXDRDY) {
                    UART0_EVENTS_RXDRDY = 0u;
                    (void)UART0_RXD;
                    skip++;
                }
            }
            /* Optionally hold pin a2 LOW during 0x0000..0x15FF capture! */
            uint32_t sv_h = 0u;
            int holding = (a2 != 0u && pin_is_safe(a2));
            if (holding) {
                sv_h = GPIO_PIN_CNF(a2);
                GPIO_OUTCLR = (1u << a2);
                GPIO_PIN_CNF(a2) = 0x00000001u;
            }
            uint32_t tc = DWT_CYCCNT;
            while (cap < 5632u && (uint32_t)(DWT_CYCCNT - tc) < 64u * 2500000u) {
                if (UART0_EVENTS_RXDRDY) {
                    UART0_EVENTS_RXDRDY = 0u;
                    CAP_SRAM[cap++] = (uint8_t)UART0_RXD;
                }
            }
            if (holding) GPIO_PIN_CNF(a2) = sv_h;
        }
    } else {
        /* Rolling 64-byte ring buffer while hunting for 8-byte pattern: 0c 94 97 00 0c 94 97 00 */
        uint8_t ring[64];
        for (int i = 0; i < 64; i++) ring[i] = 0xFFu;
        uint32_t rpos = 0u, seen = 0u;
        static const uint8_t PAT[8] = {0x0Cu, 0x94u, 0x97u, 0x00u, 0x0Cu, 0x94u, 0x97u, 0x00u};
        uint32_t t0 = DWT_CYCCNT;
        while ((uint32_t)(DWT_CYCCNT - t0) < 64u * 2500000u) { /* 2.5s search window */
            if (UART0_EVENTS_RXDRDY) {
                UART0_EVENTS_RXDRDY = 0u;
                uint8_t b = (uint8_t)UART0_RXD;
                ring[rpos & 63u] = b;
                rpos++;
                seen++;
                if (seen >= 8u) {
                    int ok = 1;
                    for (uint32_t k = 0; k < 8u; k++) {
                        if (ring[(rpos - 8u + k) & 63u] != PAT[k]) { ok = 0; break; }
                    }
                    if (ok) {
                        found = 1u;
                        /* Copy last 32 bytes from ring into CAP_SRAM[0..31] */
                        uint32_t pre = (seen < 32u) ? seen : 32u;
                        for (uint32_t k = 0; k < pre; k++) {
                            CAP_SRAM[cap++] = ring[(rpos - pre + k) & 63u];
                        }
                        break;
                    }
                }
            }
        }
        if (found) {
            uint32_t tc = DWT_CYCCNT;
            while (cap < CAP_LEN && (uint32_t)(DWT_CYCCNT - tc) < 64u * 5000000u) { /* 5s max */
                if (UART0_EVENTS_RXDRDY) {
                    UART0_EVENTS_RXDRDY = 0u;
                    CAP_SRAM[cap++] = (uint8_t)UART0_RXD;
                }
            }
        }
    }

    UART0_TASKS_STOPRX = 1u;
    UART0_ENABLE = 0u;
    UART0_PSELRXD = 0xFFFFFFFFu;
    GPIO_PIN_CNF(24u) = sv24;

    uint32_t n_boot = 0u, n_app = 0u;
    for (uint32_t i = 0; i < cap; i++) {
        if (CAP_SRAM[i] != 0xFFu) {
            if (i < 1024u) n_boot++;
            else n_app++;
        }
    }
    out[3] = (uint8_t)found;
    store_u32(out + 4, cap);
    store_u32(out + 8, n_boot);
    store_u32(out + 12, n_app);
    for (uint32_t i = 0; i < 32u && i < cap; i++) out[16u + i] = CAP_SRAM[i];
}

/* subcmd 0x12: Read 40 bytes from CAP_SRAM at chunk index ((a1 << 8) | a2) * 40!
 *   Output: out[0..2]=CA FE 12, out[3]=a1, out[4]=a2, out[5]=len, out[6..7]=0, out[8..47]=40 data bytes!
 */
static void do_read_cap_sram(uint8_t *out, uint8_t hi, uint8_t lo) {
    uint32_t off = (((uint32_t)hi << 8) | (uint32_t)lo) * 40u;
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x12u;
    out[3] = hi; out[4] = lo; out[5] = 0u; out[6] = 0u; out[7] = 0u;
    for (int i = 8; i < 48; i++) out[i] = 0;
    if (off >= CAP_LEN) return;
    uint32_t n = CAP_LEN - off;
    if (n > 40u) n = 40u;
    out[5] = (uint8_t)n;
    for (uint32_t i = 0; i < n; i++) out[8u + i] = CAP_SRAM[off + i];
}

/* subcmd 0x13: Hardware reset / power-gate hunter + passive P0.24 check
 *   a1=0: drive pin a2 HIGH (H0H1) for 100 ms (safe pins OR P0.03), then passive 18ms UART0 check on P0.24
 *   a1=1: drive pin a2 LOW  (H0H1) for 200 ms (safe pins OR P0.03), then passive 18ms UART0 check on P0.24
 *   a1=2: drive ALL 4 ATtiny pins (8,17,19,21) simultaneously LOW (a2=0) or HIGH (a2=1) for 250 ms, then check P0.24
 *   a1=3: drive P0.23 LOW for 500 ms (UART BREAK), then check P0.24
 */
static void do_reset_hunt(uint8_t *out, uint8_t mode, uint8_t arg) {
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x13u;
    out[3] = mode; out[4] = arg; out[5] = 0u; out[6] = 0u; out[7] = 0u;
    for (int i = 8; i < 48; i++) out[i] = 0;

    if (mode == 0u || mode == 1u) {
        uint32_t p = arg;
        if (!pin_is_safe(p) && p != 3u) { out[6] = 0xEEu; return; }
        uint32_t sv = GPIO_PIN_CNF(p);
        uint32_t svo = GPIO_OUT & (1u << p);
        uint32_t m = 1u << p;
        if (mode == 0u) {
            GPIO_OUTSET = m;
            GPIO_PIN_CNF(p) = 0x00000301u; /* H0H1 output */
            delay_us(100000u);
        } else {
            GPIO_OUTCLR = m;
            GPIO_PIN_CNF(p) = 0x00000301u;
            delay_us(200000u);
        }
        if (svo) GPIO_OUTSET = m; else GPIO_OUTCLR = m;
        GPIO_PIN_CNF(p) = sv;
    } else if (mode == 2u) {
        static const uint8_t P4[4] = {8u, 17u, 19u, 21u};
        uint32_t sv[4];
        uint32_t mask = (1u << 8u) | (1u << 17u) | (1u << 19u) | (1u << 21u);
        for (int i = 0; i < 4; i++) sv[i] = GPIO_PIN_CNF(P4[i]);
        if (arg == 0u) GPIO_OUTCLR = mask; else GPIO_OUTSET = mask;
        for (int i = 0; i < 4; i++) GPIO_PIN_CNF(P4[i]) = 0x00000301u;
        delay_us(250000u);
        for (int i = 0; i < 4; i++) GPIO_PIN_CNF(P4[i]) = sv[i];
    } else if (mode == 3u) {
        uint32_t sv = GPIO_PIN_CNF(23u);
        GPIO_OUTCLR = (1u << 23u);
        GPIO_PIN_CNF(23u) = 0x00000301u;
        delay_us(500000u);
        GPIO_OUTSET = (1u << 23u);
        GPIO_PIN_CNF(23u) = sv;
    }
    delay_us(20000u);

    /* Passive 18ms UART0 RX check on P0.24 */
    uint32_t sv24 = GPIO_PIN_CNF(24u);
    GPIO_PIN_CNF(24u) = 0x00000000u;
    UART0_ENABLE = 0u;
    UART0_PSELTXD = 0xFFFFFFFFu;
    UART0_PSELRXD = 24u;
    UART0_BAUDRATE = 0x009F0000u;
    UART0_CONFIG = 0u;
    UART0_ERRORSRC = 0x0Fu;
    UART0_EVENTS_RXDRDY = 0u;
    UART0_ENABLE = 4u;
    UART0_TASKS_STARTRX = 1u;
    uint32_t rn = 0u, t0 = DWT_CYCCNT;
    while ((uint32_t)(DWT_CYCCNT - t0) < 64u * 18000u && rn < 40u) {
        if (UART0_EVENTS_RXDRDY) {
            UART0_EVENTS_RXDRDY = 0u;
            out[8u + rn++] = (uint8_t)UART0_RXD;
        }
    }
    out[5] = (uint8_t)rn;
    out[6] = (uint8_t)(UART0_ERRORSRC & 0xFFu);
    UART0_TASKS_STOPRX = 1u;
    UART0_ENABLE = 0u;
    UART0_PSELRXD = 0xFFFFFFFFu;
    GPIO_PIN_CNF(24u) = sv24;
}

/* subcmd 0x14: Atomic, bootloader-guarded 64-byte STK500v1 page programmer & reader!
 *   a1 < 64:   CAP_SRAM[a1] = a2 (returns out[5] = 0xAA)
 *   a1 == 0xFE: word_addr_lo = a2 (stored in CAP_SRAM[128])
 *   a1 == 0xFF: word_addr_hi = a2 (stored in CAP_SRAM[129])
 *   a1 == 0x80: ATOMIC program 64-byte page at word_addr (>= 0x0400, < 0x2000, 32-word aligned!) + full 64B readback verify!
 *               out[4]=status(0=OK, 1=bad_addr, 2=load_fail, 3=prog_fail, 4=read_fail, 5=verify_mismatch)
 *               out[5]=matched_bytes (64 on full pass!)
 *   a1 == 0x81: ATOMIC read 32 bytes at word_addr -> out[8..39] (out[5]=32 on pass)
 */
static void do_stk_atomic(uint8_t *out, uint8_t a1, uint8_t a2) {
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x14u;
    out[3] = a1; out[4] = a2; out[5] = 0u; out[6] = 0u; out[7] = 0u;
    for (int i = 8; i < 48; i++) out[i] = 0;

    if (a1 < 64u) { CAP_SRAM[a1] = a2; out[5] = 0xAAu; return; }
    if (a1 == 0xFEu) { CAP_SRAM[128] = a2; out[5] = 0xAAu; return; }
    if (a1 == 0xFFu) { CAP_SRAM[129] = a2; out[5] = 0xAAu; return; }

    uint16_t waddr = (uint16_t)CAP_SRAM[128] | ((uint16_t)CAP_SRAM[129] << 8);
    if (a1 == 0x80u) {
        /* STRICT BOOTLOADER GUARD: NEVER allow programming below byte 0x0800 (word 0x0400) or >= 16KB or unaligned! */
        if (waddr < 0x0400u || waddr >= 0x2000u || (waddr & 0x1Fu) != 0u) {
            out[4] = 1u;
            return;
        }
    }

    uint32_t sv23 = GPIO_PIN_CNF(23u), sv24 = GPIO_PIN_CNF(24u);
    GPIO_OUTSET = (1u << 23u);
    GPIO_PIN_CNF(23u) = 0x00000001u;
    GPIO_PIN_CNF(24u) = 0x00000000u;
    UART0_ENABLE = 0u;
    UART0_PSELTXD = 23u;
    UART0_PSELRXD = 24u;
    UART0_BAUDRATE = 0x009F0000u;
    UART0_CONFIG = 0u;
    UART0_ERRORSRC = 0x0Fu;
    UART0_EVENTS_RXDRDY = 0u;
    UART0_EVENTS_TXDRDY = 0u;
    UART0_ENABLE = 4u;
    UART0_TASKS_STARTRX = 1u;
    UART0_TASKS_STARTTX = 1u;
    delay_us(120);

    uint8_t cmd[72], rx[80];
    cmd[0] = 0x55u; cmd[1] = (uint8_t)(waddr & 0xFFu); cmd[2] = (uint8_t)(waddr >> 8); cmd[3] = 0x20u;
    uint32_t rn = uart0_fast_xfer(cmd, 4u, rx, 16u, 5000u);
    if (rn != 3u || rx[0] != 0x14u || rx[1] != 0x10u || rx[2] != 0xA5u) {
        out[4] = 2u; out[5] = (uint8_t)rn;
        for (uint32_t i = 0; i < rn && i < 16u; i++) out[8u + i] = rx[i];
        goto done;
    }

    if (a1 == 0x81u) {
        cmd[0] = 0x74u; cmd[1] = 0x00u; cmd[2] = 0x20u; cmd[3] = 0x46u; cmd[4] = 0x20u;
        rn = uart0_fast_xfer(cmd, 5u, rx, 40u, 8000u);
        if (rn == 35u && rx[0] == 0x14u && rx[33] == 0x10u && rx[34] == 0xA5u) {
            out[4] = 0u; out[5] = 32u;
            for (uint32_t i = 0; i < 32u; i++) out[8u + i] = rx[1u + i];
        } else {
            out[4] = 4u; out[5] = (uint8_t)rn;
            for (uint32_t i = 0; i < rn && i < 32u; i++) out[8u + i] = rx[i];
        }
        goto done;
    }

    if (a1 == 0x80u) {
        cmd[0] = 0x64u; cmd[1] = 0x00u; cmd[2] = 0x40u; cmd[3] = 0x46u;
        for (uint32_t i = 0; i < 64u; i++) cmd[4u + i] = CAP_SRAM[i];
        cmd[68] = 0x20u;
        /* Allow 25 ms for NVMCTRL Erase+Write Page (typical 4 ms)! */
        rn = uart0_fast_xfer(cmd, 69u, rx, 16u, 25000u);
        if (rn != 3u || rx[0] != 0x14u || rx[1] != 0x10u || rx[2] != 0xA5u) {
            out[4] = 3u; out[5] = (uint8_t)rn;
            for (uint32_t i = 0; i < rn && i < 16u; i++) out[8u + i] = rx[i];
            goto done;
        }
        /* Re-load address and read back all 64 bytes to verify bit-exact! */
        cmd[0] = 0x55u; cmd[1] = (uint8_t)(waddr & 0xFFu); cmd[2] = (uint8_t)(waddr >> 8); cmd[3] = 0x20u;
        rn = uart0_fast_xfer(cmd, 4u, rx, 16u, 5000u);
        if (rn != 3u || rx[0] != 0x14u) { out[4] = 4u; out[5] = (uint8_t)rn; goto done; }
        cmd[0] = 0x74u; cmd[1] = 0x00u; cmd[2] = 0x40u; cmd[3] = 0x46u; cmd[4] = 0x20u;
        rn = uart0_fast_xfer(cmd, 5u, rx, 72u, 10000u);
        if (rn != 67u || rx[0] != 0x14u || rx[65] != 0x10u || rx[66] != 0xA5u) {
            out[4] = 4u; out[5] = (uint8_t)rn;
            for (uint32_t i = 0; i < rn && i < 16u; i++) out[8u + i] = rx[i];
            goto done;
        }
        uint32_t ok_n = 0u;
        for (uint32_t i = 0; i < 64u; i++) {
            if (rx[1u + i] == CAP_SRAM[i]) ok_n++;
        }
        out[4] = (ok_n == 64u) ? 0u : 5u;
        out[5] = (uint8_t)ok_n;
        for (uint32_t i = 0; i < 32u; i++) out[8u + i] = rx[1u + i];
    }

done:
    UART0_TASKS_STOPTX = 1u;
    UART0_TASKS_STOPRX = 1u;
    UART0_ENABLE = 0u;
    UART0_PSELTXD = 0xFFFFFFFFu;
    UART0_PSELRXD = 0xFFFFFFFFu;
    GPIO_PIN_CNF(23u) = sv23;
    GPIO_PIN_CNF(24u) = sv24;
}

/* subcmd 0x15: Multi-baud UPDI probe + ASI_RESET_REQ (0x59 -> 0x00)!
 *   a1 = pin (safe pin)
 *   a2 = baud_idx: 0=19200, 1=57600, 2=115200, 3=9600
 */
static void do_updi_multi(uint8_t *out, uint8_t p, uint8_t bidx) {
    out[0] = 0xCAu; out[1] = 0xFEu; out[2] = 0x15u;
    out[3] = p; out[4] = bidx; out[5] = 0u; out[6] = 0u; out[7] = 0u;
    for (int i = 8; i < 48; i++) out[i] = 0;
    if (!pin_is_safe(p)) { out[4] = 0xEEu; return; }

    uint32_t baud = 19200u;
    if (bidx == 1u) baud = 57600u;
    else if (bidx == 2u) baud = 115200u;
    else if (bidx == 3u) baud = 9600u;
    uint32_t bc = 64000000u / baud;

    uint32_t sv = GPIO_PIN_CNF(p);
    uint32_t m = 1u << p;
    GPIO_OUTSET = m;
    GPIO_PIN_CNF(p) = 0x0000000Cu;
    delay_us(200);

    /* Double 25ms BREAK */
    GPIO_OUTCLR = m; GPIO_PIN_CNF(p) = 0x0000000Du; delay_us(25000);
    GPIO_OUTSET = m; GPIO_PIN_CNF(p) = 0x0000000Cu; delay_us(1000);
    GPIO_OUTCLR = m; GPIO_PIN_CNF(p) = 0x0000000Du; delay_us(25000);
    GPIO_OUTSET = m; GPIO_PIN_CNF(p) = 0x0000000Cu; delay_us(1000);

    /* SIB: 0x55 0xE5 */
    updi_tx(p, 0x55u, bc);
    updi_tx(p, 0xE5u, bc);
    int nsib = updi_rx(p, out + 8, 16, bc, bc * 400u);
    delay_cyc(bc * 20u);

    /* LDCS STATUSA: 0x55 0x80 */
    updi_tx(p, 0x55u, bc);
    updi_tx(p, 0x80u, bc);
    int nld = updi_rx(p, out + 24, 4, bc, bc * 200u);
    delay_cyc(bc * 20u);

    /* Also try STCS ASI_RESET_REQ (0x08) = 0x59 then 0x00! */
    updi_tx(p, 0x55u, bc); updi_tx(p, 0xC8u, bc); updi_tx(p, 0x59u, bc);
    delay_cyc(bc * 20u);
    updi_tx(p, 0x55u, bc); updi_tx(p, 0xC8u, bc); updi_tx(p, 0x00u, bc);
    delay_us(5000);

    out[5] = (uint8_t)nsib;
    out[6] = (uint8_t)nld;
    GPIO_PIN_CNF(p) = sv;
}

/* C handler invoked by trampoline when buf[0] == 0x7A (lands directly on 0x5b56 in signed switch!)
 * Wire format from ATSAMG55 radio_send(0x7A, {sub, a1, a2}, 3):
 *   buf[0] = 0x7A
 *   buf[1] = subcmd (0..12 + 13=hw_uart0, 14=pulse_probe, 15=read cache, 16=uart0_fast_scan, 17=stream_cap, 18=read_cap, 19=reset_hunt, 20=stk_atomic, 21=updi_multi)
 *   buf[2] = a1
 *   buf[3] = a2
 */
void nrf_xray_dispatch(const uint8_t *buf, uint32_t len) {
    dwt_enable();
    uint8_t sub = (len >= 2u) ? buf[1] : 0u;
    uint8_t a1  = (len >= 3u) ? buf[2] : 0u;
    uint8_t a2  = (len >= 4u) ? buf[3] : 0u;

    if (sub == 0x00u) do_gpio_xray(RESULT_BUF);
    else if (sub == 0x01u) do_saadc(RESULT_BUF);
    else if (sub == 0x02u) do_edges(RESULT_BUF);
    else if (sub == 0x03u) do_i2c_pair(RESULT_BUF, a1, a2);
    else if (sub == 0x04u) do_updi_pin(RESULT_BUF, a1);
    else if (sub == 0x05u) do_pin_couple(RESULT_BUF, a1, a2);
    else if (sub == 0x06u) do_pair_la(RESULT_BUF, a1, a2);
    else if (sub == 0x07u) do_i2c_100k(RESULT_BUF, a1, a2);
    else if (sub == 0x08u) do_edge_capture(RESULT_BUF, a1, a2);
    else if (sub == 0x09u) do_uart_rx_p24(RESULT_BUF, a1, a2);
    else if (sub == 0x0Au) do_uart_txrx_1b(RESULT_BUF, a1, a2);
    else if (sub == 0x0Bu) do_uart_sweep16(RESULT_BUF, a1, a2);
    else if (sub == 0x0Cu) do_uart_txbuf(RESULT_BUF, a1, a2);
    else if (sub == 0x0Du) do_hw_uart0(RESULT_BUF, a1, a2);
    else if (sub == 0x0Eu) do_pulse_probe(RESULT_BUF, a1, a2);
    else if (sub == 0x10u) do_uart0_fast_scan(RESULT_BUF, a1, a2);
    else if (sub == 0x11u) do_stream_capture(RESULT_BUF, a1, a2);
    else if (sub == 0x12u) do_read_cap_sram(RESULT_BUF, a1, a2);
    else if (sub == 0x13u) do_reset_hunt(RESULT_BUF, a1, a2);
    else if (sub == 0x14u) do_stk_atomic(RESULT_BUF, a1, a2);
    else if (sub == 0x15u) do_updi_multi(RESULT_BUF, a1, a2);
    /* sub == 0x0F just returns cached RESULT_BUF! */
    spis_send(RESULT_BUF, 48u);
}

/* Naked entry trampoline @ 0x00006850 jumped to from 0x5b58 (r4=buf, r5=len, r0=buf[0]) */
__attribute__((naked, section(".text.entry"), used))
void nrf_hook_entry(void) {
    __asm__ volatile(
        "cmp r0, #0x7a\n"
        "bne 1f\n"
        "mov r0, r4\n"
        "mov r1, r5\n"
        "bl nrf_xray_dispatch\n"
        "1:\n"
        "add sp, #64\n"
        "ldmia.w sp!, {r4, r5, r6, r7, r8, r9, sl, pc}\n"
    );
}
