# Choosing an engine: QEMU or riscv-emu

Every Environment runs on one of two engines. The New Environment wizard
picks it for you for "Operating system" and "UEFI development" (both are
QEMU-only); "Kernel / bootloader" and "Bare-metal / embedded" let you
choose. Either way, you can change it later from the Developer editor's
Engine field.

## QEMU

QEMU is the general-purpose choice. It can run:

- A full operating system from a disk image and/or an installer ISO (the
  "Operating system" template).
- A kernel booted directly, with an optional initrd (the "Kernel /
  bootloader" template).
- A bare ELF binary with no firmware or OS underneath it at all (the
  "Bare-metal / embedded" template).
- A UEFI application, or the UEFI Shell, under OVMF firmware (the "UEFI
  development" template).

If you need a disk, an ISO, UEFI firmware, or just a familiar virtual
machine, QEMU is the only engine that supports it - riscv-emu has none of
that.

## riscv-emu

riscv-emu is this project's own RISC-V interpreter. It only runs a kernel
image plus an optional initrd, or a bare ELF - the same two workload kinds
QEMU supports, minus everything else. There's no disk/CD-ROM support, no
UEFI or other firmware, and no choice of accelerator: it always executes
instructions itself, in software.

Pick riscv-emu when you specifically want to run against this project's
own emulator (for example, to test or debug the emulator itself) rather
than against QEMU. For ordinary RISC-V kernel or bare-metal work where the
emulator itself isn't the point, QEMU's `riscv64` architecture works just
as well and additionally supports a disk or UEFI if you ever need one.

## Accelerator: tcg vs whpx

QEMU Environments have an Accelerator field, defaulting to `tcg` - software
emulation that always works, on any machine, for any guest architecture,
but is noticeably slower than real hardware. The other choice, `whpx`,
hands execution to Windows Hypervisor Platform for near-native speed, but
only when WHPX is actually usable on the host machine right now (it needs
the "Windows Hypervisor Platform" Windows feature turned on and no
conflicting hypervisor state).

To check whether you can use it: the Host page and the Engines page both
show whether WHPX is available on this PC, and the "Operating system"
editor's auto-summary line repeats the same check next to whichever
accelerator you have selected. Nothing switches the Accelerator field
automatically, though - `tcg` stays selected until you deliberately change
it, even on a machine where WHPX is available, so for anything speed-
sensitive (installing a full OS is the main case), check that line and
switch Accelerator to `whpx` yourself if it says WHPX is available.

If a QEMU Environment is set to `whpx` on a machine where it isn't
available, it will fail to start - switch back to `tcg` in that case.
riscv-emu has no Accelerator field at all; it always runs the same way.
