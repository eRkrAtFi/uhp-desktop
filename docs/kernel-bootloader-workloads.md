# Kernel / bootloader workloads

Use this workload to boot a kernel image directly, the way a boot loader
like GRUB or U-Boot would hand control to it, instead of installing an
operating system onto a disk and letting its own boot process run. This
is the usual way to run a Linux kernel you've built yourself, or a
prebuilt one you want to boot straight into without an installer or
bootloader in the way.

## Setting one up

1. Create a "Kernel / bootloader" Environment from the New Environment
   wizard.
2. Set the **Kernel Image** to the kernel binary to boot.
   - For riscv-emu, this is always required (its own riscv64 Linux
     `Image` file - it has no other way to boot anything).
   - For QEMU, it's optional - leave it empty to boot normally from a
     disk image, CD-ROM, or firmware instead.
3. Optionally set an **Initrd / initramfs** to go with the kernel (e.g.
   `initramfs.cpio.gz`). Leave it empty to boot with no root filesystem
   at all.
4. Optionally set the **Kernel command line** - the kernel's own boot
   arguments, passed via QEMU's `-append` or riscv-emu's `--append`. Note
   that riscv-emu always prepends its own `console=ttyS0 earlycon=sbi`
   ahead of whatever you type here.
5. Power On as usual.

## Graceful shutdown

Unlike a bare-metal ELF, a booted kernel is a real operating system and
can be asked to shut down cleanly:

- **On riscv-emu**, the **Shutdown command** field (shown for this
  workload kind) is the literal line typed into the guest's console to
  request it. The default, `poweroff`, works for this project's own
  bundled Buildroot image - a guest with a different init system may
  need something else, or none at all.
- **On QEMU**, graceful shutdown instead goes through an ACPI
  power-button event over QMP, with no separate command field to set.
