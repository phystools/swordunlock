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
typedef int (*io_write_fn)(uint32_t dev, const void *buf, uint32_t len);
typedef int (*u8_void_fn)(void);
typedef void (*void_fn)(void);

#define cli_printf       ((printf_fn)0x0042a52fu)
#define osDelay          ((delay_fn)0x0042a5b1u)
#define fw_strcmp        ((strcmp_fn)0x00412dd9u)
#define radio_send       ((radio_cmd_fn)0x00414e45u)
#define io_write         ((io_write_fn)0x0042fcb5u)
#define usb_hid_tx_ready ((u8_void_fn)0x00437555u)
#define usb_hid_flush    ((void_fn)0x00418d5du)

/* Valve Watchman v3 USB HID 0x76 debug ring & TX staging registers (verified in app20181109.bin) */
#define USB_RX_HEAD      (*(volatile uint32_t *)0x20000254u)
#define USB_RX_TAIL      (*(volatile uint32_t *)0x20000258u)
#define USB_RX_CNT       (*(volatile uint32_t *)0x2000025Cu)
#define HID_TX_TIMED_OUT (*(volatile uint8_t  *)0x200011B8u)
#define HID_TX_STAGED    (*(volatile uint8_t  *)0x2001B9DDu)
#define VRC_QUEUE_CNT    (*(volatile uint32_t *)0x20019D9Cu)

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
#define RSTC_SR   (*(volatile uint32_t *)0x400E1404u)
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

__attribute__((noinline))
static void wdt_pet(void) {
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

/* Fixed SRAM mailbox & boot-cached state (unused upper SRAM next to RF_MBOX, below main stack 0x20027c00) */
#define RF_MBOX_LEN      (*(volatile uint32_t *)0x2001FC00u)
#define RF_MBOX_CNT      (*(volatile uint32_t *)0x2001FC04u)
#define RF_MBOX_DATA     ((volatile uint8_t *)0x2001FC08u)
#define RF_TRACE_FLAG    (*(volatile uint32_t *)0x2001FC48u)
#define CAL_MHZ_MAGIC    (*(volatile uint32_t *)0x2001FC60u)
#define CAL_MHZ_VAL      (*(volatile uint32_t *)0x2001FC64u)
#define RSTC_LATCH_MAGIC (*(volatile uint32_t *)0x2001FC70u)
#define RSTC_LATCH_SR    (*(volatile uint32_t *)0x2001FC74u)
#define ATTINY_PRIMED    (*(volatile uint32_t *)0x2001FC78u)
#define RF_QUIET_FLAG    (*(volatile uint32_t *)0x2001FC7Cu)

#define MAGIC_CAL_MHZ    0x43414C31u
#define MAGIC_RSTC_LATCH 0x52535431u
#define MAGIC_PRIMED     0x50524D31u
#define MAGIC_QUIET      0x51554931u

typedef struct {
    int r[3];
    uint32_t mc0, mc1, len;
    uint8_t data[64];
} RfXferRes;

/* Single-threaded shell scratch buffers in verified-free upper SRAM (0x2001FC80..0x2001FF87,
 * well inside free region 0x2001d8c8..0x20027c00) to keep Watchman's 1,536 B shell stack tiny. */
typedef struct {
    uint8_t  rf_snap[64];
    uint8_t  rf_rep48[48];
    uint8_t  ch[32];
    uint8_t  pad_q[64];
    char     line_buf[224];
    union { uint32_t w[32]; int16_t s[64]; } cirque_a;
    uint32_t cirque_b[32];
    RfXferRes rf_res;
} ShellScratch;

#define SHELL_SCRATCH ((ShellScratch *)0x2001FC80u)

/* Work around Valve's linear (non-wrapping) memcpy in EP5 OUT RX callback @ 0x41af30:
 * reset empty 256 B RX ring indices to 0 so subsequent commands never cross byte 256. */
static void usb_rx_realign(void) {
    __asm__ volatile("cpsid i");
    if (USB_RX_CNT == 0u) {
        USB_RX_HEAD = 0u;
        USB_RX_TAIL = 0u;
    }
    __asm__ volatile("cpsie i");
}

/* Yield cleanly until USB HID 0x76 EP 0x82 IN is idle and staging buffer is empty,
 * avoiding Valve's short busy-wait drop in 0x41e26c ("HID Debug Interface timed out!"). */
__attribute__((noinline))
static void usb_tx_wait_ready(void) {
    for (uint32_t ms = 0u; ms < 25u; ms++) {
        if (usb_hid_tx_ready()) {
            if (HID_TX_STAGED == 0u) break;
            usb_hid_flush();
        }
        wdt_pet();
        osDelay(1);
    }
}

__attribute__((noinline))
static void usb_tx_paced(const char *s, uint32_t len) {
    for (uint32_t off = 0u; off < len; ) {
        usb_tx_wait_ready();
        HID_TX_TIMED_OUT = 0u;
        uint32_t chunk = len - off;
        if (chunk > 62u) chunk = 62u;
        (void)io_write(4u, s + off, chunk);
        off += chunk;
    }
    usb_tx_wait_ready();
    wdt_pet();
}

static uint32_t latch_rstc_sr(void) {
    uint32_t cur = RSTC_SR;
    if (RSTC_LATCH_MAGIC != MAGIC_RSTC_LATCH ||
        (cur & 0x0700u) != (RSTC_LATCH_SR & 0x0700u) ||
        (cur & 0x0001u) != 0u) {
        RSTC_LATCH_SR = cur;
        RSTC_LATCH_MAGIC = MAGIC_RSTC_LATCH;
    }
    return RSTC_LATCH_SR;
}

static uint32_t dwt_init_and_cal_mhz(void) {
    DEMCR |= (1u << 24);
    DWT_CTRL |= 1u;
    if (CAL_MHZ_MAGIC == MAGIC_CAL_MHZ) {
        uint32_t cached = CAL_MHZ_VAL;
        if (cached >= 24u && cached <= 140u) return cached;
    }
    uint32_t c0 = DWT_CYCCNT;
    osDelay(10);
    uint32_t c1 = DWT_CYCCNT;
    uint32_t mhz = (c1 - c0) / 10000u;
    if (mhz < 24u || mhz > 140u) mhz = 120u;
    CAL_MHZ_VAL = mhz;
    CAL_MHZ_MAGIC = MAGIC_CAL_MHZ;
    return mhz;
}

static inline void delay_cyc(uint32_t cyc) {
    uint32_t t0 = DWT_CYCCNT;
    while ((uint32_t)(DWT_CYCCNT - t0) < cyc) { }
}

typedef uint8_t Pin; /* 0..31 = PA0..PA31, 32..47 = PB0..PB15 */
#define PA(b) ((Pin)(b))
#define PB(b) ((Pin)(32u + (b)))

static inline Pio_t *pin_pio(Pin p) { return (p >= 32u) ? PIOB : PIOA; }
static inline uint32_t pin_bit(Pin p) { return (uint32_t)(p & 31u); }
static inline uint32_t pin_mask(Pin p) { return 1u << (p & 31u); }
static inline char pin_ch(Pin p) { return (p >= 32u) ? 'B' : 'A'; }

typedef uint8_t PinSave; /* bit0:PSR bit1:OSR bit2:ODSR bit3:MDSR bit4:PUSR bit5:PPDSR */

__attribute__((noinline))
static PinSave pin_save(Pin p) {
    Pio_t *pio = pin_pio(p);
    uint32_t m = pin_mask(p);
    uint8_t s = 0u;
    if (pio->PSR   & m) s |= 1u;
    if (pio->OSR   & m) s |= 2u;
    if (pio->ODSR  & m) s |= 4u;
    if (pio->MDSR  & m) s |= 8u;
    if (pio->PUSR  & m) s |= 16u;
    if (pio->PPDSR & m) s |= 32u;
    return s;
}

__attribute__((noinline))
static void pin_restore(Pin p, PinSave s) {
    Pio_t *pio = pin_pio(p);
    uint32_t m = pin_mask(p);
    if (s & 4u)  pio->SODR  = m; else pio->CODR  = m;
    if (s & 8u)  pio->MDER  = m; else pio->MDDR  = m;
    if (s & 16u) pio->PUDR  = m; else pio->PUER  = m;
    if (s & 32u) pio->PPDDR = m; else pio->PPDER = m;
    if (s & 2u)  pio->OER   = m; else pio->ODR   = m;
    if (s & 1u)  pio->PER   = m; else pio->PDR   = m;
}

__attribute__((noinline))
static void pin_cfg_out(Pin p, int hi) {
    Pio_t *pio = pin_pio(p);
    uint32_t m = pin_mask(p);
    if (hi) pio->SODR = m; else pio->CODR = m;
    pio->MDDR = m;
    pio->OER = m;
    pio->PER = m;
}

static inline int pin_read(Pin p) {
    return (int)((pin_pio(p)->PDSR >> pin_bit(p)) & 1u);
}

/* Safe unassigned / non-critical ATSAMG55J19 pins (strictly excludes USB, SWD, VBUS, CRESET_B, ERASE, SPI5, TWI2) */
static const Pin SAFE_PINS[] = {
    PA(9), PA(10), PA(7), PA(8), PA(16), PA(24),
    PA(25), PA(26), PA(29), PA(30), PB(0), PB(1),
    PB(8), PB(9), PA(2), PA(17), PA(19), PB(10), PB(11)
};
#define NUM_SAFE_PINS (sizeof(SAFE_PINS) / sizeof(SAFE_PINS[0]))

static int parse_u32_strict(const char *s, uint32_t *out) {
    if (!s || !*s) return 0;
    uint32_t v = 0u;
    if (s[0] == '0' && (s[1] == 'x' || s[1] == 'X')) {
        s += 2;
        if (!*s) return 0;
        int digits = 0;
        while (*s) {
            char c = *s++;
            uint32_t d;
            if (c >= '0' && c <= '9') d = (uint32_t)(c - '0');
            else if (c >= 'a' && c <= 'f') d = (uint32_t)(c - 'a' + 10);
            else if (c >= 'A' && c <= 'F') d = (uint32_t)(c - 'A' + 10);
            else return 0;
            if (++digits > 8) return 0;
            v = (v << 4) | d;
        }
        *out = v;
        return 1;
    }
    int digits = 0;
    while (*s) {
        char c = *s++;
        if (c < '0' || c > '9') return 0;
        uint32_t d = (uint32_t)(c - '0');
        if (v > 429496729u || (v == 429496729u && d > 5u)) return 0;
        v = v * 10u + d;
        digits++;
    }
    if (digits == 0) return 0;
    *out = v;
    return 1;
}

static uint32_t parse_u32(const char *s, uint32_t defv) {
    uint32_t v;
    return parse_u32_strict(s, &v) ? v : defv;
}

/* ==================== 1. INFO ==================== */
__attribute__((noinline))
static void do_info(uint32_t mhz) {
    uint32_t rstc = RSTC_LATCH_SR;
    cli_printf("CAPSCAN v1 | MCLK=%u MHz\n", (unsigned)mhz);
    cli_printf("RSTC_SR=0x%08x (rsttyp=%u)\n", (unsigned)rstc, (unsigned)((rstc >> 8) & 7u));
    for (int i = 0; i < 2; i++) {
        Pio_t *p = i ? PIOB : PIOA;
        usb_tx_wait_ready();
        cli_printf("PIO%c PSR=%08x OSR=%08x PDSR=%08x PUSR=%08x ABC0=%08x ABC1=%08x\n",
            i ? 'B' : 'A',
            (unsigned)p->PSR, (unsigned)p->OSR, (unsigned)p->PDSR,
            (unsigned)p->PUSR, (unsigned)p->ABCDSR[0], (unsigned)p->ABCDSR[1]);
    }
    usb_tx_wait_ready();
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
__attribute__((noinline))
static void do_edges(uint32_t mhz, uint32_t ms) {
    if (ms < 50u) ms = 50u;
    if (ms > 10000u) ms = 10000u;
    uint32_t cnt[48];
    memset(cnt, 0, sizeof(cnt));
    uint32_t prev[2] = { PIOA->PDSR, PIOB->PDSR & 0xFFFFu };
    uint32_t slices = ms / 20u;
    if (slices == 0u) slices = 1u;
    uint32_t slice_cyc = mhz * 20000u;
    for (uint32_t s = 0; s < slices; s++) {
        uint32_t t0 = DWT_CYCCNT;
        while ((uint32_t)(DWT_CYCCNT - t0) < slice_cyc) {
            uint32_t cur[2] = { PIOA->PDSR, PIOB->PDSR & 0xFFFFu };
            for (int p = 0; p < 2; p++) {
                uint32_t d = cur[p] ^ prev[p];
                if (d) {
                    prev[p] = cur[p];
                    uint32_t *base = cnt + (p * 32);
                    while (d) {
                        base[__builtin_ctz(d)]++;
                        d &= d - 1u;
                    }
                }
            }
        }
        wdt_pet();
        osDelay(1);
    }
    for (int p = 0; p < 2; p++) {
        cli_printf("EDGES(%ums) P%c:", (unsigned)ms, p ? 'B' : 'A');
        int any = 0, lim = p ? 16 : 32;
        for (int i = 0; i < lim; i++) {
            uint32_t c = cnt[p * 32 + i];
            if (c) { cli_printf(" P%c%d=%u", p ? 'B' : 'A', i, (unsigned)c); any = 1; }
        }
        if (!any) cli_printf(" none");
        cli_printf("\n");
    }
}

/* ==================== 3. EXTERNAL PULL-UP / CIRCUIT CLASSIFIER ==================== */
static int extpu_step(Pin p, int drive_hi, uint32_t mhz, int *out_drv, int *out_after) {
    Pio_t *pio = pin_pio(p);
    uint32_t m = pin_mask(p);
    if (drive_hi) pio->SODR = m; else pio->CODR = m;
    pio->OER = m;
    delay_cyc(mhz * 50u);
    *out_drv = pin_read(p);
    pio->ODR = m;
    uint32_t t0 = DWT_CYCCNT;
    int us = -1;
    while ((uint32_t)(DWT_CYCCNT - t0) < mhz * 500u) {
        if (pin_read(p) != drive_hi) { us = (int)((DWT_CYCCNT - t0) / mhz); break; }
    }
    *out_after = pin_read(p);
    return us;
}

__attribute__((noinline))
static void do_extpu(uint32_t mhz) {
    cli_printf("EXTPU:\n");
    for (unsigned i = 0; i < NUM_SAFE_PINS; i++) {
        Pin p = SAFE_PINS[i];
        Pio_t *pio = pin_pio(p);
        uint32_t m = pin_mask(p);
        PinSave sv = pin_save(p);
        int idle = pin_read(p), drv_l, after_l, drv_h, after_h;
        pio->PER = m; pio->PUDR = m; pio->PPDDR = m; pio->MDDR = m;
        int rise_us = extpu_step(p, 0, mhz, &drv_l, &after_l);
        int fall_us = extpu_step(p, 1, mhz, &drv_h, &after_h);
        pin_restore(p, sv);

        const char *cls = "ACTIVE";
        if (drv_l == 1) cls = "HARD_HI";
        else if (drv_h == 0) cls = "HARD_LO";
        else if (after_l == 1 && after_h == 1) cls = "EXT_PU!";
        else if (after_l == 0 && after_h == 0) cls = "EXT_PD";
        else if (after_l == 0 && after_h == 1) cls = "FLOAT";

        cli_printf(" P%c%u %d L%d(%d) H%d(%d) %s\n",
            pin_ch(p), (unsigned)pin_bit(p), idle, after_l, rise_us, after_h, fall_us, cls);
        wdt_pet();
        if ((i & 3u) == 3u) osDelay(2);
    }
}

/* ==================== 4. TRUE 100kHz & 400kHz OPEN-DRAIN I2C SCANNER ==================== */
static void i2c_scl_hi(Pin scl, uint32_t half_cyc) {
    pin_pio(scl)->SODR = pin_mask(scl);
    uint32_t t0 = DWT_CYCCNT;
    while (!pin_read(scl) && (uint32_t)(DWT_CYCCNT - t0) < half_cyc * 40u) {}
    delay_cyc(half_cyc);
}

static int i2c_probe_pair(Pin sda, Pin scl, uint32_t half_cyc, uint8_t *hits, int max_hits, int *line_ok) {
    Pio_t *ps = pin_pio(sda), *pc = pin_pio(scl);
    uint32_t ms = pin_mask(sda), mc = pin_mask(scl);
    PinSave sv_s = pin_save(sda), sv_c = pin_save(scl);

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
        for (int k = 0; k < 9; k++) {
            pc->CODR = mc; delay_cyc(half_cyc);
            pc->SODR = mc; delay_cyc(half_cyc);
        }
        for (uint32_t addr = 0x03u; addr <= 0x77u; addr++) {
            ps->SODR = ms; pc->SODR = mc; delay_cyc(half_cyc);
            ps->CODR = ms; delay_cyc(half_cyc);
            pc->CODR = mc; delay_cyc(half_cyc);
            uint32_t b = (addr << 1);
            for (int bit = 7; bit >= 0; bit--) {
                if ((b >> bit) & 1u) ps->SODR = ms; else ps->CODR = ms;
                delay_cyc(half_cyc >> 1);
                i2c_scl_hi(scl, half_cyc);
                pc->CODR = mc;
                delay_cyc(half_cyc >> 1);
            }
            ps->SODR = ms;
            delay_cyc(half_cyc >> 1);
            i2c_scl_hi(scl, half_cyc);
            int ack = (pin_read(sda) == 0);
            pc->CODR = mc; delay_cyc(half_cyc);
            ps->CODR = ms; delay_cyc(half_cyc);
            pc->SODR = mc; delay_cyc(half_cyc);
            ps->SODR = ms; delay_cyc(half_cyc * 2u);

            if (ack && nhits < max_hits) hits[nhits++] = (uint8_t)addr;
            if ((addr & 0x0Fu) == 0u) wdt_pet();
        }
    }
    pin_restore(sda, sv_s);
    pin_restore(scl, sv_c);
    return nhits;
}

__attribute__((noinline))
static void do_i2c(uint32_t mhz) {
    static const Pin PAIRS[13][2] = {
        {PA(6), PA(5)}, {PA(10), PA(9)}, {PA(9), PA(10)},
        {PB(0), PB(1)}, {PB(1), PB(0)}, {PA(7), PA(8)}, {PA(8), PA(7)},
        {PA(25), PA(26)}, {PA(26), PA(25)}, {PA(29), PA(30)}, {PA(30), PA(29)},
        {PA(16), PA(24)}, {PB(8), PB(9)}
    };
    cli_printf("I2C:\n");
    for (int i = 0; i < 13; i++) {
        Pin sda = PAIRS[i][0], scl = PAIRS[i][1];
        uint8_t h1[16], h4[16];
        int ok1 = 0, ok4 = 0;
        int n1 = i2c_probe_pair(sda, scl, mhz * 5u, h1, 16, &ok1);
        osDelay(2);
        int n4 = i2c_probe_pair(sda, scl, (mhz * 5u) / 4u, h4, 16, &ok4);
        cli_printf(" P%c%u/P%c%u %d/%d 100k[%d]:",
            pin_ch(sda), (unsigned)pin_bit(sda), pin_ch(scl), (unsigned)pin_bit(scl), ok1, ok4, n1);
        for (int j = 0; j < n1; j++) cli_printf(" %02x", h1[j]);
        cli_printf(" 400k[%d]:", n4);
        for (int j = 0; j < n4; j++) cli_printf(" %02x", h4[j]);
        cli_printf("\n");
        osDelay(3);
    }
}

/* ==================== 5. TRUE 115,200 bps HARDWARE-TIMED UPDI SCANNER ==================== */
static void updi_tx_byte(Pio_t *pio, uint32_t m, uint8_t b, uint32_t bit_cyc) {
    uint32_t par = 0;
    for (int i = 0; i < 8; i++) par ^= (b >> i) & 1u;
    uint32_t frame = ((uint32_t)b << 1) | (par << 9) | (3u << 10);
    pio->OER = m;
    for (int i = 0; i < 12; i++) {
        if ((frame >> i) & 1u) pio->SODR = m; else pio->CODR = m;
        delay_cyc(bit_cyc);
    }
    pio->ODR = m;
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
        delay_cyc(bit_cyc + (bit_cyc >> 1));
        uint8_t val = 0;
        for (int i = 0; i < 8; i++) {
            if (pio->PDSR & m) val |= (uint8_t)(1u << i);
            delay_cyc(bit_cyc);
        }
        delay_cyc(bit_cyc);
        out[got++] = val;
        wait_cyc = bit_cyc * 30u;
    }
    return got;
}

static void updi_probe_pin(Pin p, uint32_t mhz, uint32_t baud) {
    Pio_t *pio = pin_pio(p);
    uint32_t m = pin_mask(p);
    PinSave sv = pin_save(p);
    uint32_t bit_cyc = (mhz * 1000000u) / baud;

    pio->PER = m; pio->MDDR = m; pio->PUER = m; pio->PPDDR = m; pio->SODR = m; pio->ODR = m;
    delay_cyc(mhz * 200u);
    int pre = pin_read(p);

    pio->CODR = m; pio->OER = m;
    delay_cyc(mhz);
    pio->ODR = m;
    delay_cyc(mhz * 200u);

    for (int b = 0; b < 2; b++) {
        pio->CODR = m; pio->OER = m;
        osDelay(25);
        pio->SODR = m; pio->ODR = m;
        delay_cyc(mhz * 500u);
    }
    int post_brk = pin_read(p);

    uint8_t sib[16], ldcs[4];
    __asm__ volatile("cpsid i");
    updi_tx_byte(pio, m, 0x55u, bit_cyc);
    updi_tx_byte(pio, m, 0xE5u, bit_cyc);
    int nsib = updi_rx_bytes(pio, m, sib, 16, bit_cyc, mhz * 3000u);
    delay_cyc(bit_cyc * 16u);
    updi_tx_byte(pio, m, 0x55u, bit_cyc);
    updi_tx_byte(pio, m, 0x80u, bit_cyc);
    int nld = updi_rx_bytes(pio, m, ldcs, 2, bit_cyc, mhz * 2000u);
    __asm__ volatile("cpsie i");

    pin_restore(p, sv);

    if (nsib > 0 || nld > 0) {
        cli_printf("UPDI P%c%u@%u %d/%d S%d:", pin_ch(p), (unsigned)pin_bit(p), (unsigned)baud, pre, post_brk, nsib);
        for (int i = 0; i < nsib; i++) cli_printf(" %02x", sib[i]);
        cli_printf(" L%d:", nld);
        for (int i = 0; i < nld; i++) cli_printf(" %02x", ldcs[i]);
        cli_printf("\n");
    } else if (baud == 115200u) {
        cli_printf(" P%c%u %d/%d 0B\n", pin_ch(p), (unsigned)pin_bit(p), pre, post_brk);
    }
    wdt_pet();
    osDelay(2);
}

__attribute__((noinline))
static void do_updi(uint32_t mhz) {
    static const uint32_t ub[3] = {115200u, 57600u, 19200u};
    cli_printf("UPDI (%u):\n", (unsigned)NUM_SAFE_PINS);
    for (unsigned i = 0; i < NUM_SAFE_PINS; i++) {
        for (int b = 0; b < 3; b++) updi_probe_pin(SAFE_PINS[i], mhz, ub[b]);
    }
}

/* ==================== 6. UART0 PASSIVE & ACTIVE PROBE ON PA9/PA10 ==================== */
static void uart_tx_byte(Pio_t *pio, uint32_t m, uint8_t b, uint32_t bit_cyc) {
    uint32_t frame = ((uint32_t)b << 1) | (1u << 9);
    for (int i = 0; i < 10; i++) {
        if ((frame >> i) & 1u) pio->SODR = m; else pio->CODR = m;
        delay_cyc(bit_cyc);
    }
}

__attribute__((noinline))
static void do_uart(uint32_t mhz) {
    static const uint32_t bauds[5] = {9600u, 38400u, 115200u, 460800u, 1000000u};
    cli_printf("UART:\n");
    uint32_t lo9 = 0, lo10 = 0, ed9 = 0, ed10 = 0, prev = PIOA->PDSR;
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
    cli_printf("PA9 e=%u l=%u PA10 e=%u l=%u\n", (unsigned)ed9, (unsigned)lo9, (unsigned)ed10, (unsigned)lo10);

    PinSave sv9 = pin_save(PA(9)), sv10 = pin_save(PA(10));
    for (int dir = 0; dir < 2; dir++) {
        Pin tx = dir ? PA(9) : PA(10), rx = dir ? PA(10) : PA(9);
        uint32_t mtx = pin_mask(tx), mrx = pin_mask(rx);
        PIOA->PER = mtx | mrx; PIOA->MDDR = mtx | mrx; PIOA->PUER = mtx | mrx;
        PIOA->SODR = mtx; PIOA->OER = mtx; PIOA->ODR = mrx;
        for (int bi = 0; bi < 5; bi++) {
            uint32_t bc = (mhz * 1000000u) / bauds[bi], rx_edges = 0, prv = (PIOA->PDSR & mrx);
            __asm__ volatile("cpsid i");
            uart_tx_byte(PIOA, mtx, 0x55u, bc);
            uart_tx_byte(PIOA, mtx, '\r', bc);
            uart_tx_byte(PIOA, mtx, '\n', bc);
            uint32_t t0 = DWT_CYCCNT;
            while ((uint32_t)(DWT_CYCCNT - t0) < mhz * 15000u) {
                uint32_t cur = (PIOA->PDSR & mrx);
                if (cur != prv) { rx_edges++; prv = cur; }
            }
            __asm__ volatile("cpsie i");
            if (rx_edges) {
                cli_printf("UART PA%u->PA%u@%u e=%u\n",
                    (unsigned)pin_bit(tx), (unsigned)pin_bit(rx), (unsigned)bauds[bi], (unsigned)rx_edges);
            }
            wdt_pet();
            osDelay(2);
        }
    }
    pin_restore(PA(9), sv9);
    pin_restore(PA(10), sv10);
}

/* ==================== 7. 12-BIT HARDWARE ADC (SAFE CHANNELS AD0,AD2,AD4,AD5) ==================== */
__attribute__((noinline))
static uint32_t adc_read16(uint32_t ch, uint32_t mhz) {
    uint32_t bit = 1u << ch, sum = 0u;
    ADC_CHDR = 0xFFu;
    ADC_CHER = bit;
    delay_cyc(mhz * 20u);
    for (int s = 0; s < 16; s++) {
        ADC_CR = 2u;
        uint32_t t0 = DWT_CYCCNT;
        while (!(ADC_ISR & bit) && (uint32_t)(DWT_CYCCNT - t0) < mhz * 200u) {}
        sum += (ADC_CDR(ch) & 0x0FFFu);
    }
    ADC_CHDR = bit;
    return sum >> 4;
}

__attribute__((noinline))
static void do_adc(uint32_t mhz, uint32_t reps) {
    if (reps < 1u) reps = 1u;
    if (reps > 40u) reps = 40u;
    PMC_PCER0 = (1u << 29);
    delay_cyc(mhz * 10u);
    uint32_t orig_chsr = ADC_CHSR;
    ADC_MR = (11u << 8) | (8u << 16) | (3u << 24);

    /* Safe channels: AD0(PA17), AD2(PA19), AD4(PB0), AD5(PB1) — NEVER touch AD1(PA18)/AD3(PA20)! */
    static const uint8_t chs[4] = {0, 2, 4, 5};
    static const char *const NAMES[4] = {"PA17", "PA19", "PB0", "PB1"};
    cli_printf("ADC:\n");
    for (uint32_t r = 0; r < reps; r++) {
        cli_printf(" [%02u]", (unsigned)r);
        for (int c = 0; c < 4; c++) {
            uint32_t avg = adc_read16(chs[c], mhz);
            cli_printf(" %s=%u(%umV)", NAMES[c], (unsigned)avg, (unsigned)((avg * 3300u) / 4095u));
        }
        cli_printf("\n");
        wdt_pet();
        if (reps > 1u) osDelay(150);
    }
    if (orig_chsr) ADC_CHER = orig_chsr;
}

/* ==================== 8. FAST DWT-TIMED SPI HELPERS (SPI3 & SPI1) ==================== */
__attribute__((noinline))
static void sw_spi_xfer(Pin cs, Pin sck, Pin mosi, Pin miso, const uint8_t *tx, uint8_t *rx, int len, int mode, uint32_t hcyc) {
    Pio_t *pcs = pin_pio(cs), *pk = pin_pio(sck), *po = pin_pio(mosi);
    uint32_t mcs = pin_mask(cs), mk = pin_mask(sck), mo = pin_mask(mosi);
    int cpol = (mode >> 1) & 1, cpha = mode & 1;
    pcs->CODR = mcs;
    delay_cyc(hcyc * 2u);
    for (int k = 0; k < len; k++) {
        uint8_t t = tx ? tx[k] : 0xFFu, r = 0u;
        for (int i = 7; i >= 0; i--) {
            if (cpha) { if (cpol) pk->CODR = mk; else pk->SODR = mk; }
            if ((t >> i) & 1u) po->SODR = mo; else po->CODR = mo;
            delay_cyc(hcyc);
            if (cpol ^ cpha) pk->CODR = mk; else pk->SODR = mk;
            delay_cyc(hcyc);
            if (pin_read(miso)) r |= (uint8_t)(1u << i);
            if (!cpha) { if (cpol) pk->SODR = mk; else pk->CODR = mk; }
        }
        if (rx) rx[k] = r;
    }
    delay_cyc(hcyc * 2u);
    pcs->SODR = mcs;
    delay_cyc(hcyc * 2u);
}

/* ==================== 9. MPU-6500 400 kHz AUXILIARY I2C MASTER SCAN (AUX_CL/AUX_DA) ==================== */
__attribute__((noinline))
static uint8_t mpu_rw(uint8_t reg, uint8_t val, uint32_t hc) {
    uint8_t tx[2] = {reg, val}, rx[2];
    sw_spi_xfer(PB(14), PB(13), PA(3), PA(4), tx, rx, 2, 3, hc);
    return rx[1];
}
static inline uint8_t mpu_r(uint8_t reg, uint32_t hc) { return mpu_rw((uint8_t)(0x80u | reg), 0u, hc); }
static inline void mpu_w(uint8_t reg, uint8_t val, uint32_t hc) { (void)mpu_rw((uint8_t)(reg & 0x7Fu), val, hc); }

__attribute__((noinline))
static void do_mpu_aux(uint32_t mhz) {
    Pin cs = PB(14), sck = PB(13), mosi = PA(3), miso = PA(4);
    PinSave sv_cs = pin_save(cs), sv_k = pin_save(sck), sv_o = pin_save(mosi), sv_i = pin_save(miso);
    uint32_t hc = mhz / 4u;
    pin_cfg_out(cs, 1); pin_cfg_out(sck, 1); pin_cfg_out(mosi, 1);
    pin_pio(miso)->ODR = pin_mask(miso); pin_pio(miso)->PER = pin_mask(miso);

    uint8_t who = mpu_r(0x75u, hc), pwr1 = mpu_r(0x6Bu, hc), uctrl = mpu_r(0x6Au, hc);
    uint8_t intpin = mpu_r(0x37u, hc), mctrl = mpu_r(0x24u, hc);
    cli_printf("MPU WHO=%02x P=%02x U=%02x I=%02x M=%02x\n", who, pwr1, uctrl, intpin, mctrl);

    if (who == 0x70u) {
        mpu_w(0x6Bu, 0x01u, hc); osDelay(5);
        mpu_w(0x37u, (uint8_t)(intpin & ~0x02u), hc);
        mpu_w(0x6Au, (uint8_t)(uctrl | 0x20u), hc);
        mpu_w(0x24u, 0x4Du, hc);
        mpu_w(0x23u, 0x00u, hc); osDelay(2);

        int hits = 0, timeouts = 0, nacks = 0;
        for (uint8_t addr = 0x03u; addr <= 0x77u; addr++) {
            (void)mpu_r(0x36u, hc);
            mpu_w(0x31u, (uint8_t)(0x80u | addr), hc);
            mpu_w(0x32u, 0x00u, hc);
            mpu_w(0x34u, 0x80u, hc);
            uint8_t st = 0;
            for (int t = 0; t < 40; t++) {
                delay_cyc(mhz * 100u);
                st = mpu_r(0x36u, hc);
                if (st & 0x50u) break;
            }
            if (!(st & 0x50u)) timeouts++;
            else if (st & 0x10u) nacks++;
            else {
                cli_printf("MPU ACK %02x st=%02x r0=%02x\n", addr, st, mpu_r(0x35u, hc));
                hits++;
            }
            if ((addr & 0x0Fu) == 0u) { wdt_pet(); osDelay(1); }
        }
        cli_printf("MPU h=%d n=%d t=%d\n", hits, nacks, timeouts);
        mpu_w(0x24u, mctrl, hc); mpu_w(0x37u, intpin, hc);
        mpu_w(0x6Au, uctrl, hc); mpu_w(0x6Bu, pwr1, hc);
    }
    pin_restore(cs, sv_cs); pin_restore(sck, sv_k); pin_restore(mosi, sv_o); pin_restore(miso, sv_i);
}

/* ==================== 10. SPI1 EXTERNAL 8-PIN FLASH & CIRQUE 1CA037 FULL DUMP ==================== */
__attribute__((noinline))
static void spi1_xfer(const uint8_t *tx, uint8_t *rx, int len, int mode, uint32_t hc) {
    sw_spi_xfer(PA(28), PA(27), PB(3), PB(2), tx, rx, len, mode, hc);
}

__attribute__((noinline))
static void do_spi1_probe(uint32_t mhz, int mode) {
    Pin cs = PA(28), mux = PA(29), sck = PA(27), mosi = PB(3), miso = PB(2);
    PinSave sv_cs = pin_save(cs), sv_mx = pin_save(mux), sv_k = pin_save(sck), sv_o = pin_save(mosi), sv_i = pin_save(miso);
    uint32_t hc = mhz / 2u;

    pin_cfg_out(cs, 1); pin_cfg_out(mux, 0); pin_cfg_out(mosi, 1);
    pin_pio(miso)->ODR = pin_mask(miso); pin_pio(miso)->PER = pin_mask(miso);
    pin_cfg_out(sck, mode ? 1 : 0);

    for (int mv = 0; mv <= 1; mv++) {
        if (mv) pin_pio(mux)->SODR = pin_mask(mux); else pin_pio(mux)->CODR = pin_mask(mux);
        delay_cyc(mhz * 20u);
        if (mode == 0) {
            uint8_t tx_id[4] = {0x9Fu, 0, 0, 0}, rx_id[4], tx_sr[2] = {0x05u, 0}, rx_sr[2];
            spi1_xfer(tx_id, rx_id, 4, 0, hc);
            spi1_xfer(tx_sr, rx_sr, 2, 0, hc);
            cli_printf("SPI1 PA29=%d JEDEC=%02x %02x %02x SR=%02x\n", mv, rx_id[1], rx_id[2], rx_id[3], rx_sr[1]);
            if (rx_id[1] != 0x00u && rx_id[1] != 0xFFu) {
                for (uint32_t sec = 0; sec < 256u; sec++) {
                    uint32_t addr = sec * 4096u;
                    uint8_t txr[20], rxr[20];
                    memset(txr, 0, sizeof(txr));
                    txr[0] = 0x03u; txr[1] = (uint8_t)(addr >> 16); txr[2] = (uint8_t)(addr >> 8);
                    spi1_xfer(txr, rxr, 20, 0, hc);
                    int nonff = 0;
                    for (int k = 4; k < 20; k++) if (rxr[k] != 0xFFu) nonff = 1;
                    if (nonff) {
                        cli_printf(" @%06x:", (unsigned)addr);
                        for (int k = 4; k < 20; k += 4)
                            cli_printf(" %02x%02x%02x%02x", rxr[k], rxr[k+1], rxr[k+2], rxr[k+3]);
                        cli_printf("\n");
                    }
                    if ((sec & 15u) == 15u) { wdt_pet(); osDelay(2); }
                }
            }
        } else {
            uint8_t t0[3] = {0x00u, 0xFBu, 0xFBu}, r0[3], t2[3] = {0x04u, 0xFBu, 0xFBu}, r2[3];
            spi1_xfer(t0, r0, 3, 2, hc);
            spi1_xfer(t2, r2, 3, 2, hc);
            cli_printf("CIRQUE PA29=%d r0=%02x,%02x r2=%02x,%02x\n", mv, r0[1], r0[2], r2[1], r2[2]);
            if (r2[2] == 0xC4u || r0[2] == 0x20u || r2[1] == 0xC4u) {
                for (uint8_t row = 0; row < 0x80u; row += 16u) {
                    cli_printf(" %02x:", row);
                    for (uint8_t j = 0; j < 16u; j++) {
                        uint8_t reg = (uint8_t)(row + j);
                        if (reg == 0x51u) { cli_printf(" --"); continue; }
                        uint8_t tx[3] = {(uint8_t)(reg << 1), 0xFBu, 0xFBu}, rx[3];
                        spi1_xfer(tx, rx, 3, 2, hc);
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

/* Called from 0x41530a whenever ANY nRF52832 packet enters radio_rx_cb (r5=buf, r7=len) */
void rf_rx_tap_c(const uint8_t *buf, uint32_t len) {
    uint32_t n = (len > 64u) ? 64u : len;
    for (uint32_t i = 0; i < n; i++) RF_MBOX_DATA[i] = buf[i];
    RF_MBOX_LEN = n;
    RF_MBOX_CNT = RF_MBOX_CNT + 1u;
    if (RF_QUIET_FLAG != MAGIC_QUIET &&
        (RF_TRACE_FLAG == 0x55AA1234u || (n >= 2u && buf[0] == 0xCAu && buf[1] == 0xFEu))) {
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

/* Guard Valve's 40-slot vrc_queue (0x20019d64) against overflow assert (0x41e738 -> 3s WDT reset)
 * during blocking 11.6s LWU --target=nrf52 updates when a >=95% full battery oscillates charge
 * termination (~11.5 Hz). Hooked at 0x00417d06 (sole caller of 0x438b12 vrc_post_type8). */
__attribute__((section(".text.rfpace"), used))
void bm_vrc_post_guarded(void *msg) {
    if (VRC_QUEUE_CNT >= 8u) return;
    ((void (*)(void *))0x00438b13u)(msg);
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
__attribute__((noinline))
static uint32_t mbox_snapshot(uint8_t out[64], uint32_t *out_cnt) {
    uint32_t n = 0u, c1 = 0u;
    for (int tries = 0; tries < 4; tries++) {
        c1 = RF_MBOX_CNT;
        __asm__ volatile("" ::: "memory");
        n = RF_MBOX_LEN;
        if (n > 64u) n = 64u;
        for (uint32_t i = 0u; i < n; i++) out[i] = RF_MBOX_DATA[i];
        __asm__ volatile("" ::: "memory");
        if (c1 == RF_MBOX_CNT) break;
    }
    for (uint32_t i = n; i < 64u; i++) out[i] = 0u;
    if (out_cnt) *out_cnt = c1;
    return n;
}

static int rf_find_cafe(const uint8_t *buf, uint32_t len, uint8_t sub,
                        uint8_t a1, uint8_t a2, uint8_t *out48) {
    if (len < 8u) return 0;
    int check_a1 = (sub == 12u || sub == 20u);
    int check_a2 = (check_a1 && a1 < 0x80u);
    for (uint32_t i = 0u; i + 48u <= 64u && i + 6u <= len; i++) {
        if (buf[i] == 0xCAu && buf[i + 1u] == 0xFEu) {
            if (sub != 0x0Fu && buf[i + 2u] != sub) continue;
            if (check_a1 && buf[i + 3u] != a1) continue;
            if (check_a2 && buf[i + 4u] != a2) continue;
            if (out48) memcpy(out48, buf + i, 48u);
            return 1;
        }
    }
    return 0;
}

/* Send 0x7A {sub,a1,a2} (or raw 0x63) and wait dynamically for RF_MBOX_CNT != mc0
 * by polling 0x57 with osDelay(1) + wdt_pet() up to a 28 ms ceiling.
 */
__attribute__((noinline))
static int rf_xfer_wait(uint8_t sub, uint8_t a1, uint8_t a2, uint8_t *out48, RfXferRes *res) {
    uint32_t mc0 = RF_MBOX_CNT;
    uint32_t last_cnt = mc0;
    int r0, r1 = 0, r2 = 0;
    if (sub == 0x63u) {
        r0 = radio_send(0x63u, 0, 0);
    } else {
        uint8_t p[3] = { sub, a1, a2 };
        r0 = radio_send(0x7Au, p, 3u);
    }

    int matched = 0;
    uint8_t *snap = SHELL_SCRATCH->rf_snap;
    uint32_t sn = 0u;
    uint32_t polls = 0u;
    uint32_t first_poll = (sub == 13u) ? 14u : 2u;

    for (uint32_t elapsed = 1u; elapsed <= 28u; elapsed++) {
        wdt_pet();
        osDelay(1);
        uint32_t cur = RF_MBOX_CNT;
        if (cur != last_cnt) {
            sn = mbox_snapshot(snap, &cur);
            last_cnt = cur;
            if (sub == 0x63u || rf_find_cafe(snap, sn, sub, a1, a2, out48)) {
                matched = 1;
                break;
            }
        }
        if (elapsed >= first_poll && elapsed < 28u && (elapsed & 1u) == 0u) {
            int rp = radio_send(0x57u, 0, 0);
            if (polls == 0u) r1 = rp; else r2 = rp;
            polls++;
        }
    }
    wdt_pet();

    if (res) {
        if (!matched) sn = mbox_snapshot(snap, &last_cnt);
        res->r[0] = r0; res->r[1] = r1; res->r[2] = r2;
        res->mc0 = mc0; res->mc1 = last_cnt; res->len = sn;
        memcpy(res->data, snap, sn);
    }
    return matched;
}

__attribute__((noinline))
static void do_rf_raw(uint32_t mhz, uint8_t sub, uint8_t a1, uint8_t a2) {
    (void)mhz;
    RF_QUIET_FLAG = 0u;
    volatile uint32_t *rstats = (volatile uint32_t *)0x20016f98u;
    if (sub == 0xFEu) {
        RF_TRACE_FLAG = 0x55AA1234u;
        int r0 = radio_send(0x59u, 0, 0); wdt_pet(); osDelay(30);
        (void)radio_send(0x57u, 0, 0); wdt_pet(); osDelay(20);
        int r1 = radio_send(0x5Au, (const void *)0x00458000u, 48u); wdt_pet(); osDelay(140);
        (void)radio_send(0x57u, 0, 0); wdt_pet(); osDelay(20);
        int r2 = radio_send(0x5Au, (const void *)0x00458030u, 48u); wdt_pet(); osDelay(30);
        (void)radio_send(0x57u, 0, 0); wdt_pet(); osDelay(20);
        cli_printf("RFT %d %d %d tx=%u rx=%u\n", r0, r1, r2, (unsigned)rstats[0], (unsigned)rstats[1]);
        RF_TRACE_FLAG = 0u;
        wdt_pet();
        return;
    }
    if (sub == 0xFDu) {
        RF_TRACE_FLAG = a1 ? 0x55AA1234u : 0u;
        cli_printf("RF_TRACE=%u\n", (unsigned)a1);
        return;
    }
    if (sub == 12u && a1 == 0u && a2 != (uint8_t)'S') {
        ATTINY_PRIMED = 0u;
    }
    uint32_t tx0 = rstats[0], rx0 = rstats[1];
    RfXferRes *xr = &SHELL_SCRATCH->rf_res;
    (void)rf_xfer_wait(sub, a1, a2, 0, xr);

    cli_printf("RF_SEND sub=%02x a1=%u a2=%u ret=%d/%d/%d tx=%u->%u rx=%u->%u mbox=%u->%u len=%u\n",
        sub, a1, a2, xr->r[0], xr->r[1], xr->r[2],
        (unsigned)tx0, (unsigned)rstats[0], (unsigned)rx0, (unsigned)rstats[1],
        (unsigned)xr->mc0, (unsigned)xr->mc1, (unsigned)xr->len);
    usb_tx_wait_ready();
    uint32_t n = xr->len;
    if (n > 64u) n = 64u;
    cli_printf("RF rx[0..31]:");
    for (uint32_t i = 0; i < 32u; i++) {
        if (i == 16u) usb_tx_wait_ready();
        cli_printf(" %02x", i < n ? xr->data[i] : 0u);
    }
    usb_tx_wait_ready();
    cli_printf("\nRF rx[32..63]:");
    for (uint32_t i = 32u; i < 64u; i++) {
        if (i == 48u) usb_tx_wait_ready();
        cli_printf(" %02x", i < n ? xr->data[i] : 0u);
    }
    cli_printf("\n");
    usb_tx_wait_ready();
    wdt_pet();
}

__attribute__((noinline))
static void do_hall(uint32_t mhz) {
    Pin pb1 = PB(1);
    PinSave sv = pin_save(pb1);
    PMC_PCER0 = (1u << 29);
    ADC_MR = (11u << 8) | (8u << 16) | (3u << 24);
    pin_cfg_out(pb1, 0);
    for (int en = 0; en <= 1; en++) {
        if (en) PIOB->SODR = (1u << 1); else PIOB->CODR = (1u << 1);
        osDelay(5);
        uint32_t avg = adc_read16(4u, mhz);
        cli_printf("HALL PB1=%d -> PB0(AD4)=%u (%u mV)\n", en, (unsigned)avg, (unsigned)((avg * 3300u) / 4095u));
    }
    pin_restore(pb1, sv);
}

/* ==================== 12. MEMORY PEEK (SAFE READ-ONLY 32-BIT) ==================== */
__attribute__((noinline))
static void do_peek(int argc, char **argv) {
    uint32_t addr = 0u, words = 4u;
    int ok = (argc >= 3 && parse_u32_strict(argv[2], &addr) &&
              (argc < 4 || parse_u32_strict(argv[3], &words)) &&
              (addr & 3u) == 0u && words >= 1u && words <= 32u);
    if (ok) {
        uint32_t bytes = words * 4u;
        uint32_t end = addr + bytes - 1u;
        ok = (end >= addr) &&
             ((addr >= 0x20000000u && end <= 0x20027FFFu) ||
              (addr >= 0x00400000u && end <= 0x0047FFFFu) ||
              (addr >= 0x400E0000u && end <= 0x400E18FFu));
    }
    if (!ok) {
        cli_printf("ERR_ADDR\n");
        wdt_pet();
        osDelay(1);
        return;
    }
    for (uint32_t i = 0; i < words; i++) {
        if ((i & 3u) == 0u) cli_printf("%08x:", (unsigned)(addr + i * 4u));
        cli_printf(" %08x", (unsigned)(*(volatile uint32_t *)(addr + i * 4u)));
        if ((i & 3u) == 3u || i + 1u == words) {
            cli_printf("\n");
            usb_tx_wait_ready();
            wdt_pet();
            osDelay(1);
        }
    }
}

/* ==================== 13. COMPACT SINGLE-CHUNK FINGER & PAD SCAN (audio g / audio f) ==================== */
__attribute__((noinline))
static uint8_t crc8_buf(uint8_t crc, const uint8_t *buf, uint32_t len) {
    for (uint32_t j = 0u; j < len; j++) {
        crc ^= buf[j];
        for (int i = 0; i < 8; i++) {
            crc = (crc & 0x80u) ? (uint8_t)((crc << 1) ^ 0x07u) : (uint8_t)(crc << 1);
        }
    }
    return crc;
}

__attribute__((noinline))
static char *append_hex(char *dst, const uint8_t *buf, uint32_t len) {
    static const char HEX[] = "0123456789abcdef";
    for (uint32_t i = 0u; i < len; i++) {
        uint8_t b = buf[i];
        *dst++ = HEX[b >> 4];
        *dst++ = HEX[b & 0x0Fu];
    }
    return dst;
}

static int attiny_scan_s(uint8_t *out_seq, uint8_t out_ch[32]) {
    uint8_t *rep48 = SHELL_SCRATCH->rf_rep48;
    for (int tries = 0; tries < 2; tries++) {
        if (ATTINY_PRIMED != MAGIC_PRIMED) {
            if (!rf_xfer_wait(12u, 0u, (uint8_t)'S', rep48, 0) || rep48[5] != 0xAAu) {
                ATTINY_PRIMED = 0u;
                return 0;
            }
            ATTINY_PRIMED = MAGIC_PRIMED;
        }
        if (rf_xfer_wait(13u, 1u, 0u, rep48, 0) &&
            rep48[5] == 37u && rep48[8] == 0xAAu && rep48[9] == 0x55u && rep48[11] == 16u) {
            const uint8_t *f = rep48 + 8;
            uint8_t x = 0u;
            for (uint32_t i = 0u; i < 36u; i++) x ^= f[i];
            if (x == f[36]) {
                *out_seq = f[2];
                memcpy(out_ch, f + 4, 32u);
                return 1;
            }
        }
        ATTINY_PRIMED = 0u;
    }
    return 0;
}

/* Tear-free double-read of 64 int16 Cirque cells at 0x2001AEF4 (up to 4 retries with osDelay(1)) */
static int read_cirque_tearfree(uint8_t pad_q[64]) {
    volatile const uint32_t *src = (volatile const uint32_t *)0x2001AEF4u;
    ShellScratch *sc = SHELL_SCRATCH;
    int ok = 0;
    for (int attempt = 0; attempt < 5; attempt++) {
        for (int i = 0; i < 32; i++) sc->cirque_a.w[i] = src[i];
        __asm__ volatile("" ::: "memory");
        for (int i = 0; i < 32; i++) sc->cirque_b[i] = src[i];
        ok = 1;
        for (int i = 0; i < 32; i++) {
            if (sc->cirque_a.w[i] != sc->cirque_b[i]) { ok = 0; break; }
        }
        if (ok) break;
        if (attempt < 4) { wdt_pet(); osDelay(1); }
    }
    if (!ok) return 0;
    for (int i = 0; i < 64; i++) {
        int32_t q = (int32_t)sc->cirque_a.s[i] / 4;
        if (q < -128) q = -128; else if (q > 127) q = 127;
        pad_q[i] = (uint8_t)(int8_t)q;
    }
    return 1;
}

/* Compact single-chunk commands: mode 0='g' (fingers), 1='f' (fingers+pad), 2='p' (pad only) */
__attribute__((noinline))
static void do_compact_scan(int mode) {
    ShellScratch *sc = SHELL_SCRATCH;
    int with_fingers = (mode != 2);
    int with_pad = (mode != 0);
    uint8_t hdr[2];
    hdr[0] = (mode == 0) ? (uint8_t)'G' : ((mode == 1) ? (uint8_t)'F' : (uint8_t)'P');
    int ok = 1;
    if (with_fingers) {
        RF_QUIET_FLAG = MAGIC_QUIET;
        ok = attiny_scan_s(&hdr[1], sc->ch);
    }
    if (ok && with_pad) {
        ok = read_cirque_tearfree(sc->pad_q);
    }
    char *p = sc->line_buf;
    *p++ = (char)hdr[0];
    *p++ = ' ';
    if (!ok) {
        *p++ = 'E'; *p++ = 'R'; *p++ = 'R';
    } else {
        uint8_t crc = crc8_buf(0u, hdr, with_fingers ? 2u : 1u);
        if (with_fingers) {
            crc = crc8_buf(crc, sc->ch, 32u);
            p = append_hex(p, &hdr[1], 1u);
            *p++ = ' ';
            p = append_hex(p, sc->ch, 32u);
        }
        if (with_pad) {
            crc = crc8_buf(crc, sc->pad_q, 64u);
            if (with_fingers) *p++ = ' ';
            p = append_hex(p, sc->pad_q, 64u);
        }
        *p++ = ' ';
        p = append_hex(p, &crc, 1u);
    }
    *p++ = '\r';
    *p++ = '\n';
    usb_tx_paced(sc->line_buf, (uint32_t)(p - sc->line_buf));
    if (with_fingers) RF_QUIET_FLAG = 0u;
    wdt_pet();
}

/* ==================== ENTRY POINT @ 0x00440680 ==================== */
__attribute__((section(".text.entry"), used))
void cmd_capscan(int argc, char **argv) {
    usb_rx_realign();
    (void)latch_rstc_sr();
    uint32_t mhz = dwt_init_and_cal_mhz();
    wdt_pet();
    if (argc < 2) {
        cli_printf("CAPSCAN v1 (%uMHz): audio <info|edges [ms]|extpu|i2c|updi|uart|adc [n]|mpu|flash|cirque|rf <op> [arg]|peek <addr> [n]|f|g|p>\n", (unsigned)mhz);
        usb_rx_realign();
        return;
    }
    const char *sub = argv[1];
    if (fw_strcmp(sub, "f") == 0) do_compact_scan(1);
    else if (fw_strcmp(sub, "g") == 0) do_compact_scan(0);
    else if (fw_strcmp(sub, "p") == 0) do_compact_scan(2);
    else if (fw_strcmp(sub, "info") == 0) do_info(mhz);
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
    else if (fw_strcmp(sub, "peek") == 0) do_peek(argc, argv);
    else cli_printf("Unknown capscan cmd: %s\n", sub);
    usb_rx_realign();
}
