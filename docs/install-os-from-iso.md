# Installing an OS from an ISO

This walks through the "Operating system" editor for the most common
task: installing Windows, Linux, or another OS from an installer ISO,
the way a traditional hypervisor would.

## Basic settings

- **Name / Description** - the Environment's own name (must be unique - a
  new one gets a numbered default such as "Operating system 3") and a
  free-form note for yourself.
- **Installation media (ISO)** - browse to your installer image. This is
  attached as the virtual CD-ROM.
- **Disk** - either:
  - **Create new disk** - opens a dialog to create a fresh disk image.
    Choose its file path, a size (in MB or GB), and a format: `qcow2`
    (QEMU's own container format, needs a real QEMU install, grows as you
    use it) or `raw` (a plain fixed-size file, works with no QEMU install
    needed to create it, and the only format riscv-emu can ever read -
    not relevant here since Classic Environments always use QEMU, but
    worth knowing if you reuse the same dialog elsewhere).
  - **Use existing disk** - point at a disk image you already have.
- **Memory (MB) / CPU cores** - how much RAM and how many virtual CPUs to
  give the guest.
- **Firmware: BIOS or UEFI** - BIOS is legacy SeaBIOS, for older
  installers. UEFI uses the OVMF firmware that comes with QEMU, and each
  Environment keeps its own UEFI variables (boot entries, Secure Boot
  keys, etc.) separately. If your installer ISO looks for a legacy
  BIOS-style install, pick BIOS; most modern Linux and Windows installers
  support either, so UEFI is a fine default.
- **Connect to network** - gives the guest internet access through NAT,
  with no setup needed on your end.

A summary line beneath these fields shows what was chosen automatically
behind the scenes - engine (always QEMU here), architecture, which
accelerator is being used and whether it's actually available on this PC,
and which kind of display window the guest will open in.

## Advanced options

Click "Show advanced" if you need to go beyond the basics:

- **Machine type** - QEMU's own `-machine` value.
- **Accelerator** - `tcg` (software, always works) or `whpx` (hardware
  acceleration via Windows Hypervisor Platform, only if it's available on
  this PC - see `choosing-an-engine.md`).
- **Display** - `gtk`/`sdl` (a separate QEMU window), `console` (a text
  console inside this app), or `vnc` (headless).
- **Boot order** - `c` for disk first, `d` for CD-ROM first, `n` for
  network.
- **Extra arguments** - any QEMU flag not already covered by a field
  above, appended verbatim.

Everything here has a sensible default already filled in - most installs
never need to touch this section at all.
