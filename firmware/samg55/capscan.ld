MEMORY {
    FLASH (rx) : ORIGIN = 0x00440680, LENGTH = 0x2C00
}
ENTRY(cmd_capscan)
SECTIONS {
    .text 0x00440680 : {
        KEEP(*(.text.entry))
        KEEP(*(.text.rftap))
        KEEP(*(.text.rfpace))
        *(.text .text.*)
        *(.rodata .rodata.*)
        . = ALIGN(4);
    } > FLASH
    /DISCARD/ : { *(.ARM.*) *(.comment) *(.note*) }
}
