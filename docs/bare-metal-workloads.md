# Bare-metal / embedded workloads

Use this workload when you have a single ELF binary that manages its own
hardware from reset - no bootloader, no firmware, no operating system
underneath it. Both engines start execution straight at the file's own
entry point (`e_entry`), loading it from its ELF program headers. This is
the right choice for embedded-style code: bare-metal RISC-V or x86
programs, small kernels you're building and testing from scratch, and
similar low-level work.

## Setting one up

1. Create a "Bare-metal / embedded" Environment from the New Environment
   wizard (Development mode only - this card isn't shown in Classic
   mode).
2. In the Developer editor's Workload section, set the **ELF path** to
   your binary. There's no kernel, initrd, disk, or firmware to set -
   those fields are hidden here because none of them apply.
3. Power On as usual.

## Multiple CPUs / harts

If you set CPU cores above 1, every hart (QEMU's term; the same idea as a
CPU core) starts running your ELF at the same entry point at the same
time. There's no firmware or kernel here to park the secondary ones for
you - your own program has to do that itself (for example, by checking
`mhartid` and having every hart but one spin or wait) before any of them
touch a shared device such as the UART. If you run multiple harts straight
into your code without that check, the usual symptom is corrupted or
interleaved console output rather than a crash - if you see that, it
almost always means secondary harts are racing the first one instead of
waiting.

## Stopping it

A bare ELF has no operating system to ask for a clean shutdown, and no
ACPI power button handler to react to one either - there's simply nothing
for a "Shut Down" request to say anything to. Use **Force Stop** to end a
bare-metal Environment; a graceful Shut Down isn't offered for this
workload kind.

## Extra arguments

The Extra arguments field (QEMU only) is appended verbatim to the
generated command line, after everything else UHP already builds from the
rest of this Environment's settings - use it for any QEMU flag this app
doesn't have a dedicated field for yet.
