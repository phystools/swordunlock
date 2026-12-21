OUTPUT_FORMAT("elf32-avr")
OUTPUT_ARCH(avr:103)
MEMORY {
  text (rx)   : ORIGIN = 0x00000800, LENGTH = 14336
  data (rw!x) : ORIGIN = 0x00803800, LENGTH = 2048
}
SECTIONS {
  .text 0x0800 : {
    KEEP(*(.init0))
    *(.text)
    *(.text.*)
    . = ALIGN(2);
    _etext = .;
  } > text

  /* On avrxmega3, Flash at byte addr X is directly readable in data space at 0x8000 + X! */
  .rodata (0x00808000 + _etext) : AT(_etext) {
    *(.rodata)
    *(.rodata.*)
    . = ALIGN(2);
  }

  .bss 0x00803800 : {
    *(.bss)
    *(.bss.*)
    *(COMMON)
  } > data
}
