# UHP Desktop + riscv-emu

> **Experimental, work in progress.** Built as a learning/reverse-
> engineering project, not a production hypervisor - see [Status](#status)
> below for what works and what doesn't yet, and
> [Reporting bugs](#reporting-bugs) if something breaks.

A Windows desktop Environment manager (**UHP Desktop**, part of **UHP -
Universal Hypervisor Platform**, .NET 8/WPF) paired with a hand-written
RISC-V system emulator (**riscv-emu**) built from scratch in C and
verified at every step against real QEMU.

- **UHP Desktop** (`UHP/`) manages Environments two ways: real
  QEMU Environments (it drives `qemu-system-*.exe` over QMP, the same way
  virt-manager or GNOME Boxes do) and `riscv-emu` Environments (its own
  process, driven directly - no QEMU involved at runtime for those).
- **riscv-emu** (`riscv-emu/`) is an RV64IMAFDC(Zicsr,Sstc) interpreter
  that boots a real, unmodified riscv64 Linux kernel to an interactive
  shell, with virtio-blk/virtio-net and real-time guest clock semantics -
  see [`riscv-emu/README.md`](riscv-emu/README.md) for the full phase-by-phase
  build log and every bug found along the way.

![UHP Desktop's main window, with one Environment running](docs/screenshot.png)

## Status

**Works (as of PR #11):** creating/running/stopping both real QEMU
Environments and riscv-emu Environments, including a bare-metal ELF
workload with a GDB stub attachable via lldb/gdb (roadmap item 3) and
a real UEFI (OVMF) Environment - a .efi application auto-boots from a
virtual FAT disk, or an actual UEFI Shell with none configured, each
Environment's own NVRAM persisting across restarts until explicitly
reset (roadmap item 4 - see [Vision](#vision) below); a real terminal
console (xterm.js - colors, cursor movement, Ctrl+C, copy/paste; the
theme's own `black` matches the terminal's own background exactly, so
a guest's own `ESC[40m` no longer shows up as a visibly lighter gray
stripe - confirmed on a UEFI Shell Environment), now
over a TCP socket QEMU itself keeps listening on rather than this
app's own stdio pipe (the UEFI work above surfaced a real, Windows-
specific bug in the old pipe: a bare CR/LF byte never reached the
guest at all - harmless for a Linux guest's own tty, fatal for a UEFI
Shell), with a graceful Shut Down that waits for the guest to exit on
its own, and a QEMU/riscv-emu Environment's console reconnecting after
this app restarts, not just QEMU's own QMP channel (confirmed the
reattached socket actually has to be accepted by QEMU's own event
loop, not just have its TCP handshake finish, before the first input
sent after a reattach is trusted to arrive) - that confirmation runs
off the UI thread with its own bounded timeout now, never blocking
the app's own startup on it; a real, reproducible permanent freeze on
launch (confirmed via a live crash dump) used to be possible whenever
a previous run's own Environment with a console was still running by
the time this app started again; live
CPU/memory stats; a portable, no-installer release build; a second
launch for the same data folder brings the running instance's window
forward instead of starting a second copy; a hung QMP channel (QEMU
wedged, or too slow) is reported in Recent Tasks and times out on a
bounded 5s connect / 10s per-command budget rather than ever hanging
the app or leaving an Environment uncontrollable - Force Stop never
goes through QMP at all. Every page in the sidebar is real, not a
placeholder:
- **Engines** - each engine's own install path, `--version`, status
  (found/not found/error), supported architectures, and how many
  Environments use it; paths are changed here (Browse re-validates
  immediately), not in Settings any more.
- **Storage** - every disk any Environment uses, plus a small registry
  of disks created or added by hand that survives its own Environment
  being deleted; create (raw or qcow2, MB/GB, never silently
  overwrites an existing file), add an existing one, remove from the
  list (un-registers only - never deletes the file itself).
- **Host** - this machine's OS/CPU/RAM/free disk space and WHPX
  availability, plus how many Environments are running and their
  summed CPU/memory.
- **Recent Tasks**, Storage, Networking, and Environments: every grid
  column has a tooltip with the full value, and a double-click opens a
  detail view with copy. Column widths are not resizable or remembered
  between runs - the app's own column-header styling never wired up a
  working resize drag for any grid, so a past attempt to persist widths
  only risked a stale saved value getting stuck with no way to fix it
  back by hand (see `vision/NEXT.md`'s own "column-width persistence
  removed entirely" entry).
- **Environment detail** is three tabs - Summary (config + live stats),
  Monitor (GDB box, performance graph), Console (its own full-size,
  not-a-preview terminal: toolbar with the last run's start time/
  duration/exit code, Copy/Clear/Pop out; a Stopped VM shows its last
  run's output read-only, persisted to disk so it survives an app
  restart, not just held in memory). Power On's own Recent Tasks row
  and a later unexpected stop are both named from the engine's real
  exit code now, not a since-stale re-check of whether the VM still
  happens to be running at that exact moment. That same row now
  updates live while a QEMU Environment is coming up ("Starting...
  waiting for QEMU"), waits up to 30s (not 6s) for QEMU's own QMP/
  console channels before giving up, and - if QEMU exits before
  either comes up - reports its real exit code plus the tail of its
  own captured stderr instead of a generic "terminated" message, and
  Power On now waits for a just-ForceStopped QEMU process to actually
  finish exiting before starting a new one for the same Environment.
  Both engines now request `CREATE_BREAKAWAY_FROM_JOB` when launching -
  a VM's own process survives even if UHP.Desktop.exe itself happens to
  be running inside someone else's Windows Job Object (a CI runner, a
  sandboxed shell) when that job closes; if the ambient job forbids
  breakaway, the VM still starts normally, but a warning is logged and
  shown (Recent Tasks) that it will not survive UHP being closed that
  way (roadmap item/issue #72).
- Every window (main window, Console pop-out, Settings, and every
  other dialog) now has a dark title bar on Windows 10/11, matching
  the app's own dark theme instead of the OS default light one -
  applied centrally, so no future window needs to remember to do this
  itself; silently skipped on a system too old to support it.
- The Console tab shows only the guest's own output now - riscv-emu's
  own startup diagnostics (segment loads, virtio-net attach, ...) and
  its GDB stub's own status lines (waiting/running/attached/detached)
  used to get spliced into it (three confirmed incidents of a
  diagnostic line landing mid-word inside the guest's own text) and are
  gone from there, along with every startup/shutdown timing line either
  engine used to print only to a console window UHP.Desktop.exe never
  actually has (confirmed: that text was silently discarded, not just
  hard to find). All of it now goes to a real per-Environment log file
  instead (Monitor tab - "Open engine log"); the GDB status also shows
  live in a banner above the Console tab itself; any genuine error,
  including a failed start, still reaches the Console tab unchanged. A
  second, separate bug with the same visible symptom (the guest's own
  first line left indented) turned out to live entirely in the
  terminal widget itself, not any of the above: clearing the Console
  tab for a new run reused xterm.js's own `clear()`, which never resets
  the cursor's column, only its row - any earlier write that left the
  cursor mid-line (this bug or otherwise) stayed indented forever
  after. Now uses a real reset instead.
- A QEMU guest that exits fast enough (well under a second) could
  previously lose its own last few lines of output: QEMU's console
  socket closing abruptly (RST) before this app finished reading
  whatever was already sitting in the OS receive buffer. An earlier
  fix for this (QEMU's own `-chardev ...,logfile=...` tap, read back
  after the process exited) was replaced after it was confirmed to
  recover actively corrupted output under this exact fast-output
  pattern. QEMU is now started with `-no-shutdown`: a guest shutdown
  request only pauses the machine (rather than ending the process)
  until this app's own console pump has calmly drained everything over
  the still-open socket, at which point this app itself asks QEMU to
  quit (`VmProcessManager.WatchForGuestShutdownAsync`) - there is no
  RST to lose anything to in the first place, so both the Console tab
  and the persisted last-run snapshot for a Stopped VM are always
  complete. A second, unrelated corruption source was found while
  verifying this fix (a VM with 2+ CPU cores running a bare-metal ELF
  guest still showed scrambled output, with no RST involved at all):
  QEMU starts every hart at the ELF's own entry point on RISC-V `virt`
  with `-bios none`, so a bare-metal program that never checks
  `mhartid` and parks its secondary harts runs once per hart, all
  racing on the same UART - not a QEMU bug. Fixed in this repo's own
  example programs (`examples/baremetal-hello`, `examples/attach-spin`);
  a bare-metal ELF a user brings that does the same thing will still
  show this, which is why the Developer editor's CPU field shows an
  inline note for `CpuCores > 1` under that workload type rather than
  this app silently clamping it.
- riscv-emu's own GDB stub can now be attached to while the guest is
  already running, not just at the very first instruction
  (Debug.GdbWaitForDebugger off): the listen socket is polled, not
  blocked on, so the guest runs immediately and a debugger can attach
  (and detach, and reattach) at any point - matching a real gdbserver's
  own `--attach`. "Wait for debugger" is unchanged (the guest still
  sits stopped at the reset vector until a debugger connects).
- The Developer editor's Debug section has a "Treat LF as CRLF" option
  (Debug.ConvertLfToCrlf) for a guest whose own UART has no real line
  discipline and only ever sends a bare line feed - without it, such a
  guest's own console output staircases (each line starting one column
  further right than the last); off by default, since most guests
  already send a real CRLF and do not need it.
- An Environment configuration file already in the current shape
  (Platform/Firmware/Workload/Debug) but missing its SchemaVersion
  property - a hand edit, a half-written file, or any other corruption
  that leaves the rest of the shape intact - is quarantined on load
  (left completely untouched on disk, a diagnostic ".bak" copy made
  alongside it, never loaded) instead of being silently run through the
  legacy pre-Environment migration, which would have deserialized it as
  that old, unrelated flat shape and overwritten the real file with a
  near-empty config built almost entirely from that shape's own
  defaults. Reported via both a Recent Tasks entry and a startup dialog
  naming every file this happened to - that startup dialog itself used
  to crash the whole app the moment a quarantined file actually existed
  (`Window.Owner` cannot be set to a window not yet shown, and this
  dialog ran from inside `MainWindow`'s own constructor); found only by
  actually triggering it in the running app, not by reading the code,
  and now shows correctly instead.
- Save and Power On now agree on UEFI validation: a Machine type that
  isn't "q35" together with an OVMF profile used to Save without any
  error at all (only Architecture was checked), only to be refused once
  Power On actually ran its own, stricter check - both the Classic and
  Developer editors now share the one check `PrepareUefiState` already
  enforced. The Developer editor's own command preview now calls the
  real QEMU/riscv-emu argument builders directly instead of a second,
  hand-written reconstruction of their logic, which had already quietly
  drifted (it never rendered `-vnc` at all) - found and fixed together
  with a second, unrelated bug manual testing turned up: the
  Architecture/Accelerator/Display dropdowns had no change handler
  wired up at all, so switching e.g. Display to "vnc" never refreshed
  the preview either. A second gap in this same validation (also found
  by manual testing): a UEFI application workload with automatic
  (no manual override) firmware still Saved without error for an
  incompatible Machine type, because validation only ever looked at an
  explicit firmware override, not the firmware Power On would actually
  end up using. Save-time validation and `PrepareUefiState` now share
  one function (`VmProcessManager.ResolveEffectiveFirmware`) that
  resolves the *effective* firmware the same way for both the Override
  and Automatic cases, so this can no longer drift out of step either.
  The Developer editor also no longer silently rewrites Architecture to
  `x86_64` to make an incompatible OVMF + Architecture combination
  "work" on Save - that combination is now a rejected Save, same as it
  already was for a manual Architecture + Firmware override mismatch.
  The one behavior change from this: an Environment saved before the
  2026-12-19 workload-switch fix, with a `Firmware.UefiProfile` left
  over from a different, no-longer-matching workload type and never
  re-saved since, is now started using its *effective* firmware (what
  its current `Workload.Kind`/`Firmware.ManualOverride` actually imply)
  rather than that stale stored value.
- The New Environment wizard has a fourth card, **UEFI development**,
  alongside Operating system/Kernel-bootloader/Bare-metal-embedded.
  Creating a brand-new UEFI application Environment used to mean
  picking "Bare-metal / embedded" and then switching the Developer
  editor's own workload-type control to "UEFI app (.efi)" by hand -
  nothing in the wizard itself ever mentioned UEFI. The new card sets
  the whole combination a UEFI application needs (Architecture,
  Machine type, OVMF firmware, the in-app serial console display
  every other real UEFI Environment already uses), not just the
  workload type, so the
  Developer editor already shows it filled in the moment it opens.
- The Developer editor's Engine switch (QEMU/riscv-emu) now carries
  Architecture across for Kernel/Bare-metal workloads: switching a
  riscv-emu-only draft to QEMU for the first time used to always reset
  Architecture to x86_64 with Machine type left blank and Display left
  on "gtk" (a separate window) - not an invalid combination, just a
  silently discarded one. It now keeps riscv64 when this QEMU install
  actually ships `qemu-system-riscv64.exe`, auto-fills Machine type
  "virt" (QEMU has no default machine for riscv64, same as aarch64),
  and defaults Display to the in-app serial console unless already
  changed by hand.
- A first-launch **"How will you use UHP?"** choice - **Classic virtual
  machines** or **Development (kernel, bare-metal, UEFI, debugging)** -
  changeable anytime from the gear icon (Settings). Classic mode hides
  the Networking/Engines navigator nodes and collapses the New
  Environment wizard to just the "Operating system" card plus a "More
  options..." link to the other three; for a Classic-editor ("Operating
  system") Environment specifically, it also hides that Environment's
  own Monitor tab and the Summary General card's Config file row. A
  Developer-kind Environment (Kernel/bootloader, Bare-metal, UEFI
  development) always keeps its full detail page, Monitor/GDB tab
  included, regardless of the app-wide mode. An existing install with
  no mode saved yet defaults to Development instead of a blind Classic
  default if it already has a Developer-kind Environment. The Summary
  General card's "Guest state (QMP)" row is also removed outright, in
  both modes - the running-state tile row already shows the same value
  as its own "Guest Detail (QMP)" tile.
- Power On and New Environment now show a clear, actionable message
  when the chosen Environment's engine (QEMU or riscv-emu) isn't
  installed or found at its configured path, in both modes - Power On
  refuses outright; New Environment just warns, since the Environment
  can still be configured while the engine install is fixed.
- Real `docs/*.md` guide content - choosing an engine, bare-metal
  workloads, kernel/bootloader workloads, UEFI applications, debugging
  with GDB/lldb, getting started, and installing an OS from an ISO -
  wired to "?" links in both editors: three inline links plus a
  "Guides" box in the Developer editor (the Workload one switches with
  whichever workload type is selected), two in the Classic editor.
  Each link opens its own guide in notepad.exe, with a clear notice
  instead of a crash if the install is somehow missing that file.
- riscv-emu's own guest console now also reconnects after this app
  restarts, the same way a QEMU Environment's console always has
  (`--console-port`, replacing the old stdio-pipe console): a fixed-
  capacity ring buffer (128 KB by default, `--console-buffer-kb`) keeps
  the guest's recent output regardless of whether anyone is connected -
  a newly (re)connected client is replayed the whole buffer before
  switching to live output, so a brief gap recovers what fits in it
  instead of losing everything written during it the way QEMU's own
  equivalent socket does today. See
  [`riscv-emu/README.md`](riscv-emu/README.md)'s own "Console input"
  section and `riscv-emu/src/consolesock.c`'s doc comment for the full
  design. A guest that exits very soon after a client connects (a
  bare-metal ELF smoke test, typically) used to be able to lose some or
  all of its own already-written output: riscv-emu could close the
  socket while the OS still had already-`send()`'d bytes in flight,
  turning the close into a TCP reset instead of a clean end-of-stream -
  confirmed directly, 50/50 isolated runs before the fix, 0/50 after
  (`consolesock_drain_and_close`, a graceful half-close with a short
  bounded wait). `make console-exit-race-test` is the regression test
  for this specifically. A separate case of the same underlying risk:
  a fast-exiting guest whose one real client was simply slow to connect
  (a loaded CI machine, not an error) could lose its entire output even
  with no RST involved at all - the first-client wait riscv-emu already
  had was a fixed 2s budget, not a promise, and the guest would run to
  completion and exit with nobody ever having connected. `--console-wait-ms`
  makes that budget configurable (0 = wait with no timeout at all) -
  UHP.Desktop always passes 0, confirmed directly: 20/20 isolated runs
  with a client connecting 3s late lost the guest's entire output before
  this, 0/20 after. `make console-wait-late-client-test` is the
  regression test for this specifically.
- Every Browse dialog in both editors (Kernel/Initramfs/Elf/Efi/Disk/
  Cdrom/Firmware/UEFI code+vars in Developer; Iso/Disk in Classic; Add
  existing disk on the Storage page) now defaults to "All files" rather
  than its own extension-restricted filter group - an extensionless
  Linux kernel/initramfs (`Image`, `bzImage`, `vmlinuz`, or this
  project's own `riscv-emu/boot/KernelImage`) used to be invisible
  until the user switched the filter by hand. This default alone turned
  out not to be reliable on its own - confirmed directly that Windows'
  own file-dialog backing can silently restore whichever filter a
  person last actually picked for the same filter-string shape, on a
  later run, overriding this app's own default - so the Kernel and
  Initramfs filters additionally list real extensionless names
  directly (`Image`, `bzImage`, `zImage`, `uImage`, `KernelImage`;
  `initramfs`, `initrd`), matched under either filter group.
- A VM's "Last run" header no longer shows "unknown start" after a
  reattach (closing and reopening this app while the VM keeps running)
  followed by a later Shut Down - the real start time is backfilled
  from the OS process's own start time, for both engines. riscv-emu's
  persisted last-run output across a reattach already contains the
  full transcript since boot (its ring buffer, see above); QEMU's does
  not - only output produced after the reattach is kept, for the same
  reason its console can't recover a reattach gap's output at all (see
  the point above).
- **QEMU port forwarding** (host port -> guest port, QEMU's own
  user-mode NAT `hostfwd`) - Classic editor offers 3 fixed presets
  (SSH 2222->22, HTTP 8080->80, RDP 13389->3389, host port editable);
  Developer editor offers a free add/remove table (protocol, host
  address, host port, guest port). A host port already in use by
  another running Environment, or by an unrelated program on this
  machine (an actual trial bind, not just a list check), blocks Power
  On with a clear message; a collision with another Environment's own
  configured rule that is not currently running is only a Save-time
  warning. riscv-emu has no hostfwd equivalent at all - its own NAT
  backend (`src/net.c`) does not implement port forwarding, so this is
  QEMU-only - the Summary tab's own Port forwarding card is hidden
  entirely for a riscv-emu Environment, and the Networking page's own
  new "Port forwarding" column always reads "-" there too. Active rules
  are shown (with copy-to-clipboard) on the Summary tab, and read-only
  on the Networking page.

**Does not work yet:**
- **Networking** page is still a read-only overview (engine, mode,
  guest/gateway address, and - since #67 - each Environment's own port
  forwarding rules, per Environment) - no bridged or custom network
  topologies; editing happens in the Classic/Developer editors
  themselves, not from this page.
- `make gdb-test` (riscv-emu's own GDB stub, differentially verified
  against real QEMU through lldb) is skipped in CI - the choco-
  installed lldb crashes on GitHub's own Windows runner; it runs and
  passes locally. See [`vision/NEXT.md`](vision/NEXT.md).
- VM snapshots and a third engine (roadmap item 5) have not been
  started. UEFI/firmware development on x86_64 (roadmap item 4) is
  done, but Secure Boot itself is untested - "OVMF-SecureBoot" is
  offered as a profile label/default-filename hint only; nothing here
  enrolls or verifies any keys. QEMU's own Windows builds do not
  bundle an OVMF build at all - the Firmware / UEFI template's own
  code/vars fields are usually filled in by hand (Browse), same as any
  other optional path in this app; `UHP/fetch-ovmf.ps1` is
  CI/SelfTest's own way of getting one to test against, not something
  the app downloads on the user's behalf.
- In a UEFI Environment's console, only the arrow keys pass through
  unchanged and Backspace works correctly (translated from the 0x7F
  xterm.js itself sends to the 0x08 this project's own OVMF build's
  console terminal type - VT-UTF8 - actually treats as Backspace, not
  as a forward Delete). Every other special key (Delete, Home, End,
  Insert, PgUp/PgDn, F-keys, Alt+key) is harmlessly dropped instead of
  reaching the guest: VT-UTF8 does not implement most of them at all,
  and a lone, unrecognized ESC byte is treated by the UEFI Shell's own
  line editor as "cancel the current input line", actively wiping out
  whatever was already typed - confirmed directly for Delete/Home/End
  first, then again for Insert, which was not on the first version of
  this fix's list and reproduced the exact same bug. See
  [`vision/NEXT.md`](vision/NEXT.md) for the diagnosis and the
  terminal-type change this does not yet attempt.
- Windows only; a web UI and a CLI are later ideas in the roadmap, not
  yet started.

See [`vision/VISION.md`](vision/VISION.md) for the full roadmap this
status tracks against, and
[`UHP/ARCHITECTURE_AUDIT.md`](UHP/ARCHITECTURE_AUDIT.md)
for a point-in-time (2026-11-13, pre-`IEngine`) architecture audit -
most of its findings are already fixed; see its own note at the top
for which, and where the current equivalent is documented.

## Vision

Where this project is headed: a platform/workload-centric lab for
running anything emulated or virtualized (operating systems, firmware,
kernels/bootloaders, bare-metal/embedded programs), with QEMU and
riscv-emu as two interchangeable engines behind one model rather than
two separate per-engine tools - see [`vision/VISION.md`](vision/VISION.md)
for the full architecture, data model, and the incremental roadmap
(one thin end-to-end slice before breadth, same as everything else in
this project).

## Requirements

- Windows 10/11 (x64).
- [.NET 8 runtime](https://dotnet.microsoft.com/download/dotnet/8.0) to
  run UHP Desktop (the portable release bundle has no other
  prerequisite).
- A QEMU install if you want to run real QEMU Environments -
  `winget install --id SoftwareFreedomConservancy.QEMU -e`, or an
  installer from [qemu.org](https://www.qemu.org/download/#windows) /
  [qemu.weilnetz.de](https://qemu.weilnetz.de/w64/). Not needed at all
  for `riscv-emu` Environments - UHP Desktop works with only those and no QEMU
  install anywhere on the machine.
- To **build** riscv-emu yourself (not required to just run it): a
  portable GCC such as [w64devkit](https://github.com/skeeto/w64devkit)
  for the interpreter itself, and LLVM/clang (for the guest test
  programs riscv-emu's own test suite compiles and runs).

## Quick start - using it

1. Download the latest release's `UHP-Desktop-portable.zip` from this
   repo's [Releases](../../releases) page and extract it anywhere.
2. Run `UHP.Desktop.exe`. No installer, no admin rights needed.
3. Click **+ New Environment**, choose **Kernel / Bootloader**, point it
   at a kernel Image (and optionally an initramfs) - see the note below
   on where to get one - and click **Power On**.
4. The console window that opens is the guest's own UART - type into it
   like a terminal (`Ctrl+C` works, arrow keys work, `Send Ctrl+C` button
   if you'd rather click).

**A heads-up on the guest kernel:** this repo does not commit a riscv64
Linux kernel/initramfs to git (see [`THIRD_PARTY.md`](THIRD_PARTY.md) for
why - GPL source-availability obligations, and no confidently-known
source for the specific binaries used during this project's own early
development). It is fetched instead: run
`riscv-emu/scripts/fetch-guest-images.ps1` (or `.sh`) to download a real,
from-scratch, fully reproducible Buildroot build (Linux 6.18.64 - see
[`THIRD_PARTY.md`](THIRD_PARTY.md) for exactly what it targets and how it
is verified) from this repo's own
[`guest-images-v2`](../../releases/tag/guest-images-v2) release, then
point a new riscv-emu Environment at the `boot/KernelImage` and
`boot/initramfs.cpio.gz` it extracts. The fetch itself needs nothing
extra - a plain HTTPS download, same as any other release asset; the
[GitHub CLI](https://cli.github.com/) (`gh`) is only used as a fallback
if that download fails for some reason (a proxy/firewall blocking
github.com's own release-asset host, for instance). (Real QEMU Environments need
neither - point UHP Desktop at an existing disk image/ISO the same way
any QEMU front end would.)

## Quick start - building it

```sh
# riscv-emu (needs w64devkit's gcc + LLVM's clang on PATH - see SETUP
# notes in riscv-emu/README.md if you don't have these yet)
cd riscv-emu
make                 # builds riscv-emu.exe
make test            # unit test, this emulator only
make compare         # differential: byte-for-byte against real qemu-system-riscv64
make test-all         # the fast suite: unit + differential + integration

# UHP Desktop (needs the .NET 8 SDK)
cd ../UHP
dotnet build UHP.SelfTest/UHP.SelfTest.csproj -c Release
dotnet UHP.SelfTest/bin/Release/net8.0/UHP.SelfTest.dll \
    "C:\Program Files\qemu" "..\riscv-emu"   # exercises both engines, no window needed
dotnet build UHP.Desktop/UHP.Desktop.csproj -c Release   # the WPF app itself
```

See [`riscv-emu/README.md`](riscv-emu/README.md) and
[`UHP/README.md`](UHP/README.md) for everything else -
architecture, every bug found and fixed, and why each design decision was
made. [`UHP/ARCHITECTURE_AUDIT.md`](UHP/ARCHITECTURE_AUDIT.md)
tracks known risks and planned work.

## Reporting bugs

Open an [issue](../../issues/new?template=bug_report.md) - there's a
template that asks for the version/commit, Windows version, and (if
UHP Desktop crashed or misbehaved) the matching file from its own
`logs` folder, which is usually what actually explains what happened.

## License

GPL-3.0 - see [`LICENSE`](LICENSE). Third-party components and their own
licenses are listed in [`THIRD_PARTY.md`](THIRD_PARTY.md).
