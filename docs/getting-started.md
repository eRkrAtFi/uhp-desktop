# Getting started

## Classic or Development?

The first time you launch UHP, it asks "How will you use UHP?" with two
choices:

- **Classic virtual machines** - install and run Windows, Linux, or
  another OS from an ISO, like a traditional hypervisor. Only the
  settings a classic VM needs are shown; everything else is chosen for
  you.
- **Development (kernel, bare-metal, UEFI, debugging)** - boot a kernel or
  bare-metal image directly, run UEFI applications, attach a debugger.
  Shows engine internals, Networking and Engines in the navigator, and
  the full Developer editor.

If you just want a VM, pick Classic - it's the simpler surface, and
nothing is removed, just tucked one click further away. The New
Environment wizard in Classic mode shows only the "Operating system" card,
with a "More options..." link that reveals the other three cards without
leaving the dialog. The navigator also hides the Networking and Engines
pages in Classic mode, since both are engine-specific/advanced.

This choice isn't permanent: open Settings from the gear icon at any time
to switch between Classic and Development. If you've already created a
Developer-kind Environment (Kernel/bootloader, Bare-metal, or UEFI
development) before this dialog is ever shown, it pre-selects Development
for you instead of Classic, since you're clearly already using those
features.

## The New Environment wizard

Clicking "New" opens a wizard with up to four cards, depending on your
mode:

- **Operating system** - a classic hypervisor setup: install media (ISO),
  a disk, memory/CPU, BIOS or UEFI. This is what most newcomers want.
- **Kernel / bootloader** - boot a kernel image directly, with an optional
  initrd.
- **Bare-metal / embedded** - run a bare ELF binary with no OS or firmware
  underneath it.
- **UEFI development** - run a `.efi` application, or just the UEFI
  Shell, under OVMF firmware.

If you're not sure which you need and you just want to run an existing OS
install image, start with "Operating system" - it's the one Classic mode
shows by default, and it's the simplest path to a working VM.
