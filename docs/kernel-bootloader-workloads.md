# Kernel / bootloader workloads

A "Linux kernel" workload boots a kernel image directly, the way a boot
loader like GRUB or U-Boot would hand control to it, instead of installing
an operating system onto a disk and letting its own boot process run. This
is the usual way to run a Linux kernel you've built yourself, or a prebuilt
one you want to boot straight into without an installer or bootloader in
the way.

## Fields

- **Kernel Image** - the kernel binary to boot. For riscv-emu this is
  always required (its own riscv64 Linux `Image` file; it has no other way
  to boot anything). For QEMU it's optional - leave it empty to boot
  normally from a disk image, CD-ROM, or firmware instead.
- **Initrd / initramfs** - an optional initial root filesystem to go with
  the kernel (e.g. `initramfs.cpio.gz`). Leave it empty to boot with no
  root filesystem at all.
- **Kernel command line** - the kernel's own boot arguments, passed via
  QEMU's `-append` or riscv-emu's `--append`. Note that riscv-emu always
  prepends its own `console=ttyS0 earlycon=sbi` ahead of whatever you type
  here.
- **Shutdown command** - shown for riscv-emu Environments of this workload
  kind. See below.

## Graceful shutdown

Unlike a bare-metal ELF, a booted kernel is a real operating system and
can be asked to shut down cleanly. On riscv-emu, the Shutdown command field
is the literal line typed into the guest's console to request it - the
default, `poweroff`, works for this project's own bundled Buildroot image,
but a guest with a different init system may need something else (for
example, a different shutdown command, or none at all). On QEMU, graceful
shutdown instead goes through an ACPI power-button event over QMP, with no
separate command field to set.
