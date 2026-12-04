# Next step: roadmap item 5 (a third engine)

Roadmap item 3 (RISC-V bare-metal environment with a GDB stub) is done:
`examples/baremetal-hello` (a tiny freestanding C program), `--elf` in
riscv-emu (loads a real ELF64/EM_RISCV file by its own PT_LOAD program
headers, starts at e_entry in M-mode), a GDB Remote Serial Protocol stub
(`--gdb`/`--gdb-wait`, src/gdbstub.c) verified against real QEMU's own
`-gdb`/`-S` through lldb (`make gdb-test`), and a "Bare-metal / Embedded"
template in UHP wiring `Workload.ElfPath`/`Debug.GdbEnabled` through
`IEngine`/the schema for both engines, no `EngineId` branching.

Roadmap item 4 (UEFI development on x86_64) is done (PR #11):
`examples/uefi-hello` (a minimal UEFI application, no EDK2/gnu-efi -
built with this project's own clang+lld-link targeting
`x86_64-unknown-windows`, the one target where the UEFI x64 calling
convention and CHAR16's 16-bit `wchar_t` both come for free), QEMU's
own `-M q35` + two `-drive if=pflash` for OVMF code/NVRAM, a virtual
FAT boot disk for the "UEFI application" workload (falling back to a
real UEFI Shell, not OVMF's own "no bootable option" screen, when none
is configured - confirmed directly against real QEMU+OVMF), and a
"Firmware / UEFI" template in UHP. Confirmed end-to-end against a real,
sha256-pinned OVMF build (`QemuManager/fetch-ovmf.ps1`,
[rust-osdev/ovmf-prebuilt](https://github.com/rust-osdev/ovmf-prebuilt)) -
QEMU's own Windows builds do not bundle one (confirmed directly: choco's
`qemu` package's `share\` folder has no `OVMF_CODE.fd`/`OVMF_VARS.fd` at
all, only per-NIC option ROMs with "efi" in the name). **Secure Boot
itself is untested** - "OVMF-SecureBoot" is only a profile label and a
default-filename hint (`*.secboot.fd`) today; nothing here enrolls or
verifies any keys, and no SelfTest coverage exists for it specifically -
worth a real pass once there is an actual Secure-Boot-capable OVMF build
and a signed test binary to boot with it.

Next, per vision/VISION.md's own roadmap: item 5, **a third engine** -
validates `IEngine`/the config schema generalize to something genuinely
different from QEMU/riscv-emu, not just two engines that happen to both
already fit the same shape.

## Known open items from QemuManager/ARCHITECTURE_AUDIT.md

Most of that audit's findings are fixed by now (see its own dated note
at the top for the full list, including PR #10's split QMP connect/
command timeout and Recent-Tasks-on-timeout reporting). What it found
that is still genuinely open, carried forward here rather than left
only in that point-in-time document:

- **Networking has no port forwarding, bridge, VLAN, or custom MAC** -
  the Networking page (new) is a read-only overview of the same plain
  NAT/none choice the audit already found; reachable only through
  "Extra arguments," same as before.
- **QMP has no authentication**, and there is still no multi-node/
  web-API layer of any kind - correct and sufficient for today's scope
  (one local user, no network-facing surface at all), not attempted,
  and not planned until a second host or a web UI (see
  [`vision/VISION.md`](VISION.md)'s own "later ideas") is an actual,
  not hypothetical, requirement.
- **Storage has no pool/multi-host concept** - Create/Add/Remove and
  the disk registry (PR #7) cover one engine's own local disks, not
  shared or remote storage.

## Known issue: riscv-emu guest image never mounts /proc or /sys (quarantined test)

[Issue #13](https://github.com/eRkrAtFi/uhp-desktop/issues/13) - the guest
image's `/etc/inittab` (customized for getty autologin) dropped the standard
Buildroot sysinit lines that mount `/proc` and `/sys` before `rcS` runs.
Confirmed directly: `ps`/`ls /sys/class/net` are empty right up until either
is mounted by hand, at which point `eth0`/`udhcpc` both work immediately with
no further waiting - this is why boot-time DHCP (and `/etc/network/nfs_check`'s
`sed /proc/mounts` line) never works, not a riscv-emu network-stack or
udhcpc-retry bug. `QemuManager.SelfTest`'s Scenario 3 ping check is quarantined
(named explicitly, see its own comment) pending a fix - it still runs every
time and surfaces as a labeled KNOWN-FAIL rather than a silent skip. The actual
fix (add the missing `mount` lines to `/etc/inittab`) needs a new guest image
release and is tracked for a future `fix/guest-network` branch targeting
`guest-images-v2`, not done here.

## Known issue: OVMF's own setup/front-page menu renders at a fixed 80x25, terminal has artifacts beyond that

Noticed during PR #11's own manual testing: OVMF's Boot Manager Front
Page (reached once `examples/uefi-hello`'s `hello.efi` returns and BDS
finds no further boot option - expected OVMF behavior, not a bug) draws
at a fixed 80x25 text-mode size. `TerminalControl`'s xterm.js instance
auto-fits (`FitAddon`) to whatever pixel area the WebView2 control
actually has, which is usually larger than exactly 80x25 cells once
the console window is maximized/resized - the extra cells OVMF itself
never draws into show up as uninitialized gray blocks in the bottom-
right. Relevant once a fixed 80x25 terminal size for UEFI Environments
specifically is implemented (planned) - that would also fix this
artifact as a side effect, not just a cosmetic one.

## Known issue: orphaned QEMU processes from a crashed/killed SelfTest run

Found while investigating orphaned processes still running after earlier
SelfTest runs in this same session: `qemu-system-x86_64w.exe -name
selftest-nvram-persist-forcestop`/`-cleanquit` and `-name resettest`
(from the standalone NVRAM-reset scratch test, not SelfTest proper)
survived well past their own test completing, still pointing at their
own `%TEMP%\QemuManagerSelfTestData`/`%TEMP%\ResetTestData-*` directories.
A SelfTest run that throws, is killed by `finish.ps1`'s own
`Invoke-StepWithTimeout`, or is Ctrl+C'd by hand never gets a chance to
reach its own `ForceStop`/cleanup calls, leaving its QEMU child
processes running indefinitely.

**Scope matters here**: a Windows Job Object with `KILL_ON_JOB_CLOSE`,
assigned to each QEMU child process *SelfTest itself starts*, so the
whole job (and every QEMU process in it) dies the moment the SelfTest
process does, for any reason - belongs **only** in
`QemuManager.SelfTest`/the test harness. **Not** in the real app:
`QemuManager.exe`'s own QEMU child processes must survive the app being
closed or crashing - that is the entire point of the TCP chardev socket
console and `TryReattach` (PR #10/#11), which exist specifically so a
VM keeps running and is found again on the next app start. Putting a
Job Object in the real app would silently break that.

## Known issue: `make gdb-test` skips on CI (lldb crashes there)

CI's own choco-installed lldb.exe exits with an access violation
(0xC0000005 - exit code 3221225781, no output at all) every time this
has run on GitHub's windows-latest runner so far - `is_lldb_output_sane`
in scripts/gdb-test.py already catches this and skips cleanly (not a
failure), but the actual register/variable/alignment verification this
test exists for never runs there, only locally. Worth fixing properly
rather than leaving it permanently skipped - options, not yet tried:

- A different/newer lldb build (the one choco's `llvm` package installs
  may simply be broken on that specific runner image - worth pinning a
  specific version or trying a different package/installer).
- Real `gdb` from MSYS2 instead of lldb - a completely different
  client, sidesteps whatever is wrong with this particular lldb.exe
  build entirely, but would need its own command syntax (gdb's own
  batch-mode `-x`/`-batch`, not lldb's `-o`) alongside or instead of the
  existing lldb-based script.
- A minimal custom RSP client (Python, using the exact raw-socket
  framing already prototyped by hand while building src/gdbstub.c -
  send/recv $...#XX packets directly) instead of depending on a real
  debugger binary at all - the most CI-robust option (nothing external
  to crash), at the cost of not being a real end-to-end test of lldb/gdb
  interoperability specifically.
