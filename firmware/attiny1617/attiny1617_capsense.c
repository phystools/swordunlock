/* Open-Source ATtiny1617 16-Channel Differential CVD & Mutual-Cap Finger-Tracking Firmware
 * Target:  Atmel/Microchip ATtiny1617 (24-VQFN, avrxmega3) on Pimax Sword SWORD_MB_R_DVT2
 * Entry:   0x0800 (word 0x0400, right after hardware-protected BOOTEND=8 STK500v1 bootloader)
 * Clock:   20 MHz / 2 = 10 MHz (matching factory bootloader CLKCTRL.MCLKCTRLB = 0x01)
 * UART:    USART0 Alternate (PA1=TXD -> nRF52 P0.24, PA2=RXD <- nRF52 P0.23), 38,400 bps 8N1
 * BootPin: PB3 (nRF52 P0.08): holding LOW > 50 ms OR sending 0x42 0xEE 0x55 triggers RSTCTRL.SWRR=1!
 *
 * Commands (polled, zero unsolicited TX):
 *   '?' (0x3F)                   -> "CAP1617v1\n" (10 bytes)
 *   'S' (0x53)                   -> 37-byte framed 16-ch Differential Self-Cap CVD scan:
 *                                   [AA 55 seq 16 ch0_lo ch0_hi ... ch15_lo ch15_hi xor_crc]
 *   'M' (0x4D) <tx_ch 0..14>     -> 35-byte framed Mutual-Cap row scan across RX 0..14:
 *                                   [AA 56 tx_ch 15 rx0_lo rx0_hi ... rx14_lo rx14_hi xor_crc]
 *   'D' (0x44) <ch 0..14>        -> 14-byte single-channel raw diagnostic (vA, vB, vDC, PA/PB/PC.IN)
 *   'C' (0x43) <N> <ctrlc> <sc> <grd> -> Live ADC tuning (replies [AA 58 N ctrlc sc grd])
 *   'B' (0x42) 0xEE 0x55         -> Software reset (RSTCTRL.SWRR = 1) back to factory STK500v1 bootloader!
 */
#include <stdint.h>

/* Memory-mapped ATtiny1617 peripheral registers (verified directly from datasheet & live silicon dump 0x0000..0x15FF) */
#define REG8(addr)  (*(volatile uint8_t *)(addr))
#define REG16(addr) (*(volatile uint16_t *)(addr))

#define CPU_CCP         REG8(0x0034u)
#define RSTCTRL_RSTFR   REG8(0x0040u)
#define RSTCTRL_SWRR    REG8(0x0041u)
#define CLKCTRL_MCLKCTRLB REG8(0x0061u)
#define PORTMUX_CTRLB   REG8(0x0201u)

/* PORTA=0x0400, PORTB=0x0420, PORTC=0x0440 (stride 0x20) */
#define PORT_BASE(p)        (0x0400u + ((uint16_t)(p) << 5))
#define PORT_DIR(p)         REG8(PORT_BASE(p) + 0x00u)
#define PORT_DIRSET(p)      REG8(PORT_BASE(p) + 0x01u)
#define PORT_DIRCLR(p)      REG8(PORT_BASE(p) + 0x02u)
#define PORT_OUT(p)         REG8(PORT_BASE(p) + 0x04u)
#define PORT_OUTSET(p)      REG8(PORT_BASE(p) + 0x05u)
#define PORT_OUTCLR(p)      REG8(PORT_BASE(p) + 0x06u)
#define PORT_IN(p)          REG8(PORT_BASE(p) + 0x08u)
#define PORT_PINCTRL(p, b)  REG8(PORT_BASE(p) + 0x10u + (b))

/* ADC0=0x0600, ADC1=0x0640 (stride 0x40) */
#define ADC_BASE(idx)       (0x0600u + ((uint16_t)(idx) << 6))
#define ADC_CTRLA(idx)      REG8(ADC_BASE(idx) + 0x00u)
#define ADC_CTRLB(idx)      REG8(ADC_BASE(idx) + 0x01u)
#define ADC_CTRLC(idx)      REG8(ADC_BASE(idx) + 0x02u)
#define ADC_CTRLD(idx)      REG8(ADC_BASE(idx) + 0x03u)
#define ADC_SAMPCTRL(idx)   REG8(ADC_BASE(idx) + 0x05u)
#define ADC_MUXPOS(idx)     REG8(ADC_BASE(idx) + 0x06u)
#define ADC_COMMAND(idx)    REG8(ADC_BASE(idx) + 0x08u)
#define ADC_INTFLAGS(idx)   REG8(ADC_BASE(idx) + 0x0Bu)
#define ADC_RESL(idx)       REG8(ADC_BASE(idx) + 0x10u)
#define ADC_RESH(idx)       REG8(ADC_BASE(idx) + 0x11u)
#define ADC_CALIB(idx)      REG8(ADC_BASE(idx) + 0x16u)

/* USART0 = 0x0800 */
#define USART0_RXDATAL  REG8(0x0800u)
#define USART0_TXDATAL  REG8(0x0802u)
#define USART0_STATUS   REG8(0x0804u)
#define USART0_CTRLB    REG8(0x0806u)
#define USART0_CTRLC    REG8(0x0807u)
#define USART0_BAUDL    REG8(0x0808u)
#define USART0_BAUDH    REG8(0x0809u)

/* Channel descriptors: port (0=A,1=B,2=C), bit (0..7), adc (0=ADC0, 1=ADC1), ain (MUXPOS) */
typedef struct {
    uint8_t port;
    uint8_t bit;
    uint8_t adc;
    uint8_t ain;
} CapCh;

/* All 15 hardware ADC/PTC electrode pins on ATtiny1617 24-VQFN (never touching PA0/PA1/PA2/PB3!) */
static const CapCh CHANNELS[15] = {
    /* 0..4: PORTA (PA3..PA7) -> ADC0 AIN3..AIN7 */
    {0, 3, 0, 3},
    {0, 4, 0, 4},
    {0, 5, 0, 5},
    {0, 6, 0, 6},
    {0, 7, 0, 7},
    /* 5..8: PORTB (PB5, PB4, PB1, PB0) -> ADC0 AIN8..AIN11 */
    {1, 5, 0, 8},
    {1, 4, 0, 9},
    {1, 1, 0, 10},
    {1, 0, 0, 11},
    /* 9..14: PORTC (PC0..PC5) -> ADC1 AIN6..AIN11 */
    {2, 0, 1, 6},
    {2, 1, 1, 7},
    {2, 2, 1, 8},
    {2, 3, 1, 9},
    {2, 4, 1, 10},
    {2, 5, 1, 11},
};

/* Runtime-tunable parameters (stored in SRAM, initialized in main) */
static uint8_t cfg_nsamp;     /* default 8 (1..32) */
static uint8_t cfg_ctrlc;     /* default 0x12: SAMPCAP=0 (10pF), REFSEL=VDD(1<<4), PRESC=DIV8(2) -> 1.25 MHz */
static uint8_t cfg_sampctrl;  /* default 2 (4 ADC clocks = 3.2 us charge share) */
static uint8_t cfg_guard;     /* 0 = ground inactive channels (default), 1 = float inactive channels */
static uint8_t frame_seq;

static void ccp_write(volatile uint8_t *reg, uint8_t val) {
    __asm__ volatile(
        "out 0x34, %0\n\t"
        "st  %a1, %2\n\t"
        :
        : "r"((uint8_t)0xD8u), "e"(reg), "r"(val)
        : "memory"
    );
}

static void soft_reset(void) {
    ccp_write(&RSTCTRL_SWRR, 0x01u);
    while (1) {}
}

static void delay_short(uint8_t n) {
    while (n--) {
        __asm__ volatile("nop\n\tnop\n\tnop\n\tnop\n\t" ::: "memory");
    }
}

static void uart_putc(uint8_t c) {
    while (!(USART0_STATUS & 0x20u)) {} /* wait DREIF */
    USART0_TXDATAL = c;
}

static uint8_t uart_getc_timeout(uint16_t loops, uint8_t *ok) {
    while (loops--) {
        if (USART0_STATUS & 0x80u) {
            *ok = 1u;
            return USART0_RXDATAL;
        }
    }
    *ok = 0u;
    return 0u;
}

static void adc_init_both(void) {
    for (uint8_t a = 0; a < 2u; a++) {
        ADC_CTRLA(a) = 0x00u; /* disable during config */
        ADC_CTRLB(a) = 0x00u; /* 1 sample per conversion */
        ADC_CTRLC(a) = cfg_ctrlc;
        ADC_CTRLD(a) = 0x00u; /* INITDLY=0, SAMPDLY=0 */
        ADC_SAMPCTRL(a) = cfg_sampctrl;
        ADC_CALIB(a) = 0x01u; /* 25% duty cycle */
        ADC_CTRLA(a) = 0x01u; /* ENABLE=1, 10-bit */
    }
}

static uint16_t adc_convert(uint8_t adc_idx, uint8_t mux) {
    ADC_MUXPOS(adc_idx) = mux;
    ADC_INTFLAGS(adc_idx) = 0x01u; /* clear RESRDY */
    ADC_COMMAND(adc_idx) = 0x01u;  /* STCONV */
    while (!(ADC_INTFLAGS(adc_idx) & 0x01u)) {}
    uint8_t lo = ADC_RESL(adc_idx);
    uint8_t hi = ADC_RESH(adc_idx);
    return (uint16_t)lo | ((uint16_t)hi << 8);
}

/* Set all 15 ADC electrode pins + PB2 to either grounded guard (cfg_guard==0) or floating input (cfg_guard==1) */
static void electrodes_idle(void) {
    for (uint8_t i = 0; i < 15u; i++) {
        uint8_t p = CHANNELS[i].port;
        uint8_t b = CHANNELS[i].bit;
        uint8_t m = (uint8_t)(1u << b);
        PORT_PINCTRL(p, b) = 0x04u; /* ISC = INPUT_DISABLE, pull-up OFF */
        if (cfg_guard == 0u) {
            PORT_OUTCLR(p) = m;
            PORT_DIRSET(p) = m;
        } else {
            PORT_DIRCLR(p) = m;
        }
    }
    /* PB2 (channel 15 digital RC pin) */
    PORT_PINCTRL(1u, 2u) = 0x00u;
    if (cfg_guard == 0u) {
        PORT_OUTCLR(1u) = (1u << 2u);
        PORT_DIRSET(1u) = (1u << 2u);
    } else {
        PORT_DIRCLR(1u) = (1u << 2u);
    }
}

static uint16_t div16_8(uint16_t num, uint8_t den) {
    uint16_t q = 0u;
    while (num >= den) {
        num -= den;
        q++;
    }
    return q;
}

/* Differential Self-Capacitance CVD measurement on channel idx (0..14)
 * Returns sum of cfg_nsamp * (1023 + vB - vA); also optionally outputs average vA and vB.
 * Uses a dedicated non-UART helper pin (PA4 for all ch!=1, PA5 for ch==1) driven HIGH = exact VDD
 * to pre-charge internal C_hold, so USART0 TX on PA1 can run 100% in parallel with zero coupling!
 */
static uint16_t measure_self_cvd(uint8_t idx, uint16_t *out_va, uint16_t *out_vb) {
    uint8_t p = CHANNELS[idx].port;
    uint8_t b = CHANNELS[idx].bit;
    uint8_t a = CHANNELS[idx].adc;
    uint8_t ain = CHANNELS[idx].ain;
    uint8_t m = (uint8_t)(1u << b);

    /* Helper pin for exact VDD pre-charge of ADC C_hold:
     *   - For ADC0: use PA4 (AIN4) unless measuring idx==1 (PA4), in which case use PA5 (AIN5)
     *   - For ADC1 (PC0..PC5, idx 9..14): use PA4 (ADC1 AIN0)
     */
    uint8_t h_bit = (idx == 1u) ? 5u : 4u;
    uint8_t h_mask = (uint8_t)(1u << h_bit);
    uint8_t pre_hi_ain = (a == 1u) ? 0u : ((idx == 1u) ? 5u : 4u);
    PORT_OUTSET(0u) = h_mask;
    PORT_DIRSET(0u) = h_mask;

    uint32_t acc = 0u;
    uint16_t acc_a = 0u, acc_b = 0u;
    uint8_t n = cfg_nsamp;
    if (n < 1u) n = 1u;
    if (n > 32u) n = 32u;

    for (uint8_t k = 0; k < n; k++) {
        /* --- Phase A: Sensor discharged to 0V, ADC C_hold pre-charged to VDD --- */
        PORT_OUTCLR(p) = m;
        PORT_DIRSET(p) = m;
        (void)adc_convert(a, pre_hi_ain); /* charges internal C_hold to VDD while sensor settles at 0V */
        PORT_DIRCLR(p) = m;               /* float sensor (ISC=INPUT_DISABLE, no pull-up) */
        uint16_t va = adc_convert(a, ain);

        /* --- Phase B: Sensor charged to VDD, ADC C_hold pre-discharged to 0V (GND=0x1F) --- */
        PORT_OUTSET(p) = m;
        PORT_DIRSET(p) = m;
        (void)adc_convert(a, 0x1Fu);      /* discharges internal C_hold to 0V while sensor settles at VDD */
        PORT_DIRCLR(p) = m;               /* float sensor */
        uint16_t vb = adc_convert(a, ain);

        /* Restore sensor idle state */
        if (cfg_guard == 0u) {
            PORT_OUTCLR(p) = m;
            PORT_DIRSET(p) = m;
        }
        acc_a += va;
        acc_b += vb;
        acc += (uint32_t)(1023u + vb - va);
    }

    /* Restore helper pin (PA4 or PA5) to guard state */
    if (cfg_guard == 0u) {
        PORT_OUTCLR(0u) = h_mask;
        PORT_DIRSET(0u) = h_mask;
    } else {
        PORT_DIRCLR(0u) = h_mask;
    }

    if (out_va) *out_va = div16_8(acc_a, n);
    if (out_vb) *out_vb = div16_8(acc_b, n);
    if (acc > 65535u) acc = 65535u;
    return (uint16_t)acc;
}

/* Channel 15 (PB2, non-ADC pin): high-speed 10 MHz internal pull-up RC charge-time counter (16x accumulated) */
static uint16_t measure_pb2_rc(void) {
    uint16_t total = 0u;
    for (uint8_t k = 0; k < 16u; k++) {
        PORT_PINCTRL(1u, 2u) = 0x00u; /* enable input buffer, pull-up OFF */
        PORT_OUTCLR(1u) = (1u << 2u);
        PORT_DIRSET(1u) = (1u << 2u);
        delay_short(8u);
        PORT_DIRCLR(1u) = (1u << 2u);
        PORT_PINCTRL(1u, 2u) = 0x08u; /* enable ~35k internal pull-up -> charges C_ext */
        uint16_t cnt = 0u;
        while (!(PORT_IN(1u) & (1u << 2u)) && cnt < 2000u) {
            cnt++;
        }
        total += cnt;
    }
    PORT_PINCTRL(1u, 2u) = 0x00u;
    if (cfg_guard == 0u) {
        PORT_OUTCLR(1u) = (1u << 2u);
        PORT_DIRSET(1u) = (1u << 2u);
    }
    return total;
}

/* Mutual-Capacitance CVD: step tx_idx (0->1 and 1->0) while measuring induced charge on rx_idx */
static uint16_t measure_mutual_cvd(uint8_t tx_idx, uint8_t rx_idx) {
    if (tx_idx == rx_idx) {
        return measure_self_cvd(rx_idx, (uint16_t *)0, (uint16_t *)0);
    }
    uint8_t tp = CHANNELS[tx_idx].port, tm = (uint8_t)(1u << CHANNELS[tx_idx].bit);
    uint8_t rp = CHANNELS[rx_idx].port, rm = (uint8_t)(1u << CHANNELS[rx_idx].bit);
    uint8_t a = CHANNELS[rx_idx].adc, ain = CHANNELS[rx_idx].ain;

    uint32_t acc = 0u;
    uint8_t n = cfg_nsamp;
    if (n < 1u) n = 1u;
    if (n > 16u) n = 16u;

    PORT_DIRSET(tp) = tm;
    for (uint8_t k = 0; k < n; k++) {
        /* Phase 1: TX=0, RX=0, C_hold=0 -> float RX -> drive TX=1 -> sample RX (vPos) */
        PORT_OUTCLR(tp) = tm;
        PORT_OUTCLR(rp) = rm;
        PORT_DIRSET(rp) = rm;
        (void)adc_convert(a, 0x1Fu); /* discharge C_hold to 0V */
        PORT_DIRCLR(rp) = rm;        /* float RX */
        PORT_OUTSET(tp) = tm;        /* rising edge on TX couples +Q into RX! */
        uint16_t vp = adc_convert(a, ain);

        /* Phase 2: TX=1, RX=VDD -> float RX -> drive TX=0 -> sample RX (vNeg) */
        PORT_OUTSET(tp) = tm;
        PORT_OUTSET(rp) = rm;
        PORT_DIRSET(rp) = rm;
        delay_short(6u);
        PORT_DIRCLR(rp) = rm;        /* float RX at VDD */
        PORT_OUTCLR(tp) = tm;        /* falling edge on TX couples -Q into RX! */
        uint16_t vn = adc_convert(a, ain);

        if (cfg_guard == 0u) {
            PORT_OUTCLR(rp) = rm;
            PORT_DIRSET(rp) = rm;
        }
        acc += (uint32_t)(1023u + vp - vn);
    }
    if (cfg_guard == 0u) {
        PORT_OUTCLR(tp) = tm;
    } else {
        PORT_DIRCLR(tp) = tm;
    }
    if (acc > 65535u) acc = 65535u;
    return (uint16_t)acc;
}

static void handle_cmd(uint8_t cmd) {
    if (cmd == (uint8_t)'?') {
        static const uint8_t ID[10] = {'C','A','P','1','6','1','7','v','1','\n'};
        for (uint8_t i = 0; i < 10u; i++) uart_putc(ID[i]);
    } else if (cmd == (uint8_t)'S') {
        /* Streaming 37-byte response: header sent immediately so host UART0 never times out! */
        uint8_t seq = frame_seq++;
        uint8_t crc = 0xAAu ^ 0x55u ^ seq ^ 16u;
        uart_putc(0xAAu);
        uart_putc(0x55u);
        uart_putc(seq);
        uart_putc(16u);
        electrodes_idle();
        for (uint8_t i = 0; i < 15u; i++) {
            uint16_t v = measure_self_cvd(i, (uint16_t *)0, (uint16_t *)0);
            uint8_t lo = (uint8_t)(v & 0xFFu);
            uint8_t hi = (uint8_t)(v >> 8);
            crc ^= lo ^ hi;
            uart_putc(lo);
            uart_putc(hi);
        }
        uint16_t v15 = measure_pb2_rc();
        uint8_t lo = (uint8_t)(v15 & 0xFFu);
        uint8_t hi = (uint8_t)(v15 >> 8);
        crc ^= lo ^ hi;
        uart_putc(lo);
        uart_putc(hi);
        uart_putc(crc);
    } else if (cmd == (uint8_t)'M') {
        uint8_t ok = 0u;
        uint8_t tx = uart_getc_timeout(20000u, &ok);
        if (!ok || tx >= 15u) return;
        uint8_t crc = 0xAAu ^ 0x56u ^ tx ^ 15u;
        uart_putc(0xAAu);
        uart_putc(0x56u);
        uart_putc(tx);
        uart_putc(15u);
        electrodes_idle();
        for (uint8_t rx = 0; rx < 15u; rx++) {
            uint16_t v = measure_mutual_cvd(tx, rx);
            uint8_t lo = (uint8_t)(v & 0xFFu);
            uint8_t hi = (uint8_t)(v >> 8);
            crc ^= lo ^ hi;
            uart_putc(lo);
            uart_putc(hi);
        }
        uart_putc(crc);
    } else if (cmd == (uint8_t)'D') {
        uint8_t ok = 0u;
        uint8_t ch = uart_getc_timeout(20000u, &ok);
        if (!ok || ch >= 15u) return;
        electrodes_idle();
        /* Passive DC voltage sample (float pin, sample once with ADC) */
        uint8_t p = CHANNELS[ch].port, b = CHANNELS[ch].bit;
        PORT_DIRCLR(p) = (uint8_t)(1u << b);
        delay_short(20u);
        uint16_t vdc = adc_convert(CHANNELS[ch].adc, CHANNELS[ch].ain);
        uint16_t va = 0u, vb = 0u;
        (void)measure_self_cvd(ch, &va, &vb);
        uint8_t resp[14] = {
            0xAAu, 0x57u, ch, cfg_nsamp,
            (uint8_t)(va & 0xFFu), (uint8_t)(va >> 8),
            (uint8_t)(vb & 0xFFu), (uint8_t)(vb >> 8),
            (uint8_t)(vdc & 0xFFu), (uint8_t)(vdc >> 8),
            PORT_IN(0u), PORT_IN(1u), PORT_IN(2u), 0u
        };
        uint8_t crc = 0u;
        for (uint8_t i = 0; i < 13u; i++) crc ^= resp[i];
        resp[13] = crc;
        for (uint8_t i = 0; i < 14u; i++) uart_putc(resp[i]);
    } else if (cmd == (uint8_t)'C') {
        uint8_t ok1 = 0u, ok2 = 0u, ok3 = 0u, ok4 = 0u;
        uint8_t n  = uart_getc_timeout(20000u, &ok1);
        uint8_t cc = uart_getc_timeout(20000u, &ok2);
        uint8_t sc = uart_getc_timeout(20000u, &ok3);
        uint8_t gd = uart_getc_timeout(20000u, &ok4);
        if (!ok1 || !ok2 || !ok3 || !ok4) return;
        if (n >= 1u && n <= 32u) cfg_nsamp = n;
        cfg_ctrlc = cc;
        cfg_sampctrl = sc & 0x1Fu;
        cfg_guard = gd ? 1u : 0u;
        adc_init_both();
        electrodes_idle();
        uart_putc(0xAAu); uart_putc(0x58u);
        uart_putc(cfg_nsamp); uart_putc(cfg_ctrlc); uart_putc(cfg_sampctrl); uart_putc(cfg_guard);
    } else if (cmd == (uint8_t)'B') {
        uint8_t ok1 = 0u, ok2 = 0u;
        uint8_t k1 = uart_getc_timeout(20000u, &ok1);
        uint8_t k2 = uart_getc_timeout(20000u, &ok2);
        if (ok1 && ok2 && k1 == 0xEEu && k2 == 0x55u) {
            uart_putc(0xAAu);
            while (!(USART0_STATUS & 0x20u)) {}
            USART0_STATUS = 0x40u; /* clear TXCIF before final byte */
            USART0_TXDATAL = 0xBBu;
            while (!(USART0_STATUS & 0x40u)) {} /* wait final byte fully transmitted */
            soft_reset();
        }
    }
}

int main(void) {
    /* Ensure 10 MHz clock (20 MHz / 2), matching factory bootloader */
    ccp_write(&CLKCTRL_MCLKCTRLB, 0x01u);

    /* Ensure PB3 (BOOT_EN) is INPUT with internal pull-up */
    PORT_DIRCLR(1u) = (1u << 3u);
    PORT_PINCTRL(1u, 3u) = 0x08u;

    /* Ensure USART0 Alternate (PA1=TXD, PA2=RXD) @ 38,400 bps (BAUD=0x0412) */
    PORTMUX_CTRLB |= 0x01u;
    PORT_DIRCLR(0u) = (1u << 2u);
    PORT_PINCTRL(0u, 2u) = 0x00u;
    PORT_OUTSET(0u) = (1u << 1u);
    PORT_DIRSET(0u) = (1u << 1u);
    USART0_BAUDL = 0x12u;
    USART0_BAUDH = 0x04u;
    USART0_CTRLC = 0x03u; /* 8N1 */
    USART0_CTRLB = 0xC0u; /* RXEN | TXEN */

    /* Default runtime tuning: 8x oversampling, SAMPCAP=0 (10pF), VDD ref, DIV8 (1.25MHz), SAMPCTRL=2, grounded guard */
    cfg_nsamp = 8u;
    cfg_ctrlc = 0x12u;
    cfg_sampctrl = 2u;
    cfg_guard = 0u;
    frame_seq = 0u;

    adc_init_both();
    electrodes_idle();

    /* Main command + fail-safe PB3 bootloader escape loop (PB3 held LOW > ~60 ms -> soft_reset!) */
    uint16_t pb3_low_cnt = 0u;
    while (1) {
        if (USART0_STATUS & 0x80u) {
            uint8_t c = USART0_RXDATAL;
            handle_cmd(c);
            pb3_low_cnt = 0u;
        }
        if (!(PORT_IN(1u) & (1u << 3u))) {
            pb3_low_cnt++;
            if (pb3_low_cnt > 40000u) {
                soft_reset();
            }
        } else {
            pb3_low_cnt = 0u;
        }
    }
    return 0;
}

/* Naked entry placed at exact byte address 0x0800 (jumped to by factory bootloader icall 0x0400) */
__attribute__((naked, section(".init0"), used))
void _start_app(void) {
    __asm__ volatile(
        "cli\n\t"
        "eor  r1, r1\n\t"
        "out  0x3f, r1\n\t"
        "ldi  r28, 0xFF\n\t"
        "out  0x3d, r28\n\t"
        "ldi  r29, 0x3F\n\t"
        "out  0x3e, r29\n\t"
        "rjmp main\n\t"
    );
}
