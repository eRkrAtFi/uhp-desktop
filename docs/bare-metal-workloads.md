# Bare-metal / embedded workloads

A "Bare-metal ELF" workload runs a single ELF binary directly, with
nothing underneath it - no bootloader, no firmware, no operating system.
Both engines start execution straight at the file's own entry point
(`e_entry`), loading it from its ELF program headers. This is the right
choice for embedded-style code that manages its own hardware from reset:
bare-metal RISC-V or x86 programs, small kernels you are building and
testing from scratch, and similar low-level work.

Set the ELF path in the Workload section of the Developer editor. There is
no kernel, initrd, disk, or firmware involved - those fields are hidden
for this workload kind because none of them apply.

## Multiple CPUs / harts

If you set CPU cores above 1, every hart (QEMU's term; the same idea as a
CPU core) starts running your ELF at the same entry point at the same
time. There is no firmware or kernel here to park the secondary ones for
you - your own program has to do that itself (for example, by checking
`mhartid` and having every hart but one spin or wait) before any of them
touch a shared device such as the UART. Running multiple harts straight
into your code without that check typically shows up as corrupted or
interleaved console output, not a crash - if you see that, it almost
always means secondary harts are racing the first one rather than
waiting.

## No graceful shutdown

A bare ELF has no operating system to ask for a clean shutdown, and no
ACPI power button handler to react to one either - there is simply nothing
for a "Shut Down" request to say anything to. Use Force Stop to end a
bare-metal Environment; a graceful Shut Down is not offered for this
workload kind.

## Extra arguments

The Extra arguments field (QEMU only) is appended verbatim to the
generated command line, after everything else UHP already builds from the
rest of this Environment's settings - use it for any QEMU flag this app
doesn't have a dedicated field for yet.
