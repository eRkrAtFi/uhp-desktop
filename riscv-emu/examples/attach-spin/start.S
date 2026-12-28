/* Minimal startup for spin.c: set sp, call into C. Identical pattern to
 * examples/baremetal-hello/start.S - loops forever if main ever
 * returns, though it should not (main ends via the test-finisher
 * device, like every other guest program in this repo).
 *
 * Parks every hart but 0 in a wfi loop - see baremetal-hello/start.S's
 * own comment for why (every hart otherwise starts at this exact entry
 * point under -bios none, racing on main/the UART with -smp >= 2). */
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
