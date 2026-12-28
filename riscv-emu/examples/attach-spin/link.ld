/* Identical to examples/baremetal-hello/link.ld - see its own comment
 * for why _start sits at exactly 0x80000000 and .bss is 16-byte
 * aligned. */
ENTRY(_start)

SECTIONS
{
    . = 0x80000000;
    .text   : { *(.text*) }
    .rodata : { *(.rodata*) }
    .data   : { *(.data*) }
    . = ALIGN(16);
    .bss    : { *(.bss*) }
}
