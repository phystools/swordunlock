/* ATSAMG55J19 120 MHz Native Hardware-Speed Capacitive Sensor & Bus Diagnostic Suite
 * Linked at 0x00440680 in free flash of watchmanv3_app_20181109_v1541806442.fw
 * Hooked ONLY on unused CLI command 'audio' (4-byte b.w @ 0x004323b8).
 * Preserves 100% of Valve USB, LWU, WDT, 4208 mV Li-Po charger, IMU, FPGA, Radio.
 */
#include <stdint.h>

typedef int (*printf_fn)(const char *fmt, ...);
typedef void (*delay_fn)(uint32_t ms);
typedef int (*strcmp_fn)(const char *a, const char *b);
typedef int (*radio_cmd_fn)(uint32_t cmd, const void *buf, uint32_t len);

#define cli_printf   ((printf_fn)0x0042a52fu)
#define osDelay      ((delay_fn)0x0042a5b1u)
#define fw_strcmp    ((strcmp_fn)0x00412dd9u)
#define radio_send   ((radio_cmd_fn)0x00414e45u)

typedef struct {
    volatile uint32_t PER, PDR, PSR, _r0;
    volatile uint32_t OER, ODR, OSR, _r1;
    volatile uint32_t IFER, IFDR, IFSR, _r2;
    volatile uint32_t SODR, CODR, ODSR, PDSR;
    volatile uint32_t IER, IDR, IMR, ISR;
    volatile uint32_t MDER, MDDR, MDSR, _r3;
    volatile uint32_t PUDR, PUER, PUSR, _r4;
    volatile uint32_t ABCDSR[2], _r5[2];
    volatile uint32_t IFSCDR, IFSCER, IFSCSR, SCDR;
    volatile uint32_t PPDDR, PPDER, PPDSR, _r6;
} Pio_t;

#define PIOA ((Pio_t *)0x400E0E00u)
#define PIOB ((Pio_t *)0x400E1000u)
#define PMC_PCER0 (*(volatile uint32_t *)0x400E0410u)
#define PMC_PCSR0 (*(volatile uint32_t *)0x400E0418u)
#define PMC_PCSR1 (*(volatile uint32_t *)0x400E0508u)
#define WDT_CR    (*(volatile uint32_t *)0x400E1450u)

#define ADC_CR    (*(volatile uint32_t *)0x40038000u)
#define ADC_MR    (*(volatile uint32_t *)0x40038004u)
#define ADC_CHER  (*(volatile uint32_t *)0x40038010u)
#define ADC_CHDR  (*(volatile uint32_t *)0x40038014u)
#define ADC_CHSR  (*(volatile uint32_t *)0x40038018u)
#define ADC_ISR   (*(volatile uint32_t *)0x40038030u)
#define ADC_CDR(n) (*(volatile uint32_t *)(0x40038050u + 4u * (n)))

#define DEMCR      (*(volatile uint32_t *)0xE000EDFCu)
#define DWT_CTRL   (*(volatile uint32_t *)0xE0001000u)
#define DWT_CYCCNT (*(volatile uint32_t *)0xE0001004u)

static inline void wdt_pet(void) {
    WDT_CR = 0xA5000001u;
}

void *memset(void *dst, int c, unsigned n) {
    uint8_t *p = (uint8_t *)dst;
    while (n--) *p++ = (uint8_t)c;
    return dst;
}

void *memcpy(void *dst, const void *src, unsigned n) {
    uint8_t *d = (uint8_t *)dst;
    const uint8_t *s = (const uint8_t *)src;
    while (n--) *d++ = *s++;
    return dst;
}

static uint32_t dwt_init_and_cal_mhz(void) {
    DEMCR |= (1u << 24);
    DWT_CTRL |= 1u;
    uint32_t c0 = DWT_CYCCNT;
    osDelay(10);
    uint32_t c1 = DWT_CYCCNT;
    uint32_t mhz = (c1 - c0) / 10000u;
    if (mhz < 24u || mhz > 140u) mhz = 120u;
    return mhz;
}

static inline void delay_cyc(uint32_t cyc) {
    uint32_t t0 = DWT_CYCCNT;
    while ((uint32_t)(DWT_CYCCNT - t0) < cyc) { }
}

typedef struct {
    uint8_t port; /* 0=PA, 1=PB */
    uint8_t bit;
} Pin;

static inline Pio_t *pin_pio(Pin p) { return p.port ? PIOB : PIOA; }
static inline uint32_t pin_mask(Pin p) { return 1u << p.bit; }

typedef struct {
    uint32_t psr, osr, odsr, mdsr, pusr, ppdsr;
} PinSave;

static PinSave pin_save(Pin p) {
    Pio_t *pio = pin_pio(p);
    uint32_t m = pin_mask(p);
    PinSave s;
    s.psr   = pio->PSR & m;
    s.osr   = pio->OSR & m;
    s.odsr  = pio->ODSR & m;
    s.mdsr  = pio->MDSR & m;
    s.pusr  = pio->PUSR & m;
    s.ppdsr = pio->PPDSR & m;
    return s;
}

static void pin_restore(Pin p, PinSave s) {
    Pio_t *pio = pin_pio(p);
    uint32_t m = pin_mask(p);
    if (s.odsr) pio->SODR = m; else pio->CODR = m;
    if (s.mdsr) pio->MDER = m; else pio->MDDR = m;
    if (s.pusr) pio->PUDR = m; else pio->PUER = m;
    if (s.ppdsr) pio->PPDDR = m; else pio->PPDER = m;
    if (s.osr) pio->OER = m; else pio->ODR = m;
    if (s.psr) pio->PER = m; else pio->PDR = m;
}

static inline int pin_read(Pin p) {
    return (pin_pio(p)->PDSR >> p.bit) & 1;
}

/* Safe unassigned / non-critical ATSAMG55J19 pins (strictly excludes USB, SWD, VBUS, CRESET_B, ERASE, SPI5, TWI2) */
static const Pin SAFE_PINS[] = {
    {0, 9}, {0, 10}, {0, 7}, {0, 8}, {0, 16}, {0, 24},
    {0, 25}, {0, 26}, {0, 29}, {0, 30}, {1, 0}, {1, 1},
    {1, 8}, {1, 9}, {0, 2}, {0, 17}, {0, 19}, {1, 10}, {1, 11}
};
#define NUM_SAFE_PINS (sizeof(SAFE_PINS) / sizeof(SAFE_PINS[0]))

static uint32_t parse_u32(const char *s, uint32_t defv) {
    if (!s || !*s) return defv;
    uint32_t v = 0;
    if (s[0] == '0' && (s[1] == 'x' || s[1] == 'X')) {
        s += 2;
        while (*s) {
            char c = *s++;
            uint32_t d;
            if (c >= '0' && c <= '9') d = (uint32_t)(c - '0');
            else if (c >= 'a' && c <= 'f') d = (uint32_t)(c - 'a' + 10);
            else if (c >= 'A' && c <= 'F') d = (uint32_t)(c - 'A' + 10);
            else break;
            v = (v << 4) | d;
        }
        return v;
    }
    while (*s >= '0' && *s <= '9') {
        v = v * 10u + (uint32_t)(*s++ - '0');
    }
    return v;
}

/* ==================== 1. INFO ==================== */
static void do_info(uint32_t mhz) {
    cli_printf("CAPSCAN v1 | MCLK=%u MHz\n", (unsigned)mhz);
    cli_printf("PIOA PSR=%08x OSR=%08x PDSR=%08x PUSR=%08x ABC0=%08x ABC1=%08x\n",
        (unsigned)PIOA->PSR, (unsigned)PIOA->OSR, (unsigned)PIOA->PDSR,
        (unsigned)PIOA->PUSR, (unsigned)PIOA->ABCDSR[0], (unsigned)PIOA->ABCDSR[1]);
    cli_printf("PIOB PSR=%08x OSR=%08x PDSR=%08x PUSR=%08x ABC0=%08x ABC1=%08x\n",
        (unsigned)PIOB->PSR, (unsigned)PIOB->OSR, (unsigned)PIOB->PDSR,
        (unsigned)PIOB->PUSR, (unsigned)PIOB->ABCDSR[0], (unsigned)PIOB->ABCDSR[1]);
    cli_printf("PMC PCSR0=%08x PCSR1=%08x\n", (unsigned)PMC_PCSR0, (unsigned)PMC_PCSR1);
    static const uint32_t fbase[8] = {
        0x4000C000u, 0x40020000u, 0x40024000u, 0x40018000u,
        0x4001C000u, 0x40008000u, 0x40040000u, 0x40034000u
    };
    cli_printf("FLEXCOM MR:");
    for (int i = 0; i < 8; i++) {
        uint32_t mr = (PMC_PCSR0 & (1u << (8 + i))) ? *(volatile uint32_t *)fbase[i] : 0xFFu;
        cli_printf(" F%d=%02x", i, (unsigned)(mr & 0xFFu));
    }
    cli_printf("\n");
}

/* ==================== 2. REAL-TIME 120 MHz EDGE COUNTER ==================== */
static void do_edges(uint32_t mhz, uint32_t ms) {
    if (ms < 50u) ms = 50u;
    if (ms > 10000u) ms = 10000u;
    uint32_t cntA[32], cntB[16];
    for (int i = 0; i < 32; i++) cntA[i] = 0;
    for (int i = 0; i < 16; i++) cntB[i] = 0;
    uint32_t prevA = PIOA->PDSR;
    uint32_t prevB = PIOB->PDSR & 0xFFFFu;
    uint32_t slices = ms / 20u;
    if (slices == 0u) slices = 1u;
    uint32_t slice_cyc = mhz * 20000u; /* 20 ms per slice */
    for (uint32_t s = 0; s < slices; s++) {
        uint32_t t0 = DWT_CYCCNT;
        while ((uint32_t)(DWT_CYCCNT - t0) < slice_cyc) {
            uint32_t a = PIOA->PDSR;
            uint32_t b = PIOB->PDSR & 0xFFFFu;
            uint32_t da = a ^ prevA;
            uint32_t db = b ^ prevB;
            if (da) {
                prevA = a;
                while (da) {
                    int bit = __builtin_ctz(da);
                    cntA[bit]++;
                    da &= da - 1u;
                }
            }
            if (db) {
                prevB = b;
                while (db) {
                    int bit = __builtin_ctz(db);
                    cntB[bit]++;
                    db &= db - 1u;
                }
            }
        }
        wdt_pet();
        osDelay(1);
    }
    cli_printf("EDGES (%ums): PA:", (unsigned)ms);
    int any = 0;
    for (int i = 0; i < 32; i++) {
        if (cntA[i]) { cli_printf(" PA%d=%u", i, (unsigned)cntA[i]); any = 1; }
    }
    if (!any) cli_printf(" none");
    cli_printf("\nEDGES (%ums): PB:", (unsigned)ms);
    any = 0;
    for (int i = 0; i < 16; i++) {
        if (cntB[i]) { cli_printf(" PB%d=%u", i, (unsigned)cntB[i]); any = 1; }
    }
    if (!any) cli_printf(" none");
    cli_printf("\n");
}

/* ==================== 3. EXTERNAL PULL-UP / CIRCUIT CLASSIFIER ==================== */
static void do_extpu(uint32_t mhz) {
    cli_printf("EXTPU (internal PU/PD OFF, drive L->release 500us, H->release 500us):\n");
    for (unsigned i = 0; i < NUM_SAFE_PINS; i++) {
        Pin p = SAFE_PINS[i];
        Pio_t *pio = pin_pio(p);
        uint32_t m = pin_mask(p);
        PinSave sv = pin_save(p);
        int idle = pin_read(p);

        pio->PER = m;
        pio->PUDR = m;   /* internal pull-up OFF */
        pio->PPDDR = m;  /* internal pull-down OFF */
        pio->MDDR = m;

        /* Drive LOW 50 us, release, measure rise time up to 500 us */
        pio->CODR = m;
        pio->OER = m;
        delay_cyc(mhz * 50u);
        int drv_l = pin_read(p);
        pio->ODR = m;
        uint32_t t0 = DWT_CYCCNT;
        int rise_us = -1;
        while ((uint32_t)(DWT_CYCCNT - t0) < mhz * 500u) {
            if (pin_read(p)) { rise_us = (int)((DWT_CYCCNT - t0) / mhz); break; }
        }
        int after_l = pin_read(p);

        /* Drive HIGH 50 us, release, measure fall time up to 500 us */
        pio->SODR = m;
        pio->OER = m;
        delay_cyc(mhz * 50u);
        int drv_h = pin_read(p);
        pio->ODR = m;
        t0 = DWT_CYCCNT;
        int fall_us = -1;
        while ((uint32_t)(DWT_CYCCNT - t0) < mhz * 500u) {
            if (!pin_read(p)) { fall_us = (int)((DWT_CYCCNT - t0) / mhz); break; }
        }
        int after_h = pin_read(p);

        pin_restore(p, sv);

        const char *cls = "FLOAT";
        if (drv_l == 1) cls = "HARD_HI";
        else if (drv_h == 0) cls = "HARD_LO";
        else if (after_l == 1 && after_h == 1) cls = "EXT_PU!";
        else if (after_l == 0 && after_h == 0) cls = "EXT_PD";
        else if (after_l == 0 && after_h == 1) cls = "FLOAT";
        else cls = "ACTIVE";

        cli_printf("  P%c%-2d idle=%d L->%d(r=%dus) H->%d(f=%dus) => %s\n",
            p.port ? 'B' : 'A', p.bit, idle, after_l, rise_us, after_h, fall_us, cls);
        wdt_pet();
        if ((i & 3u) == 3u) osDelay(2);
    }
}

/* ==================== 4. TRUE 100kHz & 400kHz OPEN-DRAIN I2C SCANNER ==================== */
static int i2c_probe_pair(Pin sda, Pin scl, uint32_t half_cyc, uint8_t *hits, int max_hits, int *line_ok) {
    Pio_t *ps = pin_pio(sda), *pc = pin_pio(scl);
    uint32_t ms = pin_mask(sda), mc = pin_mask(scl);
    PinSave sv_s = pin_save(sda), sv_c = pin_save(scl);

    /* Configure open-drain with internal PU enabled as weak backup */
    ps->SODR = ms; pc->SODR = mc;
    ps->PUER = ms; pc->PUER = mc;
    ps->PPDDR = ms; pc->PPDDR = mc;
    ps->MDER = ms; pc->MDER = mc;
    ps->OER = ms;  pc->OER = mc;
    ps->PER = ms;  pc->PER = mc;
    delay_cyc(half_cyc * 8u);

    int ok = (pin_read(sda) && pin_read(scl));
    *line_ok = ok;
    int nhits = 0;

    if (ok) {
        /* 9-clock bus recovery */
        for (int k = 0; k < 9; k++) {
            pc->CODR = mc; delay_cyc(half_cyc);
            pc->SODR = mc; delay_cyc(half_cyc);
        }
        for (uint32_t addr = 0x03u; addr <= 0x77u; addr++) {
            /* Test write probe (addr<<1 | 0) */
            ps->SODR = ms; pc->SODR = mc; delay_cyc(half_cyc);
            ps->CODR = ms; delay_cyc(half_cyc); /* START */
            pc->CODR = mc; delay_cyc(half_cyc);
            uint32_t b = (addr << 1);
            for (int bit = 7; bit >= 0; bit--) {
                if ((b >> bit) & 1u) ps->SODR = ms; else ps->CODR = ms;
                delay_cyc(half_cyc / 2u);
                pc->SODR = mc;
                /* Clock stretching wait up to 200us */
                uint32_t t0 = DWT_CYCCNT;
                while (!pin_read(scl) && (uint32_t)(DWT_CYCCNT - t0) < half_cyc * 40u) {}
                delay_cyc(half_cyc);
                pc->CODR = mc;
                delay_cyc(half_cyc / 2u);
            }
            /* Release SDA & sample ACK */
            ps->SODR = ms;
            delay_cyc(half_cyc / 2u);
            pc->SODR = mc;
            uint32_t t0 = DWT_CYCCNT;
            while (!pin_read(scl) && (uint32_t)(DWT_CYCCNT - t0) < half_cyc * 40u) {}
            delay_cyc(half_cyc);
            int ack = (pin_read(sda) == 0);
            pc->CODR = mc;
            delay_cyc(half_cyc);
            /* STOP */
            ps->CODR = ms; delay_cyc(half_cyc);
            pc->SODR = mc; delay_cyc(half_cyc);
            ps->SODR = ms; delay_cyc(half_cyc * 2u);

            if (ack && nhits < max_hits) {
                hits[nhits++] = (uint8_t)addr;
            }
            if ((addr & 0x0Fu) == 0u) wdt_pet();
        }
    }
    pin_restore(sda, sv_s);
    pin_restore(scl, sv_c);
    return nhits;
}

static void run_i2c_pair(const char *tag, Pin sda, Pin scl, uint32_t mhz) {
    uint8_t h100[16], h400[16];
    int ok100 = 0, ok400 = 0;
    int n100 = i2c_probe_pair(sda, scl, mhz * 5u, h100, 16, &ok100);  /* 100 kHz */
    osDelay(2);
    int n400 = i2c_probe_pair(sda, scl, (mhz * 5u) / 4u, h400, 16, &ok400); /* 400 kHz */
    cli_printf("  I2C %-14s (ok=%d/%d) 100k[%d]:", tag, ok100, ok400, n100);
    for (int i = 0; i < n100; i++) cli_printf(" 0x%02x", h100[i]);
    cli_printf(" | 400k[%d]:", n400);
    for (int i = 0; i < n400; i++) cli_printf(" 0x%02x", h400[i]);
    cli_printf("\n");
    osDelay(3);
}

static void do_i2c(uint32_t mhz) {
    cli_printf("I2C 100kHz/400kHz HW-TIMED SCAN (0x03..0x77):\n");
    run_i2c_pair("TWI2 PA6/PA5",  (Pin){0, 6},  (Pin){0, 5},  mhz);
    run_i2c_pair("TWI0 PA10/PA9", (Pin){0, 10}, (Pin){0, 9},  mhz);
    run_i2c_pair("TWI0 PA9/PA10", (Pin){0, 9},  (Pin){0, 10}, mhz);
    run_i2c_pair("PB0/PB1",       (Pin){1, 0},  (Pin){1, 1},  mhz);
    run_i2c_pair("PB1/PB0",       (Pin){1, 1},  (Pin){1, 0},  mhz);
    run_i2c_pair("PA7/PA8",       (Pin){0, 7},  (Pin){0, 8},  mhz);
    run_i2c_pair("PA8/PA7",       (Pin){0, 8},  (Pin){0, 7},  mhz);
    run_i2c_pair("PA25/PA26",     (Pin){0, 25}, (Pin){0, 26}, mhz);
    run_i2c_pair("PA26/PA25",     (Pin){0, 26}, (Pin){0, 25}, mhz);
    run_i2c_pair("PA29/PA30",     (Pin){0, 29}, (Pin){0, 30}, mhz);
    run_i2c_pair("PA30/PA29",     (Pin){0, 30}, (Pin){0, 29}, mhz);
    run_i2c_pair("PA16/PA24",     (Pin){0, 16}, (Pin){0, 24}, mhz);
    run_i2c_pair("PB8/PB9",       (Pin){1, 8},  (Pin){1, 9},  mhz);
}

/* ==================== 5. TRUE 115,200 bps HARDWARE-TIMED UPDI SCANNER ==================== */
static void updi_tx_byte(Pio_t *pio, uint32_t m, uint8_t b, uint32_t bit_cyc) {
    /* 1 start (0), 8 data LSB-first, 1 even parity, 2 stop (1) */
    uint32_t par = 0;
    for (int i = 0; i < 8; i++) par ^= (b >> i) & 1u;
    uint32_t frame = ((uint32_t)b << 1) | (par << 9) | (3u << 10); /* bit 0 = 0 (start) */
    pio->OER = m;
    for (int i = 0; i < 12; i++) {
        if ((frame >> i) & 1u) pio->SODR = m; else pio->CODR = m;
        delay_cyc(bit_cyc);
    }
    pio->ODR = m; /* release to input immediately! */
}

static int updi_rx_bytes(Pio_t *pio, uint32_t m, uint8_t *out, int max_n, uint32_t bit_cyc, uint32_t wait_cyc) {
    int got = 0;
    for (int k = 0; k < max_n; k++) {
        uint32_t t0 = DWT_CYCCNT;
        int found = 0;
        while ((uint32_t)(DWT_CYCCNT - t0) < wait_cyc) {
            if (!(pio->PDSR & m)) { found = 1; break; }
        }
        if (!found) break;
        /* Sample center of bit 0 (1.5 bit times from falling start edge) */
        delay_cyc(bit_cyc + bit_cyc / 2u);
        uint8_t val = 0;
        for (int i = 0; i < 8; i++) {
            if (pio->PDSR & m) val |= (uint8_t)(1u << i);
            delay_cyc(bit_cyc);
        }
        /* Skip parity + stop */
        delay_cyc(bit_cyc);
        out[got++] = val;
        wait_cyc = bit_cyc * 30u; /* tighter inter-byte timeout */
    }
    return got;
}

static void updi_probe_pin(Pin p, uint32_t mhz, uint32_t baud) {
    Pio_t *pio = pin_pio(p);
    uint32_t m = pin_mask(p);
    PinSave sv = pin_save(p);
    uint32_t bit_cyc = (mhz * 1000000u) / baud;

    pio->PER = m;
    pio->MDDR = m;
    pio->PUER = m;
    pio->PPDDR = m;
    pio->SODR = m;
    pio->ODR = m;
    delay_cyc(mhz * 200u);
    int pre = pin_read(p);

    /* Official ATtiny1617 UPDI entry: short 200ns LOW + idle + DOUBLE 25ms BREAK */
    pio->CODR = m; pio->OER = m;
    delay_cyc(mhz); /* ~1us trigger */
    pio->ODR = m;
    delay_cyc(mhz * 200u);

    /* BREAK 1 (25 ms) */
    pio->CODR = m; pio->OER = m;
    osDelay(25);
    pio->SODR = m; pio->ODR = m;
    delay_cyc(mhz * 500u);

    /* BREAK 2 (25 ms) */
    pio->CODR = m; pio->OER = m;
    osDelay(25);
    pio->SODR = m; pio->ODR = m;
    delay_cyc(mhz * 500u);
    int post_brk = pin_read(p);

    /* Send SYNC (0x55) + SIB (0xE5) and capture up to 16 bytes! */
    uint8_t sib[16];
    uint8_t ldcs[4];
    __asm__ volatile("cpsid i");
    updi_tx_byte(pio, m, 0x55u, bit_cyc);
    updi_tx_byte(pio, m, 0xE5u, bit_cyc);
    int nsib = updi_rx_bytes(pio, m, sib, 16, bit_cyc, mhz * 3000u);
    /* Also try SYNC (0x55) + LDCS 0x00 (0x80) */
    delay_cyc(bit_cyc * 16u);
    updi_tx_byte(pio, m, 0x55u, bit_cyc);
    updi_tx_byte(pio, m, 0x80u, bit_cyc);
    int nld = updi_rx_bytes(pio, m, ldcs, 2, bit_cyc, mhz * 2000u);
    __asm__ volatile("cpsie i");

    pin_restore(p, sv);

    if (nsib > 0 || nld > 0) {
        cli_printf("  *** UPDI HIT P%c%d @ %u bps! pre=%d brk=%d SIB[%d]:",
            p.port ? 'B' : 'A', p.bit, (unsigned)baud, pre, post_brk, nsib);
        for (int i = 0; i < nsib; i++) cli_printf(" %02x", sib[i]);
        cli_printf(" LDCS[%d]:", nld);
        for (int i = 0; i < nld; i++) cli_printf(" %02x", ldcs[i]);
        cli_printf("\n");
    } else if (baud == 115200u) {
        cli_printf("  P%c%-2d pre=%d post_brk=%d -> 0B\n", p.port ? 'B' : 'A', p.bit, pre, post_brk);
    }
    wdt_pet();
    osDelay(2);
}

static void do_updi(uint32_t mhz) {
    cli_printf("UPDI 115200/57600/19200 bps HW-TIMED SCAN (%u pins):\n", (unsigned)NUM_SAFE_PINS);
    for (unsigned i = 0; i < NUM_SAFE_PINS; i++) {
        updi_probe_pin(SAFE_PINS[i], mhz, 115200u);
        updi_probe_pin(SAFE_PINS[i], mhz, 57600u);
        updi_probe_pin(SAFE_PINS[i], mhz, 19200u);
    }
    cli_printf("UPDI scan done.\n");
}

/* ==================== 6. UART0 PASSIVE & ACTIVE PROBE ON PA9/PA10 ==================== */
static void uart_tx_byte(Pio_t *pio, uint32_t m, uint8_t b, uint32_t bit_cyc) {
    uint32_t frame = ((uint32_t)b << 1) | (1u << 9);
    for (int i = 0; i < 10; i++) {
        if ((frame >> i) & 1u) pio->SODR = m; else pio->CODR = m;
        delay_cyc(bit_cyc);
    }
}

static void do_uart(uint32_t mhz) {
    static const uint32_t bauds[5] = {9600u, 38400u, 115200u, 460800u, 1000000u};
    cli_printf("UART PA9/PA10 passive (200ms) + active ping scan:\n");
    /* Passive edge/pulse check on PA9 & PA10 */
    uint32_t lo9 = 0, lo10 = 0, ed9 = 0, ed10 = 0;
    uint32_t prev = PIOA->PDSR;
    for (int s = 0; s < 10; s++) {
        uint32_t t0 = DWT_CYCCNT;
        while ((uint32_t)(DWT_CYCCNT - t0) < mhz * 20000u) {
            uint32_t v = PIOA->PDSR;
            if ((v ^ prev) & (1u << 9)) ed9++;
            if ((v ^ prev) & (1u << 10)) ed10++;
            if (!(v & (1u << 9))) lo9++;
            if (!(v & (1u << 10))) lo10++;
            prev = v;
        }
        wdt_pet();
        osDelay(1);
    }
    cli_printf("  Passive 200ms: PA9 edges=%u low=%u | PA10 edges=%u low=%u\n",
        (unsigned)ed9, (unsigned)lo9, (unsigned)ed10, (unsigned)lo10);

    Pin p9 = {0, 9}, p10 = {0, 10};
    PinSave sv9 = pin_save(p9), sv10 = pin_save(p10);
    for (int dir = 0; dir < 2; dir++) {
        Pin tx = dir ? p9 : p10;
        Pin rx = dir ? p10 : p9;
        Pio_t *ptx = PIOA;
        uint32_t mtx = pin_mask(tx), mrx = pin_mask(rx);
        ptx->PER = mtx | mrx;
        ptx->MDDR = mtx | mrx;
        ptx->PUER = mtx | mrx;
        ptx->SODR = mtx;
        ptx->OER = mtx;
        ptx->ODR = mrx;
        for (int bi = 0; bi < 5; bi++) {
            uint32_t bc = (mhz * 1000000u) / bauds[bi];
            uint32_t rx_edges = 0;
            uint32_t prv = (ptx->PDSR & mrx);
            __asm__ volatile("cpsid i");
            uart_tx_byte(ptx, mtx, 0x55u, bc);
            uart_tx_byte(ptx, mtx, '\r', bc);
            uart_tx_byte(ptx, mtx, '\n', bc);
            uint32_t t0 = DWT_CYCCNT;
            while ((uint32_t)(DWT_CYCCNT - t0) < mhz * 15000u) {
                uint32_t cur = (ptx->PDSR & mrx);
                if (cur != prv) { rx_edges++; prv = cur; }
            }
            __asm__ volatile("cpsie i");
            if (rx_edges) {
                cli_printf("  *** UART HIT TX=PA%d->RX=PA%d @ %u bps: %u edges!\n",
                    tx.bit, rx.bit, (unsigned)bauds[bi], (unsigned)rx_edges);
            }
            wdt_pet();
            osDelay(2);
        }
    }
    pin_restore(p9, sv9);
    pin_restore(p10, sv10);
    cli_printf("UART scan done.\n");
}

/* ==================== 7. 12-BIT HARDWARE ADC (SAFE CHANNELS AD0,AD2,AD4,AD5) ==================== */
static void do_adc(uint32_t mhz, uint32_t reps) {
    if (reps < 1u) reps = 1u;
    if (reps > 40u) reps = 40u;
    PMC_PCER0 = (1u << 29); /* ID_ADC = 29 */
    delay_cyc(mhz * 10u);
    uint32_t orig_chsr = ADC_CHSR;
    ADC_MR = (11u << 8) | (8u << 16) | (3u << 24); /* PRESCAL=11, STARTUP=512, TRACKTIM=3 */

    /* Safe channels: AD0(PA17), AD2(PA19), AD4(PB0), AD5(PB1) — NEVER touch AD1(PA18)/AD3(PA20)! */
    static const uint8_t chs[4] = {0, 2, 4, 5};
    cli_printf("ADC 12-bit (Vref=3300mV) AD0(PA17) AD2(PA19) AD4(PB0) AD5(PB1):\n");
    for (uint32_t r = 0; r < reps; r++) {
        uint32_t sum[4] = {0, 0, 0, 0};
        for (int c = 0; c < 4; c++) {
            uint32_t bit = 1u << chs[c];
            ADC_CHDR = 0xFFu;
            ADC_CHER = bit;
            delay_cyc(mhz * 20u);
            for (int s = 0; s < 16; s++) {
                ADC_CR = 2u; /* START */
                uint32_t t0 = DWT_CYCCNT;
                while (!(ADC_ISR & bit) && (uint32_t)(DWT_CYCCNT - t0) < mhz * 200u) {}
                sum[c] += (ADC_CDR(chs[c]) & 0x0FFFu);
            }
            ADC_CHDR = bit;
        }
        cli_printf("  [%02u] PA17=%4u(%4umV) PA19=%4u(%4umV) PB0=%4u(%4umV) PB1=%4u(%4umV)\n",
            (unsigned)r,
            (unsigned)(sum[0] >> 4), (unsigned)(((sum[0] >> 4) * 3300u) / 4095u),
            (unsigned)(sum[1] >> 4), (unsigned)(((sum[1] >> 4) * 3300u) / 4095u),
            (unsigned)(sum[2] >> 4), (unsigned)(((sum[2] >> 4) * 3300u) / 4095u),
            (unsigned)(sum[3] >> 4), (unsigned)(((sum[3] >> 4) * 3300u) / 4095u));
        wdt_pet();
        if (reps > 1u) osDelay(150);
    }
    if (orig_chsr) ADC_CHER = orig_chsr;
}

/* ==================== 8. FAST DWT-TIMED SPI HELPERS (SPI3 & SPI1) ==================== */
static uint8_t sw_spi_byte(Pin sck, Pin mosi, Pin miso, uint8_t tx, int cpol, int cpha, uint32_t hcyc) {
    Pio_t *pk = pin_pio(sck), *po = pin_pio(mosi);
    uint32_t mk = pin_mask(sck), mo = pin_mask(mosi);
    uint8_t rx = 0;
    for (int i = 7; i >= 0; i--) {
        if (!cpha) {
            if ((tx >> i) & 1u) po->SODR = mo; else po->CODR = mo;
            delay_cyc(hcyc);
            if (cpol) pk->CODR = mk; else pk->SODR = mk;
            delay_cyc(hcyc);
            if (pin_read(miso)) rx |= (uint8_t)(1u << i);
            if (cpol) pk->SODR = mk; else pk->CODR = mk;
        } else {
            if (cpol) pk->CODR = mk; else pk->SODR = mk;
            if ((tx >> i) & 1u) po->SODR = mo; else po->CODR = mo;
            delay_cyc(hcyc);
            if (cpol) pk->SODR = mk; else pk->CODR = mk;
            delay_cyc(hcyc);
            if (pin_read(miso)) rx |= (uint8_t)(1u << i);
        }
    }
    return rx;
}

static void sw_spi_xfer(Pin cs, Pin sck, Pin mosi, Pin miso, const uint8_t *tx, uint8_t *rx, int len, int cpol, int cpha, uint32_t hcyc) {
    Pio_t *pcs = pin_pio(cs);
    uint32_t mcs = pin_mask(cs);
    pcs->CODR = mcs;
    delay_cyc(hcyc * 2u);
    for (int i = 0; i < len; i++) {
        uint8_t b = sw_spi_byte(sck, mosi, miso, tx ? tx[i] : 0xFFu, cpol, cpha, hcyc);
        if (rx) rx[i] = b;
    }
    delay_cyc(hcyc * 2u);
    pcs->SODR = mcs;
    delay_cyc(hcyc * 2u);
}

/* ==================== 9. MPU-6500 400 kHz AUXILIARY I2C MASTER SCAN (AUX_CL/AUX_DA) ==================== */
static uint8_t mpu_r(uint8_t reg, uint32_t hc) {
    uint8_t tx[2] = {(uint8_t)(0x80u | reg), 0x00u}, rx[2];
    sw_spi_xfer((Pin){1, 14}, (Pin){1, 13}, (Pin){0, 3}, (Pin){0, 4}, tx, rx, 2, 1, 1, hc);
    return rx[1];
}
static void mpu_w(uint8_t reg, uint8_t val, uint32_t hc) {
    uint8_t tx[2] = {(uint8_t)(reg & 0x7Fu), val};
    sw_spi_xfer((Pin){1, 14}, (Pin){1, 13}, (Pin){0, 3}, (Pin){0, 4}, tx, 0, 2, 1, 1, hc);
}

static void do_mpu_aux(uint32_t mhz) {
    Pin cs = {1, 14}, sck = {1, 13}, mosi = {0, 3}, miso = {0, 4};
    PinSave sv_cs = pin_save(cs), sv_k = pin_save(sck), sv_o = pin_save(mosi), sv_i = pin_save(miso);
    /* Take SPI3 pins cleanly as GPIO (user should run 'imu suspend' first!) */
    uint32_t hc = mhz / 4u; /* ~2 MHz SPI3 */
    pin_pio(cs)->SODR = pin_mask(cs); pin_pio(cs)->MDDR = pin_mask(cs); pin_pio(cs)->OER = pin_mask(cs); pin_pio(cs)->PER = pin_mask(cs);
    pin_pio(sck)->SODR = pin_mask(sck); pin_pio(sck)->MDDR = pin_mask(sck); pin_pio(sck)->OER = pin_mask(sck); pin_pio(sck)->PER = pin_mask(sck);
    pin_pio(mosi)->SODR = pin_mask(mosi); pin_pio(mosi)->MDDR = pin_mask(mosi); pin_pio(mosi)->OER = pin_mask(mosi); pin_pio(mosi)->PER = pin_mask(mosi);
    pin_pio(miso)->ODR = pin_mask(miso); pin_pio(miso)->PER = pin_mask(miso);

    uint8_t who = mpu_r(0x75u, hc);
    uint8_t pwr1 = mpu_r(0x6Bu, hc);
    uint8_t uctrl = mpu_r(0x6Au, hc);
    uint8_t intpin = mpu_r(0x37u, hc);
    uint8_t mctrl = mpu_r(0x24u, hc);
    cli_printf("MPU-6500 AUX I2C_MST SCAN (0x03..0x77): WHO=%02x PWR1=%02x UCTRL=%02x INTPIN=%02x MCTRL=%02x\n",
        who, pwr1, uctrl, intpin, mctrl);

    if (who == 0x70u) {
        mpu_w(0x6Bu, 0x01u, hc); /* Wake PLL */
        osDelay(5);
        mpu_w(0x37u, (uint8_t)(intpin & ~0x02u), hc); /* Disable BYPASS_EN */
        mpu_w(0x6Au, (uint8_t)(uctrl | 0x20u), hc);   /* Enable I2C_MST_EN */
        mpu_w(0x24u, 0x4Du, hc); /* WAIT_FOR_ES=1, 400 kHz I2C master */
        mpu_w(0x23u, 0x00u, hc);
        osDelay(2);

        int hits = 0, timeouts = 0, nacks = 0;
        for (uint8_t addr = 0x03u; addr <= 0x77u; addr++) {
            (void)mpu_r(0x36u, hc); /* Clear I2C_MST_STATUS */
            mpu_w(0x31u, (uint8_t)(0x80u | addr), hc); /* SLV4_ADDR = READ addr */
            mpu_w(0x32u, 0x00u, hc);                   /* SLV4_REG = 0x00 */
            mpu_w(0x34u, 0x80u, hc);                   /* SLV4_EN = 1 */
            uint8_t st = 0;
            for (int t = 0; t < 40; t++) {
                delay_cyc(mhz * 100u);
                st = mpu_r(0x36u, hc);
                if (st & 0x50u) break; /* bit6=SLV4_DONE or bit4=SLV4_NACK */
            }
            if (!(st & 0x50u)) {
                timeouts++;
            } else if (st & 0x10u) {
                nacks++;
            } else {
                uint8_t di = mpu_r(0x35u, hc); /* I2C_SLV4_DI */
                cli_printf("  *** MPU AUX_I2C ACK! addr=0x%02x st=%02x reg00=%02x\n", addr, st, di);
                hits++;
            }
            if ((addr & 0x0Fu) == 0u) { wdt_pet(); osDelay(1); }
        }
        cli_printf("MPU AUX_I2C summary: hits=%d nacks=%d timeouts=%d\n", hits, nacks, timeouts);
        /* Restore MPU regs */
        mpu_w(0x24u, mctrl, hc);
        mpu_w(0x37u, intpin, hc);
        mpu_w(0x6Au, uctrl, hc);
        mpu_w(0x6Bu, pwr1, hc);
    }
    pin_restore(cs, sv_cs); pin_restore(sck, sv_k); pin_restore(mosi, sv_o); pin_restore(miso, sv_i);
}

/* ==================== 10. SPI1 EXTERNAL 8-PIN FLASH & CIRQUE 1CA037 FULL DUMP ==================== */
static void do_spi1_probe(uint32_t mhz, int mode) {
    /* mode 0 = External SPI Flash (PA29=0 and PA29=1), mode 1 = Cirque 1CA037 full 0x00..0x7F */
    Pin cs = {0, 28}, mux = {0, 29}, sck = {0, 27}, mosi = {1, 3}, miso = {1, 2};
    PinSave sv_cs = pin_save(cs), sv_mx = pin_save(mux), sv_k = pin_save(sck), sv_o = pin_save(mosi), sv_i = pin_save(miso);
    uint32_t hc = mhz / 2u; /* ~1 MHz SPI1 */

    pin_pio(cs)->SODR = pin_mask(cs); pin_pio(cs)->MDDR = pin_mask(cs); pin_pio(cs)->OER = pin_mask(cs); pin_pio(cs)->PER = pin_mask(cs);
    pin_pio(mux)->MDDR = pin_mask(mux); pin_pio(mux)->OER = pin_mask(mux); pin_pio(mux)->PER = pin_mask(mux);
    pin_pio(mosi)->SODR = pin_mask(mosi); pin_pio(mosi)->MDDR = pin_mask(mosi); pin_pio(mosi)->OER = pin_mask(mosi); pin_pio(mosi)->PER = pin_mask(mosi);
    pin_pio(miso)->ODR = pin_mask(miso); pin_pio(miso)->PER = pin_mask(miso);

    if (mode == 0) {
        /* External SPI Flash check on BOTH PA29=0 and PA29=1 (Mode 0) */
        pin_pio(sck)->CODR = pin_mask(sck); pin_pio(sck)->MDDR = pin_mask(sck); pin_pio(sck)->OER = pin_mask(sck); pin_pio(sck)->PER = pin_mask(sck);
        for (int mv = 0; mv <= 1; mv++) {
            if (mv) pin_pio(mux)->SODR = pin_mask(mux); else pin_pio(mux)->CODR = pin_mask(mux);
            delay_cyc(mhz * 20u);
            uint8_t tx_id[4] = {0x9Fu, 0, 0, 0}, rx_id[4];
            uint8_t tx_sr[2] = {0x05u, 0}, rx_sr[2];
            sw_spi_xfer(cs, sck, mosi, miso, tx_id, rx_id, 4, 0, 0, hc);
            sw_spi_xfer(cs, sck, mosi, miso, tx_sr, rx_sr, 2, 0, 0, hc);
            cli_printf("SPI1 PA29=%d JEDEC(9F)=%02x %02x %02x SR(05)=%02x\n",
                mv, rx_id[1], rx_id[2], rx_id[3], rx_sr[1]);
            if (rx_id[1] != 0x00u && rx_id[1] != 0xFFu) {
                /* Scan 64KB blocks up to 2MB for non-0xFF headers */
                cli_printf("  Flash non-FF 4KB sector scan (first 256 sectors = 1MB):\n");
                for (uint32_t sec = 0; sec < 256u; sec++) {
                    uint32_t addr = sec * 4096u;
                    uint8_t txr[20], rxr[20];
                    txr[0] = 0x03u; txr[1] = (uint8_t)(addr >> 16); txr[2] = (uint8_t)(addr >> 8); txr[3] = 0;
                    for (int k = 4; k < 20; k++) txr[k] = 0;
                    sw_spi_xfer(cs, sck, mosi, miso, txr, rxr, 20, 0, 0, hc);
                    int nonff = 0;
                    for (int k = 4; k < 20; k++) if (rxr[k] != 0xFFu) nonff = 1;
                    if (nonff) {
                        cli_printf("    @%06x: %02x%02x%02x%02x %02x%02x%02x%02x %02x%02x%02x%02x %02x%02x%02x%02x\n",
                            (unsigned)addr,
                            rxr[4], rxr[5], rxr[6], rxr[7], rxr[8], rxr[9], rxr[10], rxr[11],
                            rxr[12], rxr[13], rxr[14], rxr[15], rxr[16], rxr[17], rxr[18], rxr[19]);
                    }
                    if ((sec & 15u) == 15u) { wdt_pet(); osDelay(2); }
                }
            }
        }
    } else {
        /* Cirque 1CA037 Mode 2 full 0x00..0x7F register dump (PA29 = original or 1) */
        pin_pio(sck)->SODR = pin_mask(sck); pin_pio(sck)->MDDR = pin_mask(sck); pin_pio(sck)->OER = pin_mask(sck); pin_pio(sck)->PER = pin_mask(sck);
        for (int mv = 0; mv <= 1; mv++) {
            if (mv) pin_pio(mux)->SODR = pin_mask(mux); else pin_pio(mux)->CODR = pin_mask(mux);
            delay_cyc(mhz * 20u);
            uint8_t t0[3] = {0x00u, 0xFBu, 0xFBu}, r0[3];
            uint8_t t2[3] = {0x04u, 0xFBu, 0xFBu}, r2[3];
            sw_spi_xfer(cs, sck, mosi, miso, t0, r0, 3, 1, 0, hc);
            sw_spi_xfer(cs, sck, mosi, miso, t2, r2, 3, 1, 0, hc);
            cli_printf("CIRQUE PA29=%d reg00=%02x,%02x reg02=%02x,%02x\n", mv, r0[1], r0[2], r2[1], r2[2]);
            if (r2[2] == 0xC4u || r0[2] == 0x20u || r2[1] == 0xC4u) {
                for (uint8_t row = 0; row < 0x80u; row += 16u) {
                    cli_printf("  %02x:", row);
                    for (uint8_t j = 0; j < 16u; j++) {
                        uint8_t reg = (uint8_t)(row + j);
                        if (reg == 0x51u) { cli_printf(" --"); continue; } /* skip FIFO pop */
                        uint8_t tx[3] = {(uint8_t)(reg << 1), 0xFBu, 0xFBu}, rx[3];
                        sw_spi_xfer(cs, sck, mosi, miso, tx, rx, 3, 1, 0, hc);
                        cli_printf(" %02x", rx[2]);
                    }
                    cli_printf("\n");
                    wdt_pet(); osDelay(2);
                }
            }
        }
    }
    pin_restore(cs, sv_cs); pin_restore(mux, sv_mx); pin_restore(sck, sv_k); pin_restore(mosi, sv_o); pin_restore(miso, sv_i);
}

/* Fixed SRAM mailbox for tapped nRF52832 replies (near top of 160KB SRAM 0x20027c00, below main stack) */
#define RF_MBOX_LEN   (*(volatile uint32_t *)0x2001FC00u)
#define RF_MBOX_CNT   (*(volatile uint32_t *)0x2001FC04u)
#define RF_TRACE_FLAG (*(volatile uint32_t *)0x2001FC48u)
#define RF_MBOX_DATA  ((volatile uint8_t *)0x2001FC08u)

/* Called from 0x41530a whenever ANY nRF52832 packet enters radio_rx_cb (r5=buf, r7=len) */
void rf_rx_tap_c(const uint8_t *buf, uint32_t len) {
    uint32_t n = (len > 64u) ? 64u : len;
    for (uint32_t i = 0; i < n; i++) RF_MBOX_DATA[i] = buf[i];
    RF_MBOX_LEN = n;
    RF_MBOX_CNT = RF_MBOX_CNT + 1u;
    if (RF_TRACE_FLAG == 0x55AA1234u || (n >= 2u && buf[0] == 0xCAu && buf[1] == 0xFEu)) {
        cli_printf("RF_IN[%u]:", (unsigned)n);
        for (uint32_t i = 0; i < n && i < 20u; i++) cli_printf(" %02x", buf[i]);
        cli_printf("\n");
    }
}

/* Paced wrapper for 0x415858 (0x5A RF update chunk) so nRF52832 NVMC (4.1ms/chunk) never overruns! */
__attribute__((section(".text.rfpace"), used))
int rf_chunk_paced(const void *buf, uint32_t len) {
    osDelay(8);
    int r = ((int (*)(const void *, uint32_t))0x00415859u)(buf, len);
    osDelay(8);
    wdt_pet();
    return r;
}

/* Naked trampoline at .text.rftap hooked at 0x41530a (orig: 7828 2600 = ldrb r0,[r5,#0]; movs r6,#0) */
__attribute__((naked, section(".text.rftap"), used))
void rf_rx_tap_entry(void) {
    __asm__ volatile(
        "push {r0-r3, r12, lr}\n"
        "mov r0, r5\n"
        "mov r1, r7\n"
        "bl rf_rx_tap_c\n"
        "pop {r0-r3, r12, lr}\n"
        "ldrb r0, [r5, #0]\n"
        "movs r6, #0\n"
        "ldr r12, =0x0041530f\n"
        "bx r12\n"
    );
}

/* ==================== 11. VALVE-NATIVE radio_send() & RF UPDATE DIAGNOSTIC ==================== */
static void do_rf_raw(uint32_t mhz, uint8_t sub, uint8_t a1, uint8_t a2) {
    (void)mhz;
    volatile uint32_t *rstats = (volatile uint32_t *)0x20016f98u;
    if (sub == 0xFEu) {
        /* Test 0x59 (START), 1x 0x5A (48B chunk from 0x458000), and 0x5B (hash) with live RF_IN trace! */
        RF_TRACE_FLAG = 0x55AA1234u;
        cli_printf("RFTEST: sending 0x59 (START)...\n");
        int r0 = radio_send(0x59u, 0, 0);
        osDelay(30);
        (void)radio_send(0x57u, 0, 0);
        osDelay(20);
        cli_printf("RFTEST: 0x59 ret=%d | sending 0x5A (48B from 0x458000)...\n", r0);
        int r1 = radio_send(0x5Au, (const void *)0x00458000u, 48u);
        osDelay(140);
        (void)radio_send(0x57u, 0, 0);
        osDelay(20);
        cli_printf("RFTEST: 0x5A(0) ret=%d | sending 0x5A(48)...\n", r1);
        int r2 = radio_send(0x5Au, (const void *)0x00458030u, 48u);
        osDelay(30);
        (void)radio_send(0x57u, 0, 0);
        osDelay(20);
        cli_printf("RFTEST: 0x5A(48) ret=%d | tx=%u rx=%u\n", r2, (unsigned)rstats[0], (unsigned)rstats[1]);
        RF_TRACE_FLAG = 0u;
        return;
    }
    if (sub == 0xFDu) {
        RF_TRACE_FLAG = a1 ? 0x55AA1234u : 0u;
        cli_printf("RF_TRACE=%u\n", (unsigned)a1);
        return;
    }
    uint32_t tx0 = rstats[0], rx0 = rstats[1], mc0 = RF_MBOX_CNT;
    int r1 = 0, r2 = 0, r3 = 0;
    if (sub == 0x63u) {
        r1 = radio_send(0x63u, 0, 0);
    } else {
        uint8_t p[3] = { sub, a1, a2 };
        r1 = radio_send(0x7Au, p, 3u);
    }
    osDelay(15);
    r2 = radio_send(0x57u, 0, 0);
    osDelay(8);
    r3 = radio_send(0x57u, 0, 0);
    osDelay(5);

    cli_printf("RF_SEND sub=%02x a1=%u a2=%u ret=%d/%d/%d tx=%u->%u rx=%u->%u mbox=%u->%u len=%u\n",
        sub, a1, a2, r1, r2, r3,
        (unsigned)tx0, (unsigned)rstats[0], (unsigned)rx0, (unsigned)rstats[1],
        (unsigned)mc0, (unsigned)RF_MBOX_CNT, (unsigned)RF_MBOX_LEN);
    uint32_t n = RF_MBOX_LEN;
    if (n > 64u) n = 64u;
    cli_printf("RF rx[0..31]:");
    for (uint32_t i = 0; i < 32u; i++) cli_printf(" %02x", i < n ? RF_MBOX_DATA[i] : 0u);
    cli_printf("\nRF rx[32..63]:");
    for (uint32_t i = 32u; i < 64u; i++) cli_printf(" %02x", i < n ? RF_MBOX_DATA[i] : 0u);
    cli_printf("\n");
}

static void do_hall(uint32_t mhz) {
    /* Test PB0 (AD4) with PB1 (pin_hall_sensor_enable) LOW vs HIGH! */
    Pin pb1 = {1, 1};
    PinSave sv = pin_save(pb1);
    PMC_PCER0 = (1u << 29);
    ADC_MR = (11u << 8) | (8u << 16) | (3u << 24);
    PIOB->PER = (1u << 1); PIOB->MDDR = (1u << 1); PIOB->OER = (1u << 1);
    for (int en = 0; en <= 1; en++) {
        if (en) PIOB->SODR = (1u << 1); else PIOB->CODR = (1u << 1);
        osDelay(5);
        ADC_CHDR = 0xFFu; ADC_CHER = (1u << 4);
        delay_cyc(mhz * 20u);
        uint32_t s = 0;
        for (int i = 0; i < 16; i++) {
            ADC_CR = 2u;
            uint32_t t0 = DWT_CYCCNT;
            while (!(ADC_ISR & (1u << 4)) && (uint32_t)(DWT_CYCCNT - t0) < mhz * 200u) {}
            s += (ADC_CDR(4) & 0x0FFFu);
        }
        ADC_CHDR = (1u << 4);
        uint32_t avg = s >> 4;
        cli_printf("HALL PB1=%d -> PB0(AD4)=%u (%u mV)\n", en, (unsigned)avg, (unsigned)((avg * 3300u) / 4095u));
    }
    pin_restore(pb1, sv);
}

/* ==================== 12. MEMORY PEEK (SAFE READ-ONLY 32-BIT) ==================== */
static void do_peek(uint32_t addr, uint32_t words) {
    if (words < 1u) words = 4u;
    if (words > 32u) words = 32u;
    for (uint32_t i = 0; i < words; i++) {
        if ((i & 3u) == 0u) cli_printf("%08x:", (unsigned)(addr + i * 4u));
        cli_printf(" %08x", (unsigned)(*(volatile uint32_t *)(addr + i * 4u)));
        if ((i & 3u) == 3u || i + 1u == words) cli_printf("\n");
    }
}

/* ==================== ENTRY POINT @ 0x00440680 ==================== */
__attribute__((section(".text.entry"), used))
void cmd_capscan(int argc, char **argv) {
    uint32_t mhz = dwt_init_and_cal_mhz();
    if (argc < 2) {
        cli_printf("CAPSCAN v1 (%uMHz): audio <info|edges [ms]|extpu|i2c|updi|uart|adc [n]|mpu|flash|cirque|rf <op> [arg]|peek <addr> [n]>\n", (unsigned)mhz);
        return;
    }
    const char *sub = argv[1];
    if (fw_strcmp(sub, "info") == 0) do_info(mhz);
    else if (fw_strcmp(sub, "edges") == 0) do_edges(mhz, argc >= 3 ? parse_u32(argv[2], 2000u) : 2000u);
    else if (fw_strcmp(sub, "extpu") == 0) do_extpu(mhz);
    else if (fw_strcmp(sub, "i2c") == 0) do_i2c(mhz);
    else if (fw_strcmp(sub, "updi") == 0) do_updi(mhz);
    else if (fw_strcmp(sub, "uart") == 0) do_uart(mhz);
    else if (fw_strcmp(sub, "adc") == 0) do_adc(mhz, argc >= 3 ? parse_u32(argv[2], 1u) : 1u);
    else if (fw_strcmp(sub, "mpu") == 0) do_mpu_aux(mhz);
    else if (fw_strcmp(sub, "flash") == 0) do_spi1_probe(mhz, 0);
    else if (fw_strcmp(sub, "cirque") == 0) do_spi1_probe(mhz, 1);
    else if (fw_strcmp(sub, "rf") == 0) do_rf_raw(mhz,
        (uint8_t)parse_u32(argc >= 3 ? argv[2] : "0", 0u),
        (uint8_t)parse_u32(argc >= 4 ? argv[3] : "0", 0u),
        (uint8_t)parse_u32(argc >= 5 ? argv[4] : "0", 0u));
    else if (fw_strcmp(sub, "hall") == 0) do_hall(mhz);
    else if (fw_strcmp(sub, "peek") == 0 && argc >= 3) do_peek(parse_u32(argv[2], 0x400E0E00u), argc >= 4 ? parse_u32(argv[3], 4u) : 4u);
    else cli_printf("Unknown capscan cmd: %s\n", sub);
}
