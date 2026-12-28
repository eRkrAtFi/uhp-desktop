/* Minimal startup for hello.c: set sp, call into C. Same pattern as
 * tests/virtio_start.S - loops forever if main ever returns, though it
 * should not (main ends via the test-finisher device, like every other
 * guest program in this repo).
 *
 * On RISC-V virt with -bios none, every hart starts execution at this
 * exact entry point - there is no firmware to park secondary harts
 * first. riscv-emu only ever models one hart, so this never mattered
 * there, but QEMU with -smp >= 2 genuinely runs this program on every
 * hart concurrently, all writing to the same UART at once (confirmed
 * directly, 2026-12-28: this is what produced byte-level UART
 * corruption under -smp 2 - not a QEMU or UHP bug, two copies of this
 * exact program racing on one MMIO register). Only hart 0 runs main;
 * every other hart parks itself in a wfi loop instead. */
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
