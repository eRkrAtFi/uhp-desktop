# Getting started

## Requirements

- Windows 10 or 11, 64-bit.
- QEMU installed separately. UHP drives QEMU to actually run your virtual
  machines, but doesn't bundle it (unless you're using a portable bundle
  that already includes it) - download the Windows installer from
  [qemu.org](https://www.qemu.org/download/#windows) or
  [qemu.weilnetz.de](https://qemu.weilnetz.de/w64/) and run it before you
  create your first Environment.

  UHP looks for QEMU in three places, in order: a `qemu` folder bundled
  right next to UHP's own program file (only there if you're using a
  portable bundle); then anywhere `qemu-system-*.exe` is already on your
  `PATH` (the official QEMU installer offers to add this for you - if you
  ticked that box, you're already done); and finally `C:\Program
  Files\qemu` as a last resort. If UHP still can't find it, or you
  installed QEMU somewhere else, open Settings from the gear icon, switch
  to Development mode, open the Engines page, and set the QEMU folder by
  hand.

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
pages in Classic mode, since both are specialized, engine-level settings.

This choice isn't permanent: open Settings from the gear icon at any time
to switch between Classic and Development. If you've already created a
Kernel/bootloader, Bare-metal, or UEFI development Environment before this
dialog is ever shown, it pre-selects Development for you instead of
Classic, since you're clearly already using those features.

## The New Environment wizard

Click "＋ New Environment" to open a wizard with up to four cards,
depending on your mode:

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
shows by default, and it's the simplest path to a working VM. See
[install-os-from-iso.md](install-os-from-iso.md) for the full walkthrough.

## After the wizard: Power On, where's my VM, and cleaning up

Picking a card doesn't create anything on disk yet - it opens that new
Environment's Settings tab right away so you can fill in its details
while the wizard's choice is still fresh. Nothing is saved until you
click "Save" there; closing the tab or picking a different Environment
before that discards the draft with no file ever written. Once you click
Save, it stays saved and you stay right where you are, on the same
Settings tab, now showing your new Environment for real.

From here, the same four buttons work for every Environment:

- **Power On** - starts it.
- **Shut Down** - asks the guest operating system to power off cleanly,
  the same as pressing a real power button (it gets a chance to close
  files and stop services first). Only works for an Environment that
  actually has an OS to ask - see the notes in
  [bare-metal-workloads.md](bare-metal-workloads.md) and
  [kernel-bootloader-workloads.md](kernel-bootloader-workloads.md) for
  the exceptions.
- **Force Stop** - kills it immediately, no questions asked. Use this
  when the guest is hung or unresponsive and Shut Down doesn't get a
  reaction, or for a workload (like a bare-metal ELF) that has no
  operating system to ask in the first place.
- **Delete** - removes the Environment's own configuration (not any disk
  image it uses). This isn't a permanent delete either - it goes to the
  Windows Recycle Bin, so you can get it back from there if you change
  your mind.

**Where do I actually see my VM?** That depends on the Display setting
(under "Show advanced" in the editor), which defaults to a separate
window: when you click Power On, a QEMU window pops up on your desktop -
sometimes behind UHP's own window, so check your taskbar if nothing
seems to happen - and that window is where you'll see the guest's screen
and interact with it, not anywhere inside UHP itself. The one exception
is a Console tab inside UHP, which only appears for Environments whose
Display is set to "console" (the default for kernel and bare-metal
development work, not for a Classic OS install) - that shows a text-only
serial console right inside UHP's own window instead of opening a
separate one.
