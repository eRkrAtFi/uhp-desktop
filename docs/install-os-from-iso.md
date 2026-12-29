# Installing an OS from an ISO

This walks through installing Windows, Linux, or another OS from an
installer ISO, the way you would with any traditional hypervisor.

1. Click "＋ New Environment", then choose "Operating system".

   Its Settings tab opens right away. Nothing is saved yet - fill in the
   fields below, then click Save at the end.

2. Give it a **Name** if you don't want the suggested default, and
   optionally a **Description**.

3. Under **Installation media (ISO)**, click "Browse..." and pick your
   installer image. It's attached as the virtual CD-ROM.

4. Set up the **Disk**:
   - Leave "Create new disk" selected (the default) and click "Create
     disk...". In the dialog that opens, pick a File location, a Size,
     and a Format, then click "Create".
     - **Size**: at least 32 GB for a typical Linux install, 64 GB for
       Windows - Windows itself wants around 64 GB free for a clean
       install once updates land, and the default of 20 GB is too tight
       for either.
     - **Format**: leave it at `qcow2` (the dialog's own default for
       this editor) - it grows as you actually use it instead of eating
       the full size up front the way `raw` does.
   - Or select "Use existing disk" and browse to a disk image you
     already have.

5. Set **Memory (MB)** and **CPU cores**. The defaults (2048 MB, 2 cores)
   are fine for most Linux distros; for a comfortable Windows install,
   raise Memory to 4096 MB or more.

6. Pick **Firmware**: BIOS (legacy SeaBIOS, for older installers) or UEFI
   (OVMF, with its own per-Environment UEFI variables). Most modern Linux
   and Windows installers support either - UEFI is a fine default unless
   your installer specifically looks for a legacy BIOS-style install.

   **Windows 11 note:** Windows 11's installer requires TPM 2.0 and
   Secure Boot, and UHP has no TPM support yet - the installer will flatly
   refuse to proceed, UEFI firmware or not. Windows 10 and Linux installers
   have no such requirement and install normally. If you need Windows 11,
   this isn't the path yet.

7. Leave "Connect to network" checked if the installer needs internet
   access (for updates or a network-based install) - it gets NAT internet
   access with no setup needed on your end.

8. Before you install, check the summary line under these fields. It
   shows whether WHPX (hardware-accelerated virtualization) is available
   on this PC. If it says WHPX is available, click "Show advanced" and
   change **Accelerator** from `tcg` to `whpx` before you continue - this
   is the single biggest difference in install speed. Without it,
   everything runs in pure software emulation (`tcg`), which always
   works but can easily be 10x slower or more for a full OS install.

9. Click **Save**.

10. Click **Power On**. A separate QEMU window opens on your desktop -
    check behind UHP's own window if you don't see it right away. That
    window is where the installer actually runs; everything from here on
    (partitioning, language selection, the graphical setup) happens
    inside it, exactly as it would in any other VM.

11. Install as you normally would. The installer may reboot the VM one or
    more times on its own - that's expected, just let it continue. Once
    it's done, you'll see the installed OS's desktop or login screen
    inside the QEMU window. There's nothing further to do in UHP itself;
    leave the Environment running to use it, or click **Shut Down** (or
    **Force Stop**, if it's not responding) when you're finished for now.

## Reference

Field-by-field details, for when you need to look something up rather
than follow the steps above:

- **Name / Description** - the Environment's own name (must be unique - a
  new one gets a numbered default such as "Operating system 3") and a
  free-form note for yourself.
- **Installation media (ISO)** - the installer image, attached as the
  virtual CD-ROM.
- **Disk**:
  - **Create new disk** - opens a dialog to create a fresh disk image:
    its file path, a size (in MB or GB), and a format - `qcow2` (QEMU's
    own container format, needs a real QEMU install, grows as you use
    it) or `raw` (a plain fixed-size file, works with no QEMU install
    needed to create it).
  - **Use existing disk** - point at a disk image you already have.
- **Memory (MB) / CPU cores** - how much RAM and how many virtual CPUs to
  give the guest.
- **Firmware: BIOS or UEFI** - BIOS is legacy SeaBIOS, for older
  installers. UEFI uses the OVMF firmware that comes with QEMU, and each
  Environment keeps its own UEFI variables (boot entries, Secure Boot
  keys, etc.) separately.
- **Connect to network** - gives the guest internet access through NAT,
  with no setup needed on your end.
- **Show advanced** fields:
  - **Machine type** - QEMU's own `-machine` value.
  - **Accelerator** - `tcg` (software, always works) or `whpx` (hardware
    acceleration via Windows Hypervisor Platform, only if it's available
    on this PC - see [choosing-an-engine.md](choosing-an-engine.md)).
  - **Display** - `gtk`/`sdl` (a separate QEMU window), `console` (a text
    console inside this app), or `vnc` (headless).
  - **Boot order** - `c` for disk first, `d` for CD-ROM first, `n` for
    network.
  - **Extra arguments** - any QEMU flag not already covered by a field
    above, appended verbatim.

A summary line beneath the basic fields shows what was chosen
automatically behind the scenes - engine (always QEMU here), architecture,
which accelerator is being used and whether it's actually available on
this PC, and which kind of display window the guest will open in.
Everything in "Show advanced" already has a sensible default filled in -
most installs never need to touch that section at all beyond the
accelerator tip above.
