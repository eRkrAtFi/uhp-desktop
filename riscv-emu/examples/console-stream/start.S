/* Minimal startup for stream.c - identical pattern to
 * examples/attach-spin/start.S (itself identical to examples/baremetal-
 * hello/start.S): set sp, call into C. Parks every hart but 0 in a wfi
 * loop - see baremetal-hello/start.S's own comment for why (every hart
 * otherwise starts at this exact entry point under -bios none, racing
 * on main/the UART with -smp >= 2). */
.option norvc
.section .text
.global _start
_start:
    csrr t0, mhartid
    bnez t0, park
    la sp, stack_top
    call main
1:  j 1b
park:
    wfi
    j park

.section .bss
.space 8192
stack_top:
