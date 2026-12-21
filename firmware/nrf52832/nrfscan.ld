MEMORY {
    FLASH (rx) : ORIGIN = 0x00006850, LENGTH = 0x3000
}
ENTRY(nrf_hook_entry)
SECTIONS {
    .text 0x00006850 : {
        KEEP(*(.text.entry))
        *(.text .text.*)
        *(.rodata .rodata.*)
        . = ALIGN(4);
    } > FLASH
    /DISCARD/ : { *(.ARM.*) *(.comment) *(.note*) }
}
