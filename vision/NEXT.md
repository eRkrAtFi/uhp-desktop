# Next step: roadmap item 5

`refactor/rename-uhp` moved the folders/projects/`.exe`/runtime
identifiers (`%APPDATA%`, `UHP_DATA_DIR`, the single-instance mutex
names) from `QemuManager` to `UHP`. `refactor/rename-namespaces` (done,
PR #21, following it) renamed every C# namespace the same way: `UHP.Core.*`
(was `QemuManager.Models`/`QemuManager.Services`), `UHP.Desktop.*`
(was bare `QemuManager` for the WPF app's own code, `QemuManager.Models`
for its view-model classes - now genuinely `UHP.Desktop.Models`, a
different namespace from `UHP.Core.Models` rather than the same one
shared across both assemblies, so a few files needed an extra `using`
they could previously do without), and `UHP.SelfTest`'s own
`RootNamespace` (it declares no namespace of its own - a top-level-
statements `Program.cs` - so this was cosmetic there).

What the compiler could not have caught, verified directly:
`x:Class`/`xmlns:local` in every `UHP.Desktop/*.xaml` file (a stale one
is a runtime `XamlParseException`, not a build error); the generated
`.g.cs` files' own `pack://` URIs (confirmed they regenerated clean
from the renamed XAML, not assumed); two narrative strings in XAML
comments and one in `UHP.SelfTest/Program.cs` that quoted
`"QemuManager.Models.VmListItem"` as an example of a WPF `ToString()`
fallback (now `"UHP.Desktop.Models.VmListItem"`, the type's real name
post-rename); and that nothing anywhere serializes a type's
`FullName`/`Namespace` as a string (grepped for
`GetType().FullName`/`Type.GetType(...)` repo-wide - none exist, so no
on-disk JSON had a namespace-qualified type name baked into it that
old data could fail to round-trip). The pre-rename brand name itself
(`AppPaths.LegacyAppDataDirName = "QemuManager"`, the legacy
`%APPDATA%\QemuManager` path, mutex names, the migration comments
around them) is a different, intentionally permanent thing - real data
on disk from before `refactor/rename-uhp`, not a namespace - and was
left alone.

Confirmed behavior-preserving: `UHP.SelfTest` - 205 PASS / 0 FAIL / 1
KNOWN-FAIL, unchanged from before the rename - and a real, isolated
launch of the built `UHP.Desktop.exe` (no `XamlParseException` at
startup).

## Roadmap item 5 (a third engine)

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
sha256-pinned OVMF build (`UHP/fetch-ovmf.ps1`,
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

## Known open items from UHP/ARCHITECTURE_AUDIT.md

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
udhcpc-retry bug. `UHP.SelfTest`'s Scenario 3 ping check is quarantined
(named explicitly, see its own comment) pending a fix - it still runs every
time and surfaces as a labeled KNOWN-FAIL rather than a silent skip. The actual
fix (add the missing `mount` lines to `/etc/inittab`) needs a new guest image
release and is tracked for a future `fix/guest-network` branch targeting
`guest-images-v2`, not done here.

**Update, 2026-12-17: this section is stale - the fix already landed**
(`guest-images-v2`, PR #22) - the `eth0 has an IPv4 address within 20s...`
check's own comment in `Program.cs` confirms it: "a plain Check now, no
quarantine." A `finish.ps1` run on `feature/environment-editor` (after
UX-2 PR 4 items 1-3, none of which touch riscv-emu/guest images/
networking at all) still hit this one `False` once - 309 PASS/1 FAIL/
0 SKIP. Read as a timing margin issue (many consecutive QEMU/riscv-emu
SelfTest runs against this same host today, at least 6 full runs
including this one - plausible CPU contention pushing a guest
boot+DHCP sequence past the hard-coded 20s wait once), not a reversion
of the #13 fix or anything caused by the UI work in this PR - a single
retry (same build, same commit, no code change in between) confirmed
this: see this PR's own `finish.ps1` version report for the result.
Worth tightening the margin or retrying inside the check itself in a
future pass, not investigated further here.

**Resolved, 2026-12-30 (#72 triage): the "worth tightening the margin"
follow-up above is the same issue as "Known issue: eth0/DHCP boot-time
timing" below - both closed by `fix/selftest-dhcp` (timeout raised
20s->90s with real data, a WARN added instead of a silent retry). One
residual non-SelfTest-flakiness gap noted there (Buildroot's own
`wait_iface` has no retry if its 15s guest-side deadline is missed) is
a guest-network-reliability item, not data/output loss or test
flakiness - out of #72's scope, left here as a pointer rather than a
separate section.**

## Known issue: short-lived VM UX (Recent Tasks color, missed stop log, Console on Stopped)

**Since 2026-12-11 (UX-1, `feature/console-tab`): fixed, except the
template bullet.** `IEngine.StartAsync` now returns a structured
`StartResult` (`StartOutcome.Started`/`RanToCompletion`/`Failed`) -
Recent Tasks' own Power On row color comes from that, never from a
second, later `IsRunning` check. `DetectUnexpectedStop` now records a
stop that happens while Power On's own action is still in progress
(three-way: exit code 0 -> "Ran to completion", nonzero -> "Exited"/
`Warning`, unknown -> the original "Environment stopped" wording)
instead of dropping it. Console is its own tab, backed by
`LastRunStore` (one JSON file per VM, `AtomicFile`-written) - open
read-only for a Stopped VM showing its last run's output and exit
code, survives an app restart. `examples/uefi-hello`'s `hello.efi` now
calls `RuntimeServices->ResetSystem(EfiResetShutdown, ...)` after the
keypress instead of just returning, so "Press any key to exit" means
an actual `Stopped` VM, SelfTest-covered end to end. **Still open**:
the "Bare-metal / Embedded" template still doesn't hide the need to
know about `-bios none` by hand - not in scope for this PR.

Found while manually testing PR #14's own `-S`/`cont` fix against a real
bare-metal-ELF Environment on QEMU (`examples/baremetal-hello/hello.elf`,
which deliberately halts the whole VM within well under a second via the
`virt` machine's SiFive test-finisher device at `0x00100000`). Pre-existing -
not introduced by PR #14, which fixed a different race one layer down (QMP
connecting before the guest could run at all) - this is a separate, still-open
race one layer up, in `VmService`, planned as its own `fix/short-lived-vm`
branch after v0.7.0, not fixed here:

- **`VmService.StartAsync`'s "Power On" Recent Tasks row can show red
  ("Started." as a Failed row) for a VM that started and ran correctly.**
  `_history.CompleteTask(taskId, IsRunning(vm), message)` decides the row's
  success/color from a *second, later* `IsRunning(vm)` check, not from
  `message` itself - for a guest that finishes in the gap between the
  engine's own `StartAsync` returning and that second check, `IsRunning`
  is already `false` even though `message` still correctly says `"Started."`.
  Fix: the engine should return a structured result (e.g. an enum
  `Started`/`RanToCompletion`/`Failed` plus the message), and Recent Tasks'
  color/status should come from that, never from re-deriving or
  text-matching a message string - exactly the class of bug this same day's
  gate work (PR #14) was busy cleaning up elsewhere.
- **`VmService.DetectUnexpectedStop`'s own `!IsActionInProgress(vm.Id)`
  guard silently drops a stop that happens *during* Power On** - a guest
  that exits while `StartAsync` is still inside its own `TryBeginAction`/
  `EndAction` bracket never gets its "Environment stopped" row at all,
  anywhere. Fix: record it once the action finishes instead of dropping it
  outright (e.g. "Environment ran to completion" with the exit code), not
  only when no action was in progress.
- **Console cannot be opened for a Stopped VM at all**
  (`GetConsoleAvailability` returns `.NotRunning` whenever `!IsRunning`,
  with no distinction between "never ran" and "ran, stopped, and the
  in-memory console buffer still has its last output" - `VmService`'s own
  `_consoleBuffers` comment already says "the guest's last words stay
  readable," but nothing in the UI can reach them for a Stopped VM, and
  the buffer is purely in-memory - gone entirely once the app restarts or
  the VM is later re-started). Fix: let Console open read-only for a
  Stopped VM with buffered output; consider persisting the last run's
  output to a small per-Environment log file in the data dir (size-capped)
  so it survives an app restart too. Natural to pair with the already-
  planned "Start with console attached" option.
- **The "Bare-metal / Embedded" editor template shouldn't require knowing
  about `-bios none`** - manually reproducing it via Kernel Image + Extra
  Arguments (rather than the dedicated Bare-metal ELF field) works, but a
  user should never need to discover that combination by hand. Related
  user feedback captured here: the Environment editor is already getting
  complicated: advanced/rarely-needed fields should be hideable rather
  than always shown.
- **`examples/uefi-hello`'s `hello.efi` should call
  `gRT->ResetSystem(EfiResetShutdown, ...)` after the keypress, not just
  return** - found during PR #11's own manual testing: returning
  `EFI_SUCCESS` with no further boot option just lands OVMF's BDS in its
  own Boot Manager Front Page (expected OVMF behavior, not a bug), not a
  stopped VM - "Press any key to exit" should actually mean exit. Add
  SelfTest coverage for this once fixed: send a keypress (`SendInput`,
  echo-safe - the same `AfterEcho`-style stripping as the NVRAM Shell
  checks, no bare text-matching) and assert `VmState.Stopped`, not just
  that the output appeared.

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

**Since 2026-12-12**: confirmed the same artifact also shows in the
Console tab's own read-only view of a Stopped UEFI VM's last run
(`hello.efi`, QEMU x86_64) - the large gray area is simply whatever
`LastRunInfo.Output` replays into the same auto-fit xterm.js instance,
same cause, same planned fix.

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
`UHP.SelfTest`/the test harness. **Not** in the real app:
`UHP.Desktop.exe`'s own QEMU child processes must survive the app being
closed or crashing - that is the entire point of the TCP chardev socket
console and `TryReattach` (PR #10/#11), which exist specifically so a
VM keeps running and is found again on the next app start. Putting a
Job Object in the real app would silently break that.

## Known issue: publish\data integrity check fails hard on a file locked by the user's own running VM

Found while packaging v0.7.0: `package-portable.ps1`'s own `Get-DataSnapshot`
(and `finish.ps1`/`publish-safely.sh`'s equivalent before/after checksum of
`publish\data`) hashes every file under it before and after `dotnet
publish` to prove the publish step itself never touched real user data
(see CLAUDE.md's own "Real user data" section for why that check exists
at all). It has no exception for a file a *running* Environment has open
exclusively - confirmed directly: a live UEFI Environment's own NVRAM
pflash file (`publish\data\nvram\<id>.fd`) made `Get-FileHash` throw
("being used by another process") partway through hashing, failing the
whole script with no indication of which Environment needs stopping
first. Should instead either skip a locked file with a clear warning (its
own content cannot have been *written* by the publish step either, if
nothing but the already-running QEMU process has it open) or - better -
check upfront, before doing any real work, which Environments are running
and say so plainly ("stop 'uefi-shell' before publishing"), not fail
midway through hashing with a raw exception.

## Known issue: `package-portable.ps1` doesn't clean up stale publish\ files either

Found and fixed for `publish-safely.sh` (refactor/rename-uhp): `dotnet
publish` only ever adds/overwrites files, it never removes one left over
from an earlier build under a different name - confirmed directly,
`QemuManager.exe`/`QemuManager.pdb` (from before the QemuManager -> UHP
rename) survived untouched in `publish\` through every publish since.
`publish-safely.sh` now recycles anything in `publish\` that this exact
build no longer produces (except `data\`, `portable.flag`,
`riscv-emu\`, `qemu\` - all four written only by this same script,
never by `dotnet publish`). `package-portable.ps1` has its own,
separate `dotnet publish` call and its own data-integrity guard (it
does not call `publish-safely.sh`) and so has the identical gap,
unfixed - worth porting the same cleanup there rather than leaving the
two scripts inconsistent.

## Known issue: `release.yml` publishes directly instead of as a draft, with no verification

Found while cutting v0.7.0 by hand: pushing a `v*` tag makes `release.yml`
build its own zip and publish a live GitHub Release immediately, with
`generate_release_notes: true` (an auto-generated PR list, not real
release notes) - the actual v0.7.0 release had to be fixed up after the
fact (notes replaced, asset swapped for a locally-built, hand-verified
zip) because nothing caught either problem before it went live. Should
instead:

- Create the release as a **draft** (`softprops/action-gh-release`'s own
  `draft: true`) - a human reviews and publishes it, not CI.
- The zip CI builds from the tag (fully reproducible, unlike a local
  build that depends on whatever happens to be checked out and installed
  on one machine) should be the **official** artifact, not a local one -
  the workaround used for v0.7.0 (swap in a local zip after the fact)
  should not be the normal path.
- Release notes should come from a file already in the repo (e.g.
  `docs/release-notes/vX.Y.Z.md`, reviewed and merged via its own PR
  before the tag is even pushed), not `generate_release_notes`.
- The workflow itself should verify, before ever publishing anything:
  the exe's own version inside the zip matches the pushed tag (no
  `-dirty`, hash matches), and the zip contains no `data\`/`nvram\`/
  `qemu\` - both checked by hand for v0.7.0, neither automated.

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

## Known issue: UHP.SelfTest has 32 assertions that never call Check() (RESOLVED 2026-12-12, fix/selftest-fake-checks)

**Since 2026-12-12 (`fix/selftest-fake-checks`):** all 32 sites listed
below are now real `Check()` calls, and `KnownPreExistingSites` in the
meta-check (`UHP.SelfTest/Program.cs`) is empty again - the ratchet
reached zero. None of the 32, once actually checked, turned out to be
failing (no expectation was weakened to make any of them pass - see
that branch's own commit message for the full before/after numbers).
The rest of this section is left as the historical record of what was
found and why, not rewritten.

Found while auditing `UHP.SelfTest/Program.cs` for a different, related
problem (silent "skipping" sites not being counted - see
`fix(selftest): every "skipping" site is counted, not silently
invisible`, UX-1). A broader grep for the same output shape as
`Check()`'s own formatting - the literal text `(expected:` appearing
outside any `Check(...)` call - turned up call sites that print
exactly that text via a bare `Console.WriteLine`, but never actually
call `Check()`. A failing assertion at one of these sites prints as
ordinary console text and affects neither `passCount`/`failCount` nor
the exit code - precisely the anti-pattern this file's own top-of-file
comment on `Check()` already warns against, just not actually
eliminated at these sites. The first pass at counting these (reported
live, mid-session) undercounted by anchoring the grep to an exact
`"(expected: True)"`/`"(expected: False)"` closing shape, missing two
sites whose text continues past `True`/`False` before the closing
paren (e.g. `(expected: True, actual elapsed: ...)`,
`(expected: True - i.e. ... is False)`) - the real original total was
36. 4 of those (the `AtomicFile` ones, directly relevant to UX-1's own
`AtomicFile`/`LastRunStore` changes) were converted to real `Check()`
calls in UX-1 itself, with no weakened expectations and no failures
found (`227 PASS / 0 FAIL`, confirmed live). **A new SelfTest meta-check
now gates the remaining 32** so none of them, and no new site like
them, goes unnoticed again (see the entry on `UHP.SelfTest` guards
itself below) - it currently reports all 32 as a known, pre-existing
baseline, not yet a hard failure. The 32 are tracked here for a
dedicated `fix/selftest-fake-checks` branch right after UX-1 - **when
converting them, the expectation must never be weakened to make a
newly-real check pass; a check that starts failing once converted is a
finding to report, not a reason to adjust what it asserts.** Line
numbers below are as of UX-1's own HEAD on `feature/console-tab` and
will drift with further edits - re-grep (the meta-check's own source,
`grep -n "Program.cs"`, prints the exact offending lines directly) and
also remove each fixed site from `KnownPreExistingSites` in that
meta-check once converted, rather than trusting these numbers blindly.

- 1266, 1271, 1280 - `SingleInstanceGuard` holder-acquisition checks
  (3 - one more than first reported, missed by the narrower grep
  above).
- 1980-1993 (8 sites) - UEFI template-defaults / field-visibility
  checks (`IsVisible`/`IsRequiredNow`, `SupportsGracefulShutdown` for
  `UefiApplication`, riscv-emu schema has no `Firmware.UefiProfile`).
- 2020-2029 (5 sites) - Firmware/UEFI template defaults (Architecture/
  MachineType/Workload.Kind/UefiProfile/Debug.Display).
- 2261-2434 (9 sites) - UEFI Shell/console checks: `hello.efi`'s own
  output, NVRAM file creation/survival/reset-deletion, UEFI Shell
  banner/`ver` command output, Ctrl+C no-ill-effect, `TryReattach`
  console reconnection (both the reconnect itself and live output
  flowing again afterward).
- 2587, 2595 - NVRAM persistence full round trips (via `ForceStop` and
  via a clean QMP quit).
- 2749-2798 (4 sites) - Real user data protection checks:
  `RecycleBin.Delete`'s own success and the file actually leaving its
  original path, the deleted file actually present in the Recycle
  Bin's own contents, and `RecycleBin.Delete` on an already-nonexistent
  path still reporting success. Sensitive: these exist specifically to
  prove CLAUDE.md's own "Real user data" deletion guarantees hold.

Also flagged while converting the `AtomicFile` sites, not itself one
of the 32: the Recycle Bin content check's own `catch (Exception ex)`
(~line 2760) swallows *any* exception as a legitimate "Shell.Application
COM not available" skip, not just that specific case - could just as
easily hide a real regression in the reflection calls it wraps. Left
broad for now (now at least counted via `Skip()`, no longer silently
invisible) - narrowing it to the specific COM-unavailable case is a
separate, smaller fix worth doing in the same `fix/selftest-fake-checks`
branch.

## Known issue: a VM child process can die with whatever job object its launcher happens to be in

Investigated 2026-12-11 while chasing a "riscv-emu.exe gone after closing
UHP with no Force Stop row" report. `VmProcessManager`/
`RiscvEmuProcessManager` start the guest via a plain
`Process.Start(psi)` with no `JOB_OBJECT_LIMIT_BREAKAWAY_OK`/
`CREATE_BREAKAWAY_FROM_JOB` request, and neither `UHP.Desktop` nor
`UHP.Core` creates or assigns any Job Object of its own (confirmed via
grep - the only Job Object code in the whole solution is
`UHP.SelfTest/ProcessJobIsolation.cs`, explicitly scoped to
`SelfTest.exe` only, by design - see its own header comment). So the
app itself never kills a running VM when its window closes, on this
branch or on `main` (confirmed via `git diff main...` - neither
`VmProcessManager.cs` nor `RiscvEmuProcessManager.cs`'s process-start
code changed in this phase, no `App.xaml.cs` close/exit handler exists
either).

The actual cause of that specific report was this session's own dev
shell: a sandboxed tool-call PowerShell process is itself placed in a
Job Object by the harness running it, confirmed directly
(`IsProcessInJob` returned `true` for that shell's own PID). Windows
puts every child of a process into its parent's job automatically
unless the child explicitly breaks away - so `UHP.Desktop.exe` and, in
turn, `riscv-emu.exe`, launched via `Start-Process` from that shell,
silently inherited it, and both were gone (confirmed via
`Get-CimInstance Win32_Process`) with no crash, no Force Stop, no exit
event at all explaining it from the app's own side - consistent with
the *shell's* job (not the app) tearing down its whole process tree
independent of whether the app's window was ever closed.

This is a real exposure, not just a dev-shell artifact: *any* launcher
that happens to run `UHP.Desktop.exe` inside its own Job Object (a CI
runner, a sandboxed shell, possibly some session-management tooling)
would take the VM down with it the same way, silently, with nothing in
`tasks.json` to explain it - exactly the failure mode a real user
closing the app is never supposed to see (`VmProcessManager`'s own doc
comments are explicit that a VM must survive the app closing).

Proposed defense (not done in this PR, per explicit instruction): when
starting a VM process (`VmProcessManager.Start`/
`RiscvEmuProcessManager.Start`), request `CREATE_BREAKAWAY_FROM_JOB`
explicitly (`Process.Start` has no direct support for extra creation
flags - needs `CreateProcess` via P/Invoke, or `psi` plus a manual
`SetInformationJobObject`/breakaway check, same low-level territory
`ProcessJobIsolation.cs` already works in). If that fails with
`ERROR_ACCESS_DENIED` (the ambient job forbids breakaway - some jobs
are created with `JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK` deliberately
withheld), fall back to starting the process normally rather than
failing the whole VM start, but log a visible warning that this VM may
not survive the app's own process exiting - so the failure mode
becomes an explained, visible warning instead of a silent, unexplained
disappearance.

**Resolved, 2027-01-01, `fix/vm-job-breakaway` (#72):** both
`VmProcessManager.StartAsync` and `RiscvEmuProcessManager.Start` now
launch the guest through a new `BreakawayProcessLauncher` (raw
`CreateProcessW` P/Invoke, since `Process.Start` has no public API for
creation flags at all) requesting `CREATE_BREAKAWAY_FROM_JOB` exactly as
proposed above. On `ERROR_ACCESS_DENIED`, it falls back to a plain
launch, logs a warning to that VM's own log, and the returned
`StartResult.Message` carries a visible "this VM will NOT survive UHP
being closed" warning (surfaced today via Recent Tasks, the one place
`StartResult.Message` already reaches the UI). `UHP.SelfTest` covers
both the breakaway-succeeds and breakaway-denied paths against a real,
freshly created Job Object (not a simulated one), using a dedicated
`--job-breakaway-helper` sub-process so the check is not at the mercy of
whatever ambient Job Object this repo's own dev/CI shell happens to run
inside. Found and fixed in the same PR: an initial version leaked the
calling process's own (possibly redirected) stdout/stdin handles into
the spawned child via plain `bInheritHandles=true` - fixed with a
`PROC_THREAD_ATTRIBUTE_HANDLE_LIST` restricting inheritance to exactly
the stderr pipe, with a 20s timeout added to the SelfTest check itself
as a tripwire against the same class of bug recurring silently.

## Observation (2027-01-01): UEFI Shell/console `UHP.SelfTest` checks look timing-sensitive under host load - not a `main` regression

While triaging #72 (see above), two back-to-back `UHP.SelfTest` runs
against unmodified `main` failed, both while several other builds/test
runs/PowerShell Job Object checks were running concurrently on the same
machine in the same session:

Run 1 - 572 PASS / 8 FAIL:
- `GetState reaches Stopped once the guest shuts itself down on its own, well after an earlier Shut Down attempt had already timed out - Process.Exited stayed wired the whole time, and nothing here ever called ForceStop`
- `hello.efi's own output appears in the serial console`
- `Live console output flows again through the reconnected (second instance's own) socket`
- `forcestop: variable survives the restart`
- `NVRAM persistence, full round trip via ForceStop (setvar -> stop -> restart -> survives -> Reset -> gone)`
- `cleanquit: variable survives the restart`
- `NVRAM persistence, full round trip via a clean QMP quit (setvar -> stop -> restart -> survives -> Reset -> gone)`
- `UEFI allowlist: Backspace (0x7F -> 0x08) at the end of a line deletes the last character` (actual tail showed the UEFI Shell's own "is not recognized" error text, consistent with a corrupted input line rather than a real Backspace-handling regression)

Run 2 (a "clean" retry, started only after the first run's own process
had exited) - 562 PASS / 13 FAIL: the same `hello.efi`/console-reconnect/
NVRAM-persistence/UEFI-allowlist checks as run 1, plus
`hello.efi's own ResetSystem(EfiResetShutdown) call after the keypress actually stops the VM`,
its exit-code and Recent-Tasks-row checks, `No .efi configured lands in an actual UEFI Shell`,
and a transient `leaked PID` report (that PID had already exited on its
own by the time it was checked again minutes later).

Every failure in both runs is inside the same UEFI Shell/console family,
consistently starting at `hello.efi`'s own console output, with repeated
`IOException: ... forcibly closed by the remote host` / `... I/O
operation has been aborted` on the console socket pump - consistent with
a cascade from one early, timing-sensitive failure rather than 8-13
independent bugs. A third run, immediately after, on the exact same
unmodified `main`, alone, with nothing else running on the machine at
all, passed clean: **582 PASS / 0 FAIL / 0 KNOWN-FAIL / 0 SKIP**, matching
the known-good `c309dfd` baseline exactly. `main` itself is not regressed -
but the UEFI Shell/console scenarios are evidently sensitive to host load
in a way nothing else in this suite is, which is worth understanding
properly rather than re-proving "it's just load" by hand every time it
happens again. See issue #73. Not investigated further here - #72 (above)
was the priority.

## Incident (2026-12-20): 4 orphaned riscv-emu.exe processes found running, from Claude's own ad-hoc manual testing, not from any test script

Found while trying to locally rebuild `riscv-emu.exe` for the Linux CI
port (`ci/riscv-emu-linux`): the rebuild failed with "Permission
denied" because 4 `riscv-emu.exe` processes (PIDs confirmed via
`Get-CimInstance Win32_Process`, started between 16:43 and 18:24 that
day) still had the file open. All 4 were `--gdb <port> --net --mem
2147483648 --max 18446744073709551615` invocations against
`examples/baremetal-hello/hello.elf` - three against the repo's own
copy, one against a path under this session's own scratchpad directory
(`.../scratchpad/Môj Projekt/Testovací účet/hello.elf`) - unambiguously
Claude's own manual GDB-attach verification runs from earlier the same
day (the GDB card layout fix, `fix/gdb-attach-while-running`), not
anything from `UHP.SelfTest`, `make test`/`test-all`, or
`scripts/gdb-test.py` (none of those pass `--net`/`--mem
2147483648`/an unbounded `--max`, and `gdb-test.py`'s own scenario
never even reaches a long-running wait). All 4 parents had already
exited (`ParentAlive=False`) by the time this was investigated - the
launching shell session ended, but nothing stopped the child.

This is **not** `ProcessJobIsolation`/the Job Object mechanism failing
- that class only wraps processes `UHP.SelfTest.exe` itself launches
(see its own header comment and the "Known issue" entry above this
one), and none of these 4 were launched by SelfTest at all. It is also
not the opposite problem documented just above (a VM inheriting its
launcher's own Job Object and dying with it) - plain Windows child
processes do the opposite by default: they outlive a parent that exits
normally, with nothing to ever stop them, unless something explicitly
ties their lifetimes together. This is a session-hygiene gap in how
Claude does ad-hoc manual verification: a `riscv-emu.exe` (or
`qemu-system-*.exe`) started directly from a shell for a one-off check
- not through a script that owns its own cleanup - needs to be killed
by PID explicitly once that check is done, every time, rather than
left for the shell session itself to (not) clean up. No code fix
applies here; this is a note for how future sessions should run manual
checks, not a product bug.

## Incident (2027-01-01): UHP.Desktop.exe froze permanently on launch whenever a previous run's own console-mode Environment was still running - fixed in `fix/qmp-reattach-ui-deadlock`

Found live, via a real user report: after closing UHP with the QEMU
"Kernel / bootloader" Environment (console mode) still running (able to
survive its own app instance thanks to #72's own Job Object breakaway
fix), relaunching UHP never opened a window at all - `UHP.Desktop.exe`
sat at 0% CPU, `MainWindowHandle == 0`, forever. Reproduced twice in a
row on the user's own machine (two separate PIDs, killed by explicit
consent each time), and confirmed definitively via a `dotnet-dump`
capture's own `clrstack`: the UI thread was blocked inside
`VmProcessManager.TryReattach`, in
`QmpClient.IsChardevConnectedAsync(...).GetAwaiter().GetResult()` - a
call with no timeout at all, made directly from `MainWindow`'s own
constructor (`LoadVms -> VmService.LoadAll -> TryReattach`), before
WPF's own message loop is running independently. `QmpClient`'s own
internal `await`s had no `ConfigureAwait(false)` anywhere, so every one
of them captured the UI thread's own `DispatcherSynchronizationContext`
by default - once that continuation needed to resume, it needed the
very thread already blocked waiting for it: a textbook sync-over-async
deadlock, not merely a slow startup.

`git blame` confirmed the exact offending line already existed on
`main` (commit `0148044`, 2026-12-30, PR #85) - **not** something #72's
own breakaway work introduced. What breakaway actually did was turn "a
VM process still alive when a later UHP instance starts" from a rare
crash-recovery edge case into an everyday occurrence, exercising this
already-broken reattach path for the first time under completely
normal use. Independently reproduced byte-for-byte against a clean
`main` checkout too (a throwaway harness started a real QEMU console VM
and exited without it, then a hidden `UHP.Desktop.exe` from each of
`main` and `fix/vm-job-breakaway` froze identically against it).

Fixed in `fix/qmp-reattach-ui-deadlock`: `TryReattach` now returns as
soon as the OS process itself is confirmed alive, never waiting on the
console/QMP confirmation - that work moved into a fire-and-forget
background task with its own bounded timeout, logging a WARNING and
leaving the Environment "Running, console unavailable" if QEMU never
responds, rather than ever blocking startup on it. `ConfigureAwait(false)`
was also added throughout `UHP.Core` as standard library-code practice.
A new `UHP.SelfTest` check simulates a WPF-like UI thread (a minimal
single-threaded `SynchronizationContext` stand-in) calling `TryReattach`
directly. Routes the persisted QMP port through a `DelayingTcpProxy`
that deliberately holds every reply for a fixed delay (a bare
`Task.Delay` inserted into the code under test was tried first and
found unreliable - a fast loopback round trip can complete inline often
enough to dodge the race entirely, which this check's own first version
did against reverted, pre-fix code) and asserts `TryReattach` returns
within 500ms - comfortably above near-instant fixed-code completion and
with a multi-second margin below the ~2s every pre-fix variant is
structurally unable to beat, so a future regression fails loudly and
reliably instead of possibly passing by luck or hanging CI.

## Known issue: riscv-emu's console cannot survive a reattach (unlike QEMU's)

`RiscvEmuProcessManager` talks to the guest over the child process's own
stdio pipes (`RedirectStandardInput/Output/Error` in `Start`) - those
pipe handles belong to whichever app instance actually called
`Process.Start`, and there is no OS mechanism for a later, unrelated
process to obtain them by PID alone. `TryReattach` picks the process
back up for state/stats purposes, but its console is permanently dark
for that run - `ConsoleAvailability.NoLiveConsole` (new, this PR) makes
the Console tab say so explicitly instead of showing an empty terminal
that looks broken.

`VmProcessManager`'s own QEMU console does not have this problem: PR
#11 moved it onto a local TCP socket (`ConsolePort`), and `TryReattach`
there just opens a fresh client connection to the same port - confirmed
working end-to-end (uefi-shell, reconnect after an app restart).

Fix direction for riscv-emu, not done in this PR: give it the same
kind of socket-based console - e.g. launch it with
`--serial tcp:127.0.0.1:<port>` (or equivalent) instead of
stdio-redirected pipes, so `TryReattach` can reconnect a fresh client
the same way QEMU's already does, and `NoLiveConsole` becomes
unreachable for this engine too.

**Fix plan (#72 triage, 2026-12-30), approved: `feature/riscv-emu-console-socket`.**
riscv-emu already has a precedent for exactly this - `gdbstub.c`'s own
accept/poll loop and `sockcompat.h` (already Windows+Linux, already
exercised by the `emulator-linux` CI job) - a console listener mirrors
that, single-client/sequential-reattach, not true multi-client
fan-out (neither QEMU's own reconnect path nor the GDB stub support
concurrent clients either). Decided design: a ring buffer in riscv-emu
(configurable, e.g. last 64-256 KB) - a newly-attached client gets the
buffer replayed first, then live output; the write side is
non-blocking (oldest buffered bytes overwritten under a slow/absent
client, never a guest stall). Explicitly NOT QEMU parity (which simply
drops output while no client is attached) and NOT a dual-write to
stdout/an engine log - document both the buffer's own size limit and
that QEMU's existing behavior is more lossy than riscv-emu's will be
once this lands.

## Known issue: `UHP_SELFTEST_PAUSE_AT` blocks forever with no loud warning or timeout

`UHP.SelfTest/Program.cs` (~line 225, PR #23, already on `main`): when
`UHP_SELFTEST_PAUSE_AT=both-engines-running` is set, SelfTest prints one
`Console.WriteLine` and then blocks forever (`while (true) { await
Task.Delay(1000); }`), by design - an external script is meant to
force-kill the whole process while both engines are confirmed alive,
to check `KILL_ON_JOB_CLOSE` took both children down with it. Left set
by accident (a stray environment variable from a prior manual run,
inherited by a later `finish.ps1`/CI invocation that was never meant
to pause), this hangs that run forever with nothing louder than a
single line of console text scrolled past - no distinct warning, no
self-timeout. Not fixed here, tracked only. Fix direction: a loud,
repeated warning (not a single `Console.WriteLine`) plus a bounded own
wait (e.g. a `WaitUntilAsync`-style loop with a timeout that fails the
check instead of hanging) so an accidentally-set variable produces a
clear, fast failure instead of an indefinite hang.

**Fix plan (#72 triage, 2026-12-30): closed by PR (d) in the Phase 2
plan** (`fix/selftest-flakes-and-stop-detection`) - the bounded
timeout + loud repeated warning described above, nothing more.

**Resolved, 2026-12-30, PR (d).** The old `while (true) { await
Task.Delay(1000); }` is now a 60s bounded wait (generous for
`verify-job-object-kill.ps1`'s own intended use, which force-kills
this process within a second or two of reading the PID file written
just above) with a loud, repeated `Console.WriteLine` every 5s
(countdown + a pointer to this file) instead of one line scrolled past
once. If the 60s elapses without being force-killed from outside, a
new `Check(false, ...)` call fails that specific check loudly - naming
exactly what happened - instead of hanging the whole run forever, then
falls through to this scenario's own normal cleanup.

## Known issue: WebView2CompositionControl tried and reverted - no measurable benefit once Console moved out of the ScrollViewer

UX-1 tried swapping `TerminalControl.xaml`'s `wv2:WebView2` for
`wv2:WebView2CompositionControl` (needs `net8.0-windows10.0.17763.0`,
not plain `net8.0-windows` - a WinRT-backed control), reasoning that
its DirectComposition/Visual-layer rendering would avoid WebView2's
whole class of HWND-airspace issue generally, not just the one bug
actually seen (Console painting over Recent Tasks while the page
scrolled - already fixed by moving Console into its own tab, outside
any `ScrollViewer`, so it is never a sibling of a scrolling panel at
all any more). Measured under an output flood (`dmesg; seq 1 200000`
over a live riscv-emu Linux console, host-side `UHP.Desktop.exe` +
`msedgewebview2.exe` combined CPU, 25 s sampling window):

| Variant | UHP.Desktop.exe | WebView2 (all procs) | Combined | Input latency |
|---|---|---|---|---|
| WebView2CompositionControl | 22.9% | 34.2% | 57.1% | instant, snappy |
| Plain WebView2 | 19.1% | 33.2% | 52.2% | instant, snappy |

Plain `WebView2` used *less* combined CPU, not more, and input latency
was indistinguishable between the two. Kept plain `WebView2`
(`TerminalControl.xaml`, reverted) - no measured benefit remained once
the real airspace bug already had its own, separate fix, and
Composition costs a WinRT-versioned TFM (`net8.0-windows10.0.17763.0`
instead of plain `net8.0-windows`: ~23 MB larger self-contained `.exe`,
~6 MB larger portable zip) for no upside this app actually needs. Worth
revisiting only if a *new*, still-unfixed airspace symptom turns up
somewhere Console's own tab restructuring doesn't reach.

## Open item: UEFI terminal type TtyTerm (Option A)

`VmProcessManager.SendInput`'s own UEFI escape-sequence allowlist (PR
#20, see `AllowedUefiEscapeSequences`/`IsUefiProfile`'s own remarks) is
a workaround for this project's OVMF build defaulting its console to
the `VT-UTF8` terminal type, which does not support Delete/Home/End/
Insert at all (ESC itself cancels the UEFI Shell's current input line
the moment one of those sequences starts). Switching OVMF's own console
terminal type to `TTY Terminal` instead - which does not have this
limitation - would fix the underlying cause rather than filtering
around it; not yet attempted end-to-end.

What is already known:
- Not settable through `fw_cfg` - OVMF's console terminal type is
  decided by firmware PCDs at OVMF's own build time, not something QEMU
  can override from outside at VM start.
- Reachable at runtime through OVMF's own UI: the UEFI Shell's `exit`
  command returns to the Boot Manager, and from there Boot Maintenance
  Manager -> Console -> Console Output Device / Console Input Device
  lets a human pick "TTY Terminal" instead of the default "VT-UTF8" -
  confirmed reachable this way, not yet confirmed to stick.
- A pristine `vars.fd` (before any boot) has no `ConIn`/`ConOut`
  variables at all - they are created fresh on the VM's first real boot,
  defaulting to `VT-UTF8`, not read from some pre-set default baked
  into the pflash image itself.
- Until this is actually verified end-to-end, the allowlist from PR #20
  stays the real, in-place fix - this is tracked as something to try
  instead, not a replacement already in progress.

What still needs verifying before this could replace the allowlist:
- Whether a "TTY Terminal" choice, once made through Boot Maintenance
  Manager, actually persists in `ConIn`/`ConOut` across more than one
  restart (NVRAM variables can be scoped non-volatile or volatile per
  variable - nothing here has confirmed which one OVMF uses for these
  two specifically) - test by setting it, rebooting twice, and checking
  it is still `TTY Terminal` on the third boot, not just the one
  immediately after the change.
- Whether OVMF's own BDS silently re-adds `VT-UTF8` back on some later
  boot path (e.g. a fresh boot option, a firmware update, a path that
  re-runs the same first-boot default-creation logic the pristine-
  `vars.fd` case above goes through) rather than only ever appending to
  whatever is already there.

## Open item (UX-2): "Treat LF as CRLF" toggle for bare-metal consoles

Found and fixed directly in `examples/baremetal-hello/hello.c` (its own
`putc_` now translates `\n` to `\r\n` before writing to the UART,
2026-12-12) - a bare-metal guest with no tty layer at all has nothing
underneath it doing the `onlcr`-style translation a real OS's own tty
subsystem normally does on the way out, so a lone `\n` moves the
terminal down a line without returning to column 0 ("staircasing").
`examples/uefi-hello`'s own `hello.c` was checked too and already sends
`\r\n` explicitly - not affected.

Fixing it in the example program's own source works for a program this
project ships, but not for an arbitrary bare-metal/embedded guest
someone else points a UEFI/bare-metal-ELF Environment at - for that
case, UX-2's own planned Settings tab (see `vision/UX-PLAN.md`) should
offer a per-Environment Debug-section toggle, "Treat LF as CRLF",
defaulting off, that drives xterm.js's own `convertEol` option on
`TerminalControl`'s instance for that VM - the same kind of per-guest
accommodation `DebugConfiguration.EnterSends` already is for the input
direction. Not implemented yet - UX-2 has not started.

## Open item (UX-2): show the app-trash's own size on the Storage page

`fix/recycle-bin-verify` added `AppPaths.TrashDir`
(`AppDataDir\.uhp-trash\<date>\...`) and a disk image's own local
`<folder>\.uhp-trash\<date>\...`, as `RecycleBin.Delete`'s fallback
whenever the real Windows Recycle Bin is not usable or cannot be
confirmed to have worked (see `RecycleBin.cs`'s own remarks) - fully
recoverable, but invisible anywhere in the UI today: nothing shows its
size, and there is no in-app way to open or empty it (only Explorer,
by hand, navigating to a hidden-by-convention `.uhp-trash` folder
nobody is told exists).

UX-2's own planned Storage page (see `vision/UX-PLAN.md`) should add a
small "App trash" row/card there: total size across every
`AppPaths.TrashDir\<date>\` folder plus every disk's own local
`<folder>\.uhp-trash\<date>\` this app knows about (the Disk Registry's
own `DiskRegistryStore.LoadAll`, same set the rest of the Storage page
already works from), with two buttons - "Open" (reveals
`AppPaths.TrashDir` in Explorer, same mechanism any other "reveal in
Explorer" action in this app already uses) and "Empty" (permanently
deletes every dated subfolder under it, after a confirmation - this
really is gone outright afterward, no Recycle Bin for the Recycle Bin's
own fallback). Not implemented yet - UX-2 has not started.

**Resolved (2026-12-21, `feat/ux-3-polish`):** implemented as planned
above - the Storage page's own "App trash" card shows the combined size
across `AppPaths.TrashDir` and every disk's own local `.uhp-trash`
folder, with "Open" and "Empty" buttons (`MainWindow.xaml`'s
`AppTrashCard`/`AppTrashSizeText`/`OpenAppTrashButton`/
`EmptyAppTrashButton`).

## Open item (UX-2): unify how opening a VM's detail/console works between the tree and the main table

Found manually (not in any automated check) while using the app after
PR #30: a click in the left Navigator tree opens that VM's detail page
(`NavigatorTree_SelectedItemChanged` - `MainWindow.xaml.cs`); a click
on a row in the main list/table only selects it
(`VmList_SelectionChanged` only calls `RefreshToolbarState`, nothing
opens) - the detail page has to be reached a different way from there.
Power On then behaves differently depending on which of the two is
"current": from the table with no detail page open for that VM,
Power On auto-opens a *separate* `ConsoleWindow` (`StartButton_Click`'s
own "no detail page open for this VM" branch, see PR #25's own
remarks); with the detail page already open (reached via the tree),
Power On does nothing extra - the Console tab already attached to
that VM shows the new run automatically. Confusing for a user who
does not already know this split exists: the same action (Power On)
visibly does something different (a popped-out window vs. a tab
already on screen) depending on which part of the UI was clicked
first, and it is not obvious why.

Not fixed yet - a real UX decision, not a one-line bug. Worth
considering for UX-2 (`vision/UX-PLAN.md`): the two most direct options
are (a) make a single click in the main table also open the detail
page, same as the tree (so a double-click is free to mean something
else, e.g. "Power On", a more familiar file-manager-like convention),
or (b) keep single-click-to-select in the table but make double-click
open the detail page - either way, the console should then always end
up in one predictable place (the Console tab) rather than sometimes a
tab and sometimes a separate pop-out window depending on which part of
the UI the user happened to click through. `ConsoleWindow`'s own pop
-out button (`MainWindow.ConsolePopOutButton_Click`) already proves a
separate window is still wanted as an explicit, deliberate choice - the
problem is only that Power On today picks between the two implicitly,
based on which widget was clicked, not based on anything the user
actually chose.

**Resolved (2026-12-16, `fix/vm-list-navigation`, UX-2's own PR 1):**
double-click in the main table opening the detail page (option (b)
above) turned out to already be in place since before PR #19, just
never reflected here. The remaining half - Power On picking between a
separate window and the existing tab depending on which part of the UI
was clicked - is fixed by removing the auto-open entirely: Power On
never opens a console window on its own any more, from either the list
or the detail page. The Console button/context-menu item is now the
one way to reach it from the list - it opens the detail page (the same
`OpenDetailPageFor` helper double-click already used) with the Console
tab selected, instead of popping a separate `ConsoleWindow`.
`ConsolePopOutButton` (the Console tab's own "Pop out" button) is
unchanged - still the one deliberate way to get a second, separate
window once already on that tab.

## Known issue: a one-off flake in the riscv-emu-vs-QEMU UART-matching SelfTest check

Observed 2026-12-12 while running `UHP.SelfTest` directly (not via
`finish.ps1`/CI) to verify an unrelated change
(`fix/console-window-stopped`, PR #30's follow-up). Branch tip at the
time was `main`'s `b3146b1` (PR #29's chardev-accept-before-`cont` fix
already merged and included) with only uncommitted, unrelated WPF/
`VmService`-guard-clause edits layered on top - neither of which
touches console capture, the pump, or process-exit handling at all, so
this is attributable to `b3146b1` itself, not to anything in this
session's own uncommitted changes.

Exact failing line:

```
UART output matches between riscv-emu and QEMU (riscv-emu's own buffer ends with QEMU's pure UART output, both actually non-empty and real): False (expected: True)
```

Both sides' own banner check passed (`riscv-emu UART output actually
contains the program's own banner`/`QEMU UART output actually contains
the program's own banner` were both `True`) - this was not an empty-
output false match (the exact failure mode a comment right above this
check already guards against by requiring both banners first). The
printed logs (both sides go through the same
`.Replace("\n", "\\n").Replace("\r", "")` before printing, so CR/LF
differences do not show up in the text itself) were:

- riscv-emu: `...count=3\ncount=4\n` - ends with an escaped `\n` after
  the final `count=4` line.
- QEMU: `...count=3\ncount=4` - no trailing newline at all after the
  final `count=4` line.

**QEMU's side had the incomplete output** - missing exactly the final
line terminator after the guest's last line, while riscv-emu's own
capture of the same binary had it. An immediate rerun, no code changes,
passed clean (`245 PASS / 0 FAIL`). Not reproduced a second time since.
Looks like the same general bug class this project has spent several
PRs on this session (QEMU console output capture racing against a
short-lived guest's own exit/final write) but evidently not fully
closed by PR #28/#29 - those fixed the pump-vs-exit-state-visibility
race and the chardev-accept-before-`cont` race specifically, not
necessarily every way the tail end of a very short run's output can
still be clipped. Flagged here for whoever investigates next; not
chased further in this session since it has not reproduced again and
is outside the scope of the branches that found it.

**#72 triage, 2026-12-30: this is QEMU's own console-capture path, not
riscv-emu's stdout/stderr interleave bug below - PR (d) in the Phase 2
plan does not touch this one.** Not reproduced since first seen
(2026-12-12). Fix plan: re-run this specific check under the stress
pass (PR (e), `test/stress-flaky-checks`); if it still does not
reproduce there, record "not reproduced, monitoring" as this item's
own closing note per #72's own allowed resolution rather than leaving
it open indefinitely with no evidence either way.

**Resolved, 2026-12-30 (#72 triage, PR (e) - see the new "Stress run"
section below for the full 6-run result): did not reproduce.** This
exact check (`UART output matches between riscv-emu and QEMU`) passed
clean in all 6 stress runs. Recorded as "not reproduced, monitoring"
per this item's own stated closing plan - not chased further.

## Stress run (2026-12-30, #72 triage, PR (e)): 6x full UHP.SelfTest, one real bug found - already fixed by #87

Ran `UHP/scripts/stress-selftest-loop.ps1` (6 consecutive full
`UHP.SelfTest` runs against an already-published Release DLL, no
rebuild in between) against `main @ 0148044` - deliberately *before*
#87/#88/#89 (the three #72-triage fixes that landed afterward), so this
run's own failures are evidence of what #72 was asking to find, not of
anything already fixed by the time it ran.

**Result: 5/6 runs clean (539 PASS / 0 FAIL each). Run 3 of 6: 535 PASS
/ 4 FAIL.** All 4 failures were the exact same root cause, in the same
scenario ("Bare-metal ELF Environment... UART output matches"):
riscv-emu's own captured UART output for `examples/baremetal-hello`
was truncated to a single byte (`"h"`) instead of the full
`"hello from bare-metal RISC-V\ncount=0\n...count=4\n"` banner. This is
exactly the TCP-RST-on-guest-exit bug #87 fixed
(`consolesock_drain_and_close`) - the same guest, the same truncation
shape (a partial prefix, not garbage or an exception), confirmed
separately and far more thoroughly by #87's own dedicated regression
test (`console-exit-race-test.py`, 50/50 reproducible in isolation
before the fix, 0/50 after). This stress run's own 1-in-6 rate is
consistent with that same race, just hit far less often here because
each `UHP.SelfTest` run only exercises this exact guest/console
sequence a handful of times rather than 50 in a row.

**No other regressions, flakes, or new failures of any kind across all
6 runs** - in particular the existing "QEMU own console-capture" item
above did not reproduce (see its own updated note).

**Correction:** an earlier version of this section also claimed the
"console client superseded by a new connection" path (#87's own
eviction fix) was "exercised cleanly" by this stress run. That is
wrong on two counts: this run was against `main @ 0148044`, *before*
#87 was merged, so it could not have exercised that fix at all; and
more precisely, the data-loss-on-eviction scenario #87's `shutdown()`
change guards against was never actually reproduced as a failure,
before or after the fix - it is a defensive change, not one proven to
fix an observed bug. `console-supersede-test.py` is a smoke test (the
evicted client gets a clean EOF) rather than a discriminating
regression test (it does not fail without the fix either). See
https://github.com/eRkrAtFi/uhp-desktop/issues/72#issuecomment-8233325195
for the same correction posted on the issue itself.

#88 (stale `publish\riscv-emu\riscv-emu.exe` never refreshed by
`finish.ps1`) was found during #87's own manual UI test (an isolated
test instance's `RiscvEmuDir` pointed at a stale build missing
`--console-port` entirely). #89 (`--console-wait-ms`, a fast-exiting
guest losing output if its one real client took longer than a fixed
2000ms to connect at all) was found separately, via a CI flake
investigation during #88's own review. Neither was found by this
local stress run - but both are part of the same #72 triage effort and
are now merged too. (A first version of this paragraph conflated the
two discoveries, attributing #88 to the same CI-flake investigation
that actually found #89 - corrected here, 2026-12-31.) One correction
along the way, for the record: an earlier comment on #72
(https://github.com/eRkrAtFi/uhp-desktop/issues/72#issuecomment-8229942231)
incorrectly claimed there was no first-client wait at all; corrected in
a follow-up reply
(https://github.com/eRkrAtFi/uhp-desktop/issues/72#issuecomment-8231124271)
once `consolesock_wait_for_client`'s own pre-existing (if too rigid)
2000ms wait was actually read, with the real, more precise gap (fixed,
non-configurable) identified instead.

**#72's own "no known data-loss or output-loss bugs; no flaky SelfTest
checks" goal: nothing further found by this stress pass that #87/#88/#89
do not already cover.** `stress-selftest-loop.ps1` itself is kept in
`UHP/scripts/` as a reusable tool for the next time this kind of pass
is worth running again - see this file's own top comment for usage; its
own raw per-run output is not committed (large, timestamped, and
specific to one run - this section already carries everything from it
that is worth keeping).

## Known issue: QEMU bare-metal ELF repeat-run check lost one full run's console output (CI only, 4/5) - likely a real product bug, not "wait and see if it repeats"

Observed 2026-12-19, CI's `app` job on PR #44 (`fix/gdb-attach-while-
running`, commit `fb0c2be` - a pure WPF/XAML + `UHP.SelfTest`
DHCP-timeout change, nothing anywhere near `VmProcessManager`/console
capture, ruling that commit out directly):
<https://github.com/eRkrAtFi/uhp-desktop/actions/runs/50544708812/job/155960256036>.
Superseded by a clean fresh CI run once the branch was rebased (not a
retry of the same commit - a brand-new commit, `71a8fe4`), so this did
not block that PR, but the underlying issue it exposed is still real
and unfixed.

Exact failing lines (the `repeatRuns = 5` loop in `UHP.SelfTest/
Program.cs`, guarding PR #28/#29's QMP-cont and chardev-accept races):

```
QEMU bare-metal ELF produced full UART output in all 5 consecutive runs: False (expected: True (actual: 4/5))
QEMU bare-metal ELF's persisted last-run Output (not just the live buffer) contains the program's own banner in all 5 consecutive runs: False (expected: True (actual: 4/5))
QEMU bare-metal ELF's persisted last-run Output contains the loop's final 'count=4' line in all 5 consecutive runs: False (expected: True (actual: 4/5))
```

**All three checks moved together at 4/5** - the live console buffer
(`GetConsoleBuffer`) AND the persisted last-run snapshot both missed
the SAME one run's output entirely, not just its trailing line the way
the "one-off flake" and "stderr diagnostics interleave" issues above
and below this one do. That distinction matters: this looks like one
run's output was lost in full, not clipped or reordered.

**What the current instrumentation cannot tell us, and why**: which of
the 5 runs failed, or whether the affected run's console pump saw 0
bytes or something-but-not-everything. `VmProcessManager.
OnProcessExited` already logs the exact pump-wait time for every run
("console pump finished N ms after the process exited" /"...did not
finish within N ms...", see its own long comment) - but only to
`EngineLogService`'s own per-VM log file under the isolated test data
dir, which this CI job does not upload as an artifact (unlike riscv-
emu's own `fs_compare_last_run`, uploaded on failure by `ci.yml`'s
`emulator` job) - and the runner that produced this one is already
gone, so that data is unrecoverable for this specific occurrence.

**Investigation performed (2026-12-19, read-only - no code changes, no
new test runs, per explicit instruction), to rule out regressions in
what is already fixed, before looking for something new**:

- Re-read `VmProcessManager.StartAsync`'s chardev-accept-before-`cont`
  gate (confirms via QMP's own `query-chardev` that QEMU's side has
  actually `accept()`-ed the console connection before `cont` is ever
  sent, not just that this client's own `ConnectAsync` succeeded) -
  present and correctly ordered, lines ~500-560.
- Re-read `OnProcessExited`'s pump-vs-state-flip fix (`BeforeStopped`,
  which `LastRunStore.Save` subscribes to, fires - synchronously, no
  await in between - strictly before the `VmRunState.Stopped` flip a
  poller could observe) - present and correctly ordered, lines
  ~853-967.
- Checked a question neither existing fix comment addresses directly:
  whether `GetConsoleBuffer` (the LIVE buffer, which `uartBannerHits`
  above actually reads, not just the persisted snapshot) could still
  lag behind the pump's own completion even with the above fix in
  place. It cannot: `VmService.AppendToConsoleBuffer` is the only
  `OutputReceived` subscriber feeding it, and `PumpAsync` invokes
  `OutputReceived` synchronously, inline, on every chunk, before ever
  looping back to `ReadAsync` again - so every byte the pump task ever
  reads is already in the live buffer by the time `OnProcessExited`'s
  bounded `await` on that same pump task returns. Both read paths are
  equally protected by the existing fix; this session found no gap in
  it.
- Checked port allocation (`GetFreeTcpPort`: probe a free ephemeral
  port, release it, hand the number to QEMU's own `-chardev`/`-qmp`
  args) for a TOCTOU port-reuse race across the loop's own ~600ms-
  spaced iterations - a real possible flake class in general, but set
  aside here as the likely cause: it would most plausibly surface as an
  outright bind/connect failure (QEMU failing to start, or this app's
  own `consoleAccepted`/QMP-connect retries timing out), not silent
  content loss from an otherwise cleanly-completed run.
- Confirmed no `TryReattach` happens inside this test's own loop (every
  iteration starts a fresh `EnvironmentConfig`/process/ports) - ruling
  out the "disconnect and reconnect" class of race for this specific
  code path.

**Conclusion so far**: every *previously identified and fixed* race in
this path is still correctly fixed - this is not a regression in #28/
#29/fix/last-run-before-stopped. Since the live buffer lost the data
too (not just the persisted file), the affected run's pump read
nothing useful at all, which points outside this app's own C# code:
most likely QEMU's own host-side emulated-UART-to-chardev-socket flush
not completing before its own process exits - a guest fast enough to
finish in well under a second, on a CI runner's own shared/loaded
scheduler, could plausibly starve QEMU's own event loop from ever
handing its already-"written" serial bytes to the kernel socket send
buffer before the process tears itself down. If that is what is
happening, no amount of waiting on this app's own side (the pump is
already bounded-awaited, already confirmed to have drained everything
it was ever given) can recover bytes QEMU itself never handed to the
socket in the first place - a real product-level gap in the already-
two-PRs-deep console-capture-correctness work, not "the SelfTest is
just flaky."

**Update, same day, re-reading this same CI run's own full log (not a
new test run) - found which run it actually was**: `VmProcessManager.
OnProcessExited` already logs the real per-run console-pump-wait time,
and (since `EngineLogService.AppendLine` also always writes to
`Console.Error`) it was already sitting in this exact CI job's own raw
log the whole time - this session's earlier read of that log just
hadn't searched for it yet. Cross-referencing those lines' own
timestamps against the "QEMU run N/5" timestamps:

```
22:00:15.3416769 VmProcessManager.OnProcessExited: console pump finished 0 ms after the process exited.   <- run 1
22:00:15.9518803 VmProcessManager.OnProcessExited: console pump finished 0 ms after the process exited.   <- run 2
22:00:16.5752819 VmProcessManager.OnProcessExited: console pump finished 0 ms after the process exited.   <- run 3
22:00:17.1852089 VmProcessManager.OnProcessExited: console pump finished 0 ms after the process exited.   <- run 4
22:00:17.8138919 VmProcessManager.OnProcessExited: console pump finished 50 ms after the process exited.  <- run 5 (the loser)
```

**Run 5 of 5 is the one that lost its output, and it is the only one
of the five whose pump did not resolve instantly (0 ms) on process
exit** - it took 50 ms. That 50 ms is itself the open question: the
existing log line cannot say whether the pump spent it idling toward a
late-but-clean EOF, or absorbing an exception - `PumpAsync`'s own
`catch` block (`VmProcessManager.cs`, before this branch) was a bare
`catch { }`, discarding the exception's type and (if a
`SocketException`) its `SocketErrorCode` completely. There was no way
to have ever answered this question from existing instrumentation.

**New hypothesis raised and checked (2026-12-19) - Windows RST-on-close
discarding already-received-but-unread data**: on Windows, if a TCP
peer closes with data still unread in *its own* receive buffer, the
OS can send RST instead of a clean FIN, and the far side can then lose
data it had already received but not yet drained via `recv()`. Checked
directly whether this app's own client ever writes anything into this
console socket in this test's own code path: it does not -
`SendInput`/`SendPacedAsync` (`VmProcessManager.cs`) are the only
writer anywhere on this socket, and the `repeatRuns` loop never calls
`SendInput` at all. So the hypothesis exactly as stated (QEMU closing
because *our* unread writes sat in *its* buffer) does not apply here.
The more fitting variant, same symptom family: an abrupt process-exit-
triggered RST on **QEMU's own send side**, independent of anything we
ever sent - i.e. the same "QEMU's own buffered serial bytes never
reach the kernel socket before its process tears down" idea above,
just via an RST-flavored loss instead of a never-sent-at-all one. Both
would look identical from this side: a pump that reads nothing useful
and (now) an exception instead of a silent, already-swallowed one.

**Implemented on this branch (`docs/selftest-uart-flake`), not just
proposed - "selftest diagnostics" PR**:

1. `VmProcessManager.PumpAsync`'s `catch` now logs (via
   `EngineLogService`, so it is both in `Console.Error` and the per-VM
   log file) the total byte count read, and whichever actually ended
   the loop - a clean EOF, or an exception with its real type and
   `SocketErrorCode` if it is a `SocketException` - nothing masked.
2. `ci.yml`'s `app` job uploads `EngineLogService`'s own log directory
   (`%TEMP%\UHPSelfTestData\logs\`, via `runner.temp`) as a CI artifact
   on failure, the same pattern `fs_compare_last_run` already uses on
   `emulator`.
3. The `repeatRuns` loop (`Program.cs`) now prints, for any run that
   misses any one of its three checks, that run's own number, which
   check(s) it missed, and the raw live-buffer and persisted-
   `LastRunInfo` content/length/timestamps even when empty - instead of
   only the aggregate `X/5` ratio.

Next reproduction will have real, non-masked, per-run data to actually
answer the EOF-vs-exception (and, if exception, which `SocketError`)
question above - no further code change needed first.

**Resolved (2026-12-28, `fix/qemu-console-logfile`)**: the "new
hypothesis" above was exactly right, now confirmed directly rather
than inferred - a real CI run on PR #52 (`feat/riscv-emu-gdb-live-
attach`, run
[52332948270](https://github.com/eRkrAtFi/uhp-desktop/actions/runs/52332948270))
logged `VmProcessManager.PumpAsync`'s own (by-then-already-improved)
exception detail: `IOException ... "forcibly closed by the remote
host"` after only ~48 of the guest's real bytes - QEMU's own process
tearing down fast enough to RST the socket, with Windows discarding
whatever was still sitting unread in this app's own receive buffer, on
a guest (`hello.elf`) that finishes in well under a second. Fix:
`VmProcessManager.BuildArguments` now also passes QEMU's own
`-chardev ...,logfile=<AppPaths.ConsoleRawLogsDir>/<vmId>.raw,
logappend=off` - QEMU writes the guest's serial bytes there directly,
bypassing the TCP socket (and its RST) entirely. `OnProcessExited`
reads this file back once the live pump finishes and dispatches
whatever it has beyond what the live pump already captured through
`OutputReceived`, so both the live console buffer and the persisted
last-run snapshot end up complete either way. Deleted before every
fresh `Start` (never left to grow across runs of the same
Environment); skipped entirely for a `TryReattach`-ed run, where the
live pump's own byte count no longer lines up with an offset into this
file (see `RunningVm.WasReattached`'s own remarks) - a reattached run
missing its pre-reattach history is a separate, pre-existing
limitation, not something this fix changes either way.

**A second, non-obvious bug surfaced while building this fix, also
now handled**: QEMU's own chardev `logfile` tap does not write the
exact same bytes the TCP socket delivers - confirmed directly,
byte-for-byte, by comparing a real run's own logfile against that same
run's own live-captured buffer: `"count=4\r\n"` on the live socket
became `"count=4\r\r\n"` in the logfile, for every single line, not
just the first draft of this fix's own naive byte-offset slicing
duplicated a few bytes at the very end of an otherwise-complete run
(`"count=4\nt=4\n"`) - the extra tail came from this formatting
mismatch shifting the slice point, not from any reattach/race logic
being wrong. `VmProcessManager.NormalizeConsoleLogFileBytes` collapses
QEMU's own extra `\r` back out before the byte-offset comparison ever
runs. See `UHP.SelfTest/Program.cs`'s own new checks (QEMU console
capture section) for the regression coverage, and this PR's own
"Decisions to review" for how far that normalization's own assumptions
were checked.

**Since then (2026-12-28, later the same day, same PR)**: the
chardev-`logfile=` fix above was itself replaced, not kept as a
fallback. Investigating the console logfile's own unbounded disk-
growth risk (a separate, later ask on this same PR) led to testing the
RST-recovery read with a long, diacritic-containing data-directory
path, which surfaced actual byte-level corruption in the recovered
output (`"Hello from bare-metal RISC-V"` came back as `"eelo flro
bare-metal RISC-Vm"`) - not just the already-known-and-handled extra
`\r` noted below. Confirmed directly, in order: (1) not a two-writer
race on this app's own side - a single `qemu-system-riscv64w.exe`
invocation with no UHP code involved at all reproduced the same kind
of corruption; (2) not a guest-side UART transmit overrun either -
`examples/baremetal-hello/hello.c` was changed to poll `LSR.THRE`
before every write to `THR`, rebuilt, and retested the same way, with
no change in outcome, because QEMU's own 16550 model reports `THRE`
available effectively instantly. The corruption is therefore intrinsic
to QEMU 11.1.0's own chardev fan-out between a live socket and a
`logfile=` tap on Windows, for this exact fast-output pattern - not
fixable from this app's own side. Replaced with `-no-shutdown`:
`VmProcessManager.BuildArguments` no longer passes `logfile=` at all;
QEMU is instead told never to exit the process on its own, so a guest
shutdown request only pauses the machine (confirmed directly to still
carry the guest's own pass/fail exit code through to the real process
exit once this app itself asks QEMU to quit) until
`VmProcessManager.WatchForGuestShutdownAsync` has let the console pump
fully drain the still-open socket. `NormalizeConsoleLogFileBytes`,
`FillMissingConsoleOutputFromLogFile`, and `AppPaths.ConsoleRawLogsDir`
were all removed outright along with it - there is no socket RST left
to recover from after the fact any more, so there is nothing left for
any of that code to do.

**Correction, same day, same PR**: the paragraph above's own conclusion
("intrinsic to QEMU 11.1.0's own chardev fan-out... not fixable from
this app's own side") was wrong about *why* the corruption happened,
even though `-no-shutdown` itself was still the right fix for the
separate RST-loss problem. Live-UI-testing the `-no-shutdown` fix with
a VM configured for `CpuCores = 2` (an ordinary, user-facing setting)
still showed the same kind of scrambled output on the still-open live
socket, with no RST involved at all - `-no-shutdown` cannot have been
masking this, since the corruption reproduced independent of it.
Standalone, UHP-free testing confirmed the real cause directly: on
RISC-V `virt` with `-bios none`, QEMU starts *every* hart at the ELF's
own entry point - there is no firmware to park secondary ones first.
`examples/baremetal-hello/start.S` ran on every hart, so `-smp 2` ran
two live copies of the same program, both writing to the same UART at
once (`0/8` corrupted at `-smp 1`, `8/8` at `-smp 2`, in a direct,
no-UHP repro). Not a QEMU bug, and not fixable from the host side at
all - fixed by parking every hart but 0 (`mhartid != 0`) in a `wfi`
loop in both `examples/baremetal-hello/start.S` and
`examples/attach-spin/start.S`, confirmed clean afterward at `-smp 2`
(8/8) and `-smp 4` (4/4). `riscv-emu` only ever models one hart, which
is why this never showed up there. CPU count itself is intentionally
left unclamped for bare-metal ELF - `DeveloperEditor`'s own CPU field
shows an inline note instead when `CpuCores > 1` for that workload
type, since this is a property of the guest program, not something
UHP can safely guess is wrong for every bare-metal ELF a user might
bring. `UHP.SelfTest`'s own 20-runs-in-a-row regression check (added
for the RST-loss fix above) got an `-smp 2` sibling, 8 runs, to guard
this specific failure mode too.

**#72 triage, 2026-12-30: resolved**, per the two fixes above
(`-no-shutdown` for the RST-loss path, hart-parking in both example
`start.S` files for the `-smp`-corruption path) - no action in the
Phase 2 plan, listed here only so #72's own "every item ends with a
linked fix or a recorded conclusion" requirement is explicit, not
implied by reading the whole section above.

## Known issue: riscv-emu's own stderr diagnostics can interleave mid-stream into the guest's UART output (product bug, not a SelfTest artifact)

Observed 2026-12-17 via `finish.ps1` on `fix/ux2-polish` (commit
`7bebbd7`, a pure WPF/XAML-only change - `App.xaml`'s `MenuItem`
`ControlTemplate`, nothing anywhere near console capture - ruling that
commit out directly). **This is a different failure mode from the
"one-off flake" noted above** (that one was QEMU's side missing a
trailing newline at the very end of a run; this one is riscv-emu's own
side getting a diagnostic line spliced into the *middle* of the
guest's own text).

Exact failing lines:

```
LastRunInfo.Output contains the program's own banner, same as the live console buffer: False (expected: True)
riscv-emu UART output actually contains the program's own banner ('hello from bare-metal RISC-V'): False (expected: True)
UART output matches between riscv-emu and QEMU (riscv-emu's own buffer ends with QEMU's pure UART output, both actually non-empty and real): False (expected: True)
```

The actual captured riscv-emu buffer for that run:

```
riscv-emu: virtio-net attached (user-mode NAT: guest=10.0.2.15 gw/dns=10.0.2.2)
riscv-emu: loaded .../hello.elf segment 0 at 0x80000000 (600 bytes, 0 bss)
riscv-emu: loaded .../hello.elf segment 1 at 0x80000258 (39 bytes, 0 bss)
hello from barriscv-emu: loaded .../hello.elf segment 2 at 0x80000280 (0 bytes, 8192 bss)
e-metal RISC-V
count=0
count=1
count=2
count=3
count=4
```

The guest's own banner, `hello from bare-metal RISC-V`, is split into
`hello from bar` + `e-metal RISC-V` with the "segment 2" diagnostic
line spliced in between them - not prepended ahead of the real output
(which `UHP.SelfTest/Program.cs`'s own `EndsWith` check already
tolerates, see its comment just above the check), but inserted *after*
the guest had already started writing its own banner.

**Root cause, read directly from `RiscvEmuProcessManager.cs`**: `Start`
spins up two independent, unsynchronized async loops against the same
process - `PumpAsync` (`StdoutPumpTask`, raw bytes from
`process.StandardOutput.BaseStream` - the guest's real UART) and
`ReadStderrAsync` (`StderrPumpTask`, line-buffered text from
`process.StandardError` - riscv-emu's own "loaded segment N"/
"virtio-net attached" diagnostics). Both call the same
`OutputReceived?.Invoke(vmId, ...)` independently, with no ordering
between them at all. Normally all three "loaded segment" lines finish
printing (ELF segments load sequentially, before the guest starts
executing) well before the guest's own first UART byte, so the
diagnostics end up as a clean preamble ahead of the real output - which
is what the `EndsWith` check is already built to tolerate. Here, the
third segment's own diagnostic line was still in flight on the stderr
pump *after* the guest had already started executing and writing its
banner to stdout - the two pumps' `OutputReceived` calls raced, and
whichever happened to run first (OS-scheduler dependent, no
synchronization exists between the two) won that slot in the shared
buffer. This can happen in the real app too, not just in SelfTest - a
person watching the Console tab while booting a bare-metal ELF/kernel
could see a riscv-emu diagnostic line interrupt the guest's own text
mid-line, since the same two unsynchronized pumps feed the same
`OutputReceived` event the Console tab's buffer is built from.

Not fixed here - this needs its own PR (separating riscv-emu's own
diagnostics from the guest's real UART stream - e.g. tagging/
sequencing the two sources, or holding stderr diagnostics until a
point that cannot land mid-line of stdout - is a real design question,
not a one-line fix), not bundled into `fix/ux2-polish` (#36), which
does not touch this code at all. Re-running `finish.ps1` immediately
after (same commit, no changes) passed clean - also consistent with a
race, not a deterministic regression.

**Second occurrence, 2026-12-18, `finish.ps1` on `feature/environment-
naming` (commit `535aa39`, the F2-rename `UpdateLayout()` fix - again a
pure WPF/`MainWindow.xaml.cs` change nowhere near console capture).**
The captured riscv-emu buffer this time:

```
riscv-emu: virtio-net attached (user-mode NAT: guest=10.0.2.15 gw/dns=10.0.2.2)
riscv-emu: loaded .../hello.elf segment 0 at 0x80000000 (600 bytes, 0 bss)
hello from bare-metal RISC-V
criscv-emu: loaded .../hello.elf segment 1 at 0x80000258 (39 bytes, 0 bss)
riscv-emu: loaded .../hello.elf segment 2 at 0x80000280 (0 bytes, 8192 bss)
ount=0
count=1
count=2
count=3
count=4
```

Checked explicitly whether this means an actual byte was lost from the
guest's own UART stream (not just reordered) - it was not: the "c" that
should start "count=0" is not missing, it is displaced *earlier*,
landing right after the banner and right before the "segment 1"
diagnostic line (`...RISC-V\nc` + `riscv-emu: loaded...segment 1...`).
Reassembling just the guest's own characters in order (ignoring every
interleaved diagnostic line) reproduces the full, correct
`hello from bare-metal RISC-V\ncount=0\ncount=1\ncount=2\ncount=3\ncount=4\n`
with nothing missing - same as the first occurrence above, where
`hello from bar` + diagnostic + `e-metal RISC-V` also lost no
characters, only reordered them around the splice point. Both
occurrences are consistent with the same already-identified root cause
(the two unsynchronized pumps racing to append to the same buffer) and
with reordering, not data loss, being this bug's actual failure mode -
not a second, more serious bug.

**Since then (2026-12-28, #52's own manual test): a further instance of
this exact same root cause, found live rather than only in `finish.ps1`
output.** The original four lines above (segment loads, dtb, disk,
virtio-net) had already been routed off `OutputReceived` entirely by
the time #41 shipped (`IsKnownInformationalLine` in
`RiscvEmuProcessManager.ReadStderrAsync`), which is why they stopped
reproducing here. #52's own new GDB live-attach stub prints its own
status lines ("running - a GDB/lldb client can attach...", "debugger
attached while running", ...) through the same stderr pump, and those
were never added to that allowlist - one of them spliced mid-word into
a bare-metal guest's own first line of output during the repo owner's
own manual test ("h" + the diagnostic line + "ello from bare-metal
RISC-V"). Fixed by extending the same routing to every GDB status line,
plus a new banner above the Console tab (`GetGdbStatusText`,
`MainWindow.RefreshConsoleTab`/`ConsoleWindow.RefreshState`) so the
"ongoing state" lines (wait/attached/detached) that previously stayed
visible directly in the Console tab on purpose still explain themselves
somewhere, just no longer by writing into the same racing buffer. The
underlying architecture (two unsynchronized pumps feeding one shared
buffer) is unchanged and still applies to any future stderr line this
file's own allowlist does not yet know about - this is a known shape of
bug to check for again, not a structural fix.

**Round 2 (2026-12-28, same manual test of #52, after the fix above): a
second, unrelated bug with the same visible symptom.** With the GDB
status lines no longer reaching the Console tab at all, the repo
owner's own retest still showed the guest's first real line ("hello
from bare-metal RISC-V") indented to the right by roughly the length of
the now-removed status line - confirmed, via `GetConsoleBuffer`/
`GetLastRunInfo` hexdumps, that the underlying string data was already
byte-for-byte clean; the indentation lived entirely in `terminal.html`'s
own xterm.js `Terminal` object, not in any C# buffer. Root cause:
`terminal.html`'s `"clear"` message handler called xterm's own
`term.clear()`, which promotes whatever row the cursor is currently on
to row 0 but never resets the cursor's own column - if an earlier
write (this bug, or anything else not ending in a real newline) left
the cursor mid-line, every later `Clear()` (every `Attach`, and
`RefreshConsoleTab`'s own Stopped->Running transition) carried that
stale column forward indefinitely. Confirmed directly by deliberately
dirtying one VM's own console (Force-Stopped mid "waiting for a GDB/
lldb connection..." - a line with nothing newline-terminated written
after it) and then switching the shared `TerminalControl` to a second,
never-dirtied VM: its own first line showed the same indentation with
the old `term.clear()`, and did not once `terminal.html` was changed to
call `term.reset()` instead (a true VT reset - fresh buffers, cursor
home - rather than promoting a row while leaving its column as-is). No
`UHP.SelfTest` check can catch this category of bug at all (it never
drives the real WebView2/xterm.js control), which is why this needed a
live, manual repro in the running app rather than showing up in
`finish.ps1`'s own output - CLAUDE.md's manual-UI-verification rule
describes exactly this gap.

**Fix plan (#72 triage, 2026-12-30), approved: closed by PR (d) in the
Phase 2 plan** (`fix/selftest-flakes-and-stop-detection`) -
**deferred until after PR (c)** (`feature/riscv-emu-console-socket`):
once the guest's own UART output goes over the new console socket and
riscv-emu's own diagnostics stay on stderr, the two are naturally
separate channels again and this race cannot reach the shared
`OutputReceived` buffer the way it does today via two unsynchronized
pumps both writing into it. PR (d) only needs to confirm this directly
(re-run the scenarios that reproduced it above, several times) and
record it resolved - no new synchronization code needed on top of what
(c) already does, unless that confirmation says otherwise.

**Update (2026-12-30, PR (c) itself): closed directly, stronger than
the fix plan above anticipated - not deferred to PR (d) after all.**
PR (c)'s own first `finish.ps1` run reproduced exactly this bug one
more time, immediately: `--console-port`'s own new stderr banners
("console available on...", "client connected"/"disconnected") were
not on `IsKnownInformationalLine`'s allowlist and landed in the
Console tab (12 `UHP.SelfTest` assertions caught it directly). Rather
than extend that allowlist a fourth time, the allowlist itself is
gone - mirrors `VmProcessManager`'s own QEMU-side stderr handling
(#50) exactly now: `ReadStderrAsync` never calls `OutputReceived` for
any stderr line at all any more, full stop (GDB status lines still
drive the Console tab's own banner via `_gdbStatusText`, same as
before; everything else goes to `EngineLogService` plus a new bounded
`RunningRiscvEmu.Stderr`, read by `Start`'s own premature-exit
`StartResult.Message` so a real error - e.g. a bad `--kernel`/`--disk`
path's `perror()` text - still reaches the user, through Recent Tasks
now instead of the Console tab). This removes even the theoretical
future recurrence the fix plan above still left open ("any future
stderr line this file's own allowlist does not yet know about").

## Known issue: eth0/DHCP boot-time timing - not changing the 20s limit without data

Also observed 2026-12-17, same `finish.ps1` run described above (and
once more on the immediate retry): `eth0 has an IPv4 address within
20s of reaching the shell (BR2_SYSTEM_DHCP finished on its own)` failed
twice in a row, each time hitting the full 20000 ms timeout (no
partial/near-miss number available for those two runs - the timing
instrumentation below did not exist yet).

Added real elapsed-time logging to
`UHP.SelfTest/Program.cs`'s own `WaitForEth0Ipv4Async` (prints the
actual elapsed milliseconds on both the success and the timeout path,
not just true/false) and ran it directly three times right after this
session's own build, matching `finish.ps1`'s own build-then-SelfTest
order as closely as a manual run can:

- Run 1: 309 ms
- Run 2: 315 ms
- Run 3 (immediately after a fresh `dotnet build` of all three
  projects, to mirror `finish.ps1`'s own sequence as closely as
  possible): 309 ms

All three passed clean, nowhere near the 20000 ms limit - a ~65x
margin. This is the opposite of "running close to the limit under
load": a guest that normally gets an address in ~300 ms and then, on
two separate `finish.ps1` runs, got *no* address at all within a full
20 seconds looks like an intermittent full stall (CPU/disk contention,
possibly from `finish.ps1`'s own immediately-preceding Release build
of three projects, or antivirus scanning the just-published binaries)
rather than a marginal timing shortfall a bigger number would fix.
**Not raising the limit without failure-case numbers to justify a
specific new value** - the instrumentation above is now in place to
capture real numbers the next time this reproduces, which is the data
this decision actually needs.

**Update, 2026-12-19: reproduced twice more (two consecutive
`finish.ps1` runs on `fix/gdb-attach-while-running`), both under
confirmed heavy host load (the user's own machine busy with an
unrelated game at the time) - now with the numbers this section asked
for, and a fix (`fix/selftest-dhcp`):**

- Both failures hit the full 20000 ms limit, every one of 25 attempts
  reporting "got a reply, no 'inet ' yet" - a real DHCP delay on every
  attempt, not the "no reply at all" stall pattern this section
  originally worried about.
- The FAIL diagnostics' own `ip addr` dump, captured immediately after
  each 20s timeout, showed `eth0` already holding a valid lease
  (`inet 10.0.2.15/24`) - DHCP had in fact completed, just later than
  the old window allowed for.
- Root cause, read directly in the guest image rather than guessed:
  `/etc/network/if-pre-up.d/wait_iface` (Buildroot's own stock script,
  not anything this repo wrote) polls `/sys/class/net/eth0` for up to
  `wait-delay 15` **real wall-clock seconds** before `ifup` even starts
  DHCP - entirely in guest real time, which stretches with host CPU
  contention exactly like everything else the guest does. `net.c`'s own
  `net_handle_dhcp` is fully synchronous and lossless once a packet
  reaches it - confirmed not a NAT/protocol bug.
- Fix: raised `WaitForEth0Ipv4Async`'s own limit from 20s to 90s (data-
  justified now, not a guess) and added a WARN (not a FAIL) line
  whenever a *successful* wait still took more than 5000 ms, so this
  keeps being visible without making the test flaky again.
- Also fixed, same PR: the FAIL-diagnostics block itself used
  `WaitForNewText`, which returns the instant *any* new byte appears -
  under load, a later diagnostic command's own echo could land before
  an earlier one's real output had finished printing, producing
  visibly interleaved/out-of-order diagnostic text (this is what made
  the `ip addr` dump above look garbled at first read). Switched to
  `WaitForText` waiting for the guest prompt (`riscv-emu#`) to
  reappear between each diagnostic command, the same pattern already
  used for the ping check just below it.

**Follow-up for a future guest-image revision, not fixed here**:
`wait_iface`'s own 15-real-second deadline has no retry if missed - no
`/etc/mdev.conf` hotplug rule exists in this image to bring eth0 up
again later. Under heavy enough host load, a boot could miss this
window entirely and get **no further automatic attempt** to configure
eth0 for the rest of that session - not just "DHCP finishes a bit
late." Worth a longer `wait-delay`, or (better) a retry from the
guest's own init on this specific failure, independent of this test's
own limit.

**#72 triage, 2026-12-30: this section and the `/proc`/`/sys` one
above are both resolved** (`fix/selftest-dhcp`, as described). The
`wait_iface` no-retry follow-up immediately above remains open but is
a guest-network-reliability gap, not data/output loss or a flaky
SelfTest check - out of #72's scope, left here rather than closed.

## Known issue: "stop during Power On" SelfTest check failed twice in one day - likely a real bug, not just test timing

Failed twice on 2026-12-18, independently: once on a local `finish.ps1`
run on `feature/environment-editor` (310 PASS/1 FAIL), once in CI on
PR #39's `app` job (307 PASS/1 FAIL, rerun separately). Exact failing
line both times:

```
A separate "Ran to completion" row also appears - the stop-during-Power-On case is no longer silently dropped: False (expected: True)
```

**Read the actual mechanism (`VmService.DetectUnexpectedStop`,
`VmProcessManager.StartAsync`'s `RanToCompletion` path) rather than
assuming this is only test timing - it is very likely a real, user-
visible gap in the fix this check is supposed to guard, not (only) a
slow CI runner:**

- `DetectUnexpectedStop` decides whether to record a row from
  `_lastKnownState` - a `vmId -> VmState` map it alone reads and writes
  (confirmed by grep: no other write site exists). A `vmId` never seen
  before reads back the enum's default, `VmState.Stopped`
  (`TryGetValue`'s own out-parameter default) - intentional for "a VM
  reattached already-Running at startup" (its own comment), but it also
  means a `vmId` whose *first-ever* `StateChanged` firing is the one
  for its real exit looks identical to "already stopped, nothing
  changed" and is skipped by `if (oldState == VmState.Stopped || ...)
  continue;` - **before** the `inProgress == "Power On"` allowance
  further down ever runs.
- For the exact scenario this check exercises - a bare-metal ELF that
  finishes inside `StartAsync`'s own `cont` await -
  `VmProcessManager.StartAsync`'s own `RanToCompletion` branch
  (`if (process.HasExited) { return ...; }`) returns *before* reaching
  `running.State = VmRunState.Running; StateChanged?.Invoke();` a few
  lines below it - so `StateChanged` is never raised for the "now
  running" transition at all, only once, later, for the real exit (via
  `OnProcessExited`). That exit-time firing is this `vmId`'s first ever
  entry in `_lastKnownState` - defaults to `Stopped` - row dropped.
- The only way the row *does* get recorded is if `DetectUnexpectedStop`
  happens to run for this same `vmId` at least once beforehand while it
  is transiently non-`Stopped` - which only happens by luck, from some
  *unrelated* VM's `StateChanged` firing in between (the handler
  snapshots and checks every known VM on every firing, not just the one
  that changed). More concurrent engine activity happening to interleave
  at the right moment makes this more likely to pass, not less - which
  fits "usually passes, fails under load" exactly backwards from a pure
  CI-is-slow explanation, and fits a busy test day (many consecutive
  `finish.ps1`/CI runs) changing the odds either way.

**Likely real-world consequence**: a user who powers on a bare-metal
ELF or UEFI workload that finishes near-instantly, with nothing else
happening to any other VM in that same narrow window, could see no
"Ran to completion" row in Recent Tasks for that run at all - the exact
silent-drop bug this check exists to catch, via a gap the existing fix
(the `inProgress` allowance) does not close.

**Priority for the future SelfTest-stability PR (user's own explicit
instruction, 2026-12-18): fix this one first**, ahead of the UART
interleaving flake and the eth0/DHCP timing flake documented elsewhere
in this file - unlike those two, this one is not "the test is
timing-sensitive," it is "the thing under test can legitimately still
drop the row." A real fix needs `_lastKnownState` seeded to something
other than the default the moment `StartAsync` begins (e.g. `Starting`,
written right where `_running[vm.Id]` itself is first set), not a
change to this check.

**Resolved, 2026-12-19, PR #41 (`fix/selftest-stability`)** - exactly
this fix, confirmed directly against the current code before writing
this note (#72 triage, 2026-12-30), not assumed from the PR title
alone: `VmProcessManager.StartAsync` now calls `StateChanged?.Invoke()`
right after `_running[vm.Id] = running` (`VmProcessManager.cs:558`),
with its own comment explicitly naming this section as the bug it
closes; `RiscvEmuProcessManager.StartAsync` already did the equivalent
at the same point before this fix (per that same comment). The
deterministic regression test this section's own failing-line text
came from (`UHP.SelfTest/Program.cs`, "A separate \"Ran to completion\"
row also appears...") still exists and passed cleanly in this PR's own
`finish.ps1` run (535 PASS / 0 FAIL). Fixed for both engines - no
further action for #72.

## Incident (2026-12-13): two real Recycle Bin items found with $I but no $R - not caused by this app

While manually verifying `fix/recycle-bin-verify` (#34), two of the
user's own, real, years-old Recycle Bin items (an iTunes `.m4a`, an
iPhone `.ipsw` restore image) were found with their `$I` metadata file
intact but their own paired `$R` content file already gone - an
orphaned pointer, not actually recoverable despite Explorer still
listing it. Investigated directly (all read-only): the exact matching
rule `CleanupSelfTestRecycleBinResidue` (and every manual cleanup run
this session) uses cannot match either real path at all (neither is
under `%TEMP%`); the configured Recycle Bin size limit for the volume
(~48.5 GB) was nowhere close to being hit (~189 MB actually used); the
NTFS USN journal (`fsutil usn readjournal`, read-only, covering back to
12 hours before the incident was reported) shows zero activity on
either file in that entire window. Root-caused instead to the user's
own, earlier, separate "Empty Recycle Bin" action - outside this app's
own code, and outside the journal's retained history, so not provable
beyond elimination, but every mechanism this app's own code could have
used to cause it was checked directly and ruled out.

The investigation did expose one real gap worth closing, though: every
ad-hoc verification written this session (including this app's own
`CleanupSelfTestRecycleBinResidue` test coverage, before this incident)
only ever checked that an `$I` metadata file existed and content-
matched a path - never that its paired `$R` (the actual recoverable
content) was still there too. "An `$I` exists" proves nothing about
whether the item is still recoverable, as this incident showed directly.
Fixed in `fix/selftest-fake-checks` (#31, rebased onto this): the "Real
user data protection" RecycleBin check now verifies actual
recoverability according to the real outcome - `Recycled` means `$I`
AND `$R` both exist with `$R`'s own content intact, not just a matching
`$I`; `MovedToAppTrash` means the file is actually sitting in app-trash
with its content intact. Also added: a pinned regression test using the
exact two real paths from this incident, proving
`CleanupSelfTestRecycleBinResidue`'s own matching rule does not and
never will treat an orphaned `$I` that isn't this test's own (a
real user item, with no `$R`, that happens not to match any of this
test's own markers) as something safe to touch - it already didn't
before this incident, by construction (the rule requires the decoded
path to be under `%TEMP%` AND contain `UHPSelfTestData`/`selftest`/the
live `UHP_DATA_DIR`), but that invariant now has an explicit test
instead of only ever being implied by the matching rule's own shape.

## Open item: dark title bar on Windows 11

Noticed 2026-12-17 while manually testing #36 on `main`: every app
window's own title bar is still the light/default OS chrome, while
the window's own content is already dark (`WindowBg` etc. throughout
`App.xaml`) - visibly inconsistent on Windows 11. Windows 11 supports
a dark title bar via `DwmSetWindowAttribute` with
`DWMWA_USE_IMMERSIVE_DARK_MODE` (attribute `20`, or `19` on older
Windows 10 builds) - not implemented yet, not scoped to any PR so far.
Would need a small P/Invoke call per `Window` (`MainWindow`,
`ConsoleWindow`, every dialog) once its `HWND` exists
(`SourceInitialized` or right after `Show`/`ShowDialog`), consistently
across the whole app rather than one window at a time.

**Resolved (2026-12-21, `feat/dark-title-bars`, PR #47):** implemented
as planned above - `DarkTitleBar.cs`'s `DwmSetWindowAttribute` P/Invoke,
applied consistently from `App.xaml.cs` to every `Window` in the app
(`MainWindow`, `ConsoleWindow`, every dialog), not one at a time.

## Deferred item: F2 inline rename in the Environment list - tried and reverted, not currently planned

Attempted for #37 (`feature/environment-naming`): `Window.PreviewKeyDown`
selected the "Virtual Machines" node, then called `VmList.ScrollIntoView`
+ `VmList.BeginEdit()` on the Name column's cell, with
`VmList_CellEditEnding` validating (non-empty, not already taken) before
`VmListItem.Name`'s own setter - and therefore `VmService.Save` - ever
ran. Manual testing found the cell only gets selected (a dashed
highlight) - `BeginEdit()` never actually started an editable TextBox,
so there was no way to type a new name at all.

A first fix attempt (commit `535aa39`: calling `VmList.UpdateLayout()`
between `ScrollIntoView` and `BeginEdit()`, reasoning that the row's own
container might not exist yet) did not fix it either - confirmed
directly in the real running app, not just by re-reading the code.
Removed entirely rather than left half-working: `Window_PreviewKeyDown`
and `VmList_CellEditEnding` deleted, `VmListItem.Name` reverted to a
plain getter, the Name column's `DataGridTextColumn` reverted to
`IsReadOnly="True"` with a one-way binding - so no rename path (F2,
or a stray double-click into the cell) is reachable at all, correct
or not. `VmService.IsNameTaken`/`SuggestEnvironmentName` and their own
`UHP.SelfTest` coverage are unaffected - `EnvironmentEditWindow`'s own
Name field (unrelated code path, a plain `TextBox` in a modal dialog,
not a `DataGrid` cell edit) is still the one way to rename an
Environment for now.

Next attempt should verify directly in the running app before judging
anything "fixed" from reading the code alone - the same lesson this
session's `finish.ps1` flakes already drove home for test failures,
now confirmed to apply to UI behavior too. The Navigator tree's own
VM nodes never got their own rename UI either, since the table's own
inline edit never worked to begin with.

**Deferred (2026-12-21, UX-3 triage):** moved out of the active open-
item list rather than left as a bug still awaiting a fix attempt -
`EnvironmentEditWindow`'s Name field remains the one way to rename an
Environment, and that is considered acceptable for now. A future
attempt would need a different mechanism than `DataGrid.BeginEdit`
(confirmed not to work, twice, above) - not scheduled against any
current or planned PR.

## Open item: DeveloperEditor's command preview is a second, simplified implementation

`DeveloperEditor.xaml.cs`'s `UpdateCommandPreview` (UX-2 PR 4, item 3)
reconstructs the engine's command line by hand, directly from the
controls' own current values, rather than calling
`VmProcessManager.BuildArguments`/`RiscvEmuProcessManager`'s
equivalent. Deliberate for now, not an oversight: both real builders
need values only a running process ever has (allocated QMP/VNC/GDB/
console ports; for UEFI, `PrepareUefiState` actively copies the vars
template into this Environment's own NVRAM file and stages its FAT
boot folder as a side effect) - neither is safe to call from a preview
that re-runs on every keystroke, before the user has even saved
anything.

This is exactly the "second implementation that can silently go
stale" risk the UX-2 plan itself warned about for this feature. A real
fix needs `BuildArguments`'s own argument-construction logic split
from `PrepareUefiState`'s side-effecting file I/O, with the former
exposed as something a preview can call directly with placeholder
ports (the mockup's own `<auto>` convention) and precomputed,
deterministic NVRAM/FAT paths (both are already pure functions of
`vm.Id` - see `DeleteUefiState`) - not attempted here, given the size
of the rest of this PR. Any future change to a real flag
`BuildArguments` emits must be checked against `UpdateCommandPreview`
by hand until this is unified.

## Open item: DeveloperEditor has no "Guides" panel / "?" links

`Developer.dc.html`'s own aside panel (links to short guides - bare-
metal workloads, kernel/bootloader workloads, UEFI applications,
debugging with GDB/LLDB - plus "? Choosing an engine"/"? Bare-metal
workloads"/"? Debugging with GDB / LLDB" inline links) was not built.
The UX-2 plan's own item 3 explicitly allows hiding these rather than
shipping them pointing at empty files if they slip past this PR's time
budget - that is what happened. `docs/*.md` content for these topics
still needs writing before the panel/links can be added back.

## Resolved (2026-12-18): UX-2 PR 4's own backward-compatibility test

Decided against a second, WPF-aware test project. Instead,
`ClassicEditor`/`DeveloperEditor`'s own load/validate/save mapping was
pulled out of `UHP.Desktop` entirely into `ClassicEditorModel`/
`DeveloperEditorModel` (`UHP.Core.Editors`, no WPF dependency at all) -
the two `UserControl`s now just read/write these models' properties
from their own controls; all the actual field logic (including the
"never clear a field the other engine doesn't use" rule) lives in the
model classes, so `UHP.SelfTest` (still `UHP.Core`-only, per its own
`.csproj` comment) can exercise the exact real mapping directly, not a
second copy of it. New `UHP.SelfTest` coverage: one representative
`EnvironmentConfig` per `WorkloadKind` x engine combination (QEMU OS/
disk+ISO, QEMU kernel-direct-boot, QEMU bare-metal ELF, QEMU UEFI app,
riscv-emu kernel+initrd, riscv-emu bare-metal ELF) round-tripped
through `FromConfig`/`TryApplyTo` with no changes, deep-equality
(JSON-serialized) against the original; plus a Developer-editor
Engine-switch-away-and-back check, both with no Save on the
intermediate engine and with a real Save on it, proving QEMU-only
fields (`MachineType`, `Accelerator`, `Firmware`) are kept, not
cleared, either way.

## Open item: let a Claude-driven UI test instance run alongside the user's own real instance

CLAUDE.md's own "Manual UI verification before reporting a UI change
done" rule (added 2026-12-18) currently has Claude wait for the user to
close their own real UHP instance before launching a test one, rather
than running both at once - simplest, safest default for now, at the
user's own explicit request.

`SingleInstanceGuard.MutexNameFor` already names its Mutex from a hash
of the data directory's own path, not a fixed app-wide name, and
`AppPaths.ResolveAppDataDir` resolves `UHP_DATA_DIR` before any
portable/roaming fallback (short-circuiting the legacy-data-dir check
too). So a test instance launched with its own fresh `UHP_DATA_DIR`
already gets a completely different Mutex identity than whatever data
dir the user's real instance uses - in principle nothing stops the two
running concurrently today, with no code change at all. Revisit
relying on this (rather than just waiting) if the "always wait" rule
turns out to be too disruptive in practice - confirm it holds for the
portable/roaming case too (not just two different `UHP_DATA_DIR`
overrides) before actually changing CLAUDE.md's own rule to allow it.

## Open item: riscv-emu's own ICMP ping (`net_handle_icmp`) is a clean no-op on Linux, not a real implementation

Added alongside the new Linux CI job (`ci/riscv-emu-linux`, 2026-12-20):
porting `src/net.c`'s virtio-net NAT backend off Winsock (`SOCKET`/
`closesocket`/`ioctlsocket`/`WSAStartup`, now behind the new shared
`src/sockcompat.h`, also adopted by `src/gdbstub.c` in place of its own
smaller inline copy of the same shim) was needed just to get riscv-emu
*compiling* on Linux at all - it had never been built there before.
ICMP ping specifically could not get the same treatment: it is
implemented via Windows' own IP Helper API (`IcmpCreateFile`/
`IcmpSendEcho`), which has no POSIX equivalent to map names onto - a
real Linux ping would need a genuinely different implementation (a raw
socket, or `SOCK_DGRAM`+`IPPROTO_ICMP`, which needs either
`CAP_NET_RAW`/root or a `ping_group_range` allowance on most distros -
a real deployability question of its own, unlike the Windows side's
already-settled "IP Helper needs no elevation" reasoning). `net_handle_icmp`
is `#ifdef _WIN32`-only now; on POSIX, a ping to anything but this
NAT's own gateway address (`10.0.2.2`, answered directly, unaffected)
just gets no reply - the same as a dropped packet, not a crash or a
wrong answer. No existing test (`make test-all`/`make compare`/`make
gdb-test`, or the Windows-only boot/interactive/fs-compare suite)
exercises a real ping today, so this did not newly break anything
differentially verified - it just means Linux CI's own coverage has a
known, deliberate gap here until someone actually wants real ping on
Linux enough to implement it.

## Open item: project visibility (once UHP is ready for public release)

Added 2026-12-28, as a checklist to come back to across however many
sessions it takes - not scoped to any current PR, and explicitly not
to be started until the user says UHP itself is actually ready to be
shown publicly:

- Repository description and topics on GitHub (currently unset/
  minimal) - a short description and a handful of topics (`riscv`,
  `qemu`, `emulator`, `wpf`, ...) so the repo is findable and makes
  sense at a glance from the GitHub repo list/search, not just from
  reading the README.
- A README that actually sells the project at a glance, with real
  screenshots - same screenshot rule as everywhere else in this repo
  (see CLAUDE.md's own "Screenshots and other images" section): Claude
  prepares the app against an isolated `UHP_DATA_DIR`, the user takes
  the actual screenshot and explicitly approves it ("screenshot
  approved"/"screenshot schválený") before it is ever committed - this
  item does not relax that rule, it is exactly the kind of case it
  exists for.
- A tagged GitHub release with real release notes (what the project
  actually does today, not a phase-by-phase build log) - distinct from
  the per-PR squash-merge history, a single entry point for someone
  landing on the repo for the first time.
- A GitHub Pages page for the project, plus registering it with Google
  Search Console once it exists, so it is actually indexable/findable
  rather than relying on GitHub's own search alone.
- Once all of the above exists: a post to r/RISCV and r/emulation on
  Reddit, and a Hacker News submission (Show HN) - in that order,
  after there is something real to point people at (a working README,
  screenshots, a release), not before.

## Open items: manual test feedback on #50 (2026-12-28)

Found by the repo owner's own manual test of #50 after it merged -
small enough not to hold up #51/#52, recorded here instead.

1. **UEFI console on reattach: previous screen content is missing, and
   the UEFI Shell then writes at absolute cursor positions** (e.g.
   "ver" appears indented with no visible "Shell>" prompt in front of
   it). Likely related to `TtyTerm`/the terminal's own server-side
   state not being restored (or not being re-sent) across a reattach,
   the same general area as "Open item: UEFI terminal type TtyTerm
   (Option A)" above - probably the same underlying gap, not
   investigated together yet.
2. **Save accepts a Machine type the engine then refuses at Power On**
   (reported case: Machine type `"xyz"` with an OVMF profile set -
   `DeveloperEditorModel.TryApplyTo`/`ClassicEditorModel.TryApplyTo`
   let it save, but `VmProcessManager`'s own start-time check - "OVMF
   needs Architecture = x86_64 and Machine type = q35" - rejects it).
   Two independent validation implementations that can disagree, same
   class of problem as "Open item: DeveloperEditor's command preview
   is a second, simplified implementation" above. Save and Power On
   should run the same validation, not two that can drift apart.
3. **A Recent Tasks tooltip with a long error message overflows past
   the screen edge** - needs a `MaxWidth` and text wrapping, same
   reasoning as the GDB card layout fix (#44): a tooltip/control that
   can hold arbitrarily long text needs an explicit bound, not an
   assumption that it will always be short.
4. **A failed start produces two Recent Tasks rows** ("Power On: Could
   not start..." and "Exited: Exit code 1") where one might be enough -
   worth deciding whether the second row adds real information or is
   just noise once the first already explains what happened.

## Known issue: a one-off flake in the UEFI Shell console-reattach SelfTest check

Observed 2026-12-29 on `fix/summary-settings-merges` (phase 1 PR 1 of
the v1.0 roadmap, commit `815f63d` - a pure `MainWindow.xaml` label/
layout change plus a `FEATURE-AUDIT.md` correction; nothing in this
PR touches console capture, the reattach path, or process launch at
all) while running `UHP/finish.ps1` for the first time on that branch.

Exact failing line:

```
Live console output flows again through the reconnected (second instance's own) socket: False (expected: True)
```

Immediately preceding log lines (`Program.cs`'s own
`TryReattach (second app instance)...`/`...reconnected socket` check,
see its surrounding comments around line 3166 for what this is
testing - reattaching a UEFI Shell Environment's console socket after
a simulated app restart):

```
uefi-shell (for reattach): StartResult { Outcome = Started, Message = Started. }
VmProcessManager.PumpAsync: console pump ended via exception after 1492 byte(s) total - IOException: The I/O operation has been aborted because of either a thread exit or an application request...
TryReattach (second app instance) reconnects a console-mode Environment's own console socket: True (expected: True)
Live console output flows again through the reconnected (second instance's own) socket: False (expected: True)
```

So the reconnect itself (`TryReattach` returning `true`) succeeded -
only the follow-up check (send `"ver"` + Enter over the reconnected
socket, wait up to 5s for `"UEFI v2."` to appear in the console
buffer) timed out with no output. Run summary: `435 PASS / 1 FAIL / 0
KNOWN-FAIL / 0 SKIP`, `finish.ps1 FAILED: 'SelfTest run' exited with
code 1`. SelfTest's own internal version-embed check earlier in the
same run reported build time `0.8.0+815f63d.built-20261229-144143Z`
(~14:41:43 UTC), close to when this failure happened.

An immediate rerun, same commit (`815f63d`), no code changes at all,
passed clean: `436 PASS / 0 FAIL / 0 KNOWN-FAIL / 0 SKIP`, published
version `0.8.0+815f63d.built-20261229-150204Z` (~15:02:04 UTC, about
20 minutes later). Not reproduced a second time since.

Likely the same general class of timing sensitivity this test's own
surrounding comments already call out by hand (the "Shell's own line
editor needs a moment to actually settle" `Task.Delay(2000)` right
after the prompt first appears, and the explicit note that a real app
restart's OS-level socket teardown is only simulated here via
`DisconnectConsole`) - this specific run most likely lost the race
between the second instance's `SendInput` and QEMU's chardev socket
actually being ready to deliver output again after the reconnect, not
a correctness bug in the reattach logic itself (`TryReattach` itself
reported success both times). Flagged here, and as a comment on issue
#72 (`v1.0: 8. No known data-loss or output-loss bugs; no flaky
SelfTest checks`) with the same data, rather than silently re-run
until green and reported fixed - not investigated further in this PR,
since this PR's own changes cannot have caused it and issue #72 is
where eliminating SelfTest flakiness like this is actually in scope.

**Fix plan (#72 triage, 2026-12-30), approved: closed by PR (d) in the
Phase 2 plan** (`fix/selftest-flakes-and-stop-detection`) - investigate
the suspected `TryReattach`-to-first-`SendInput` race first; apply a
bounded wait/retry after reconnect before the first `SendInput` if the
repro confirms it, otherwise record "not reproduced" explicitly as
this item's own closing note, same as the UART-matching flake above.

**Resolved, 2026-12-30, PR (d)** (`fix/selftest-flakes-and-stop-
detection`) - the suspected race is real: `TryReattach`'s own console
`TcpClient.Connect` only proves the three-way TCP handshake finished,
not that QEMU's event loop has actually called `accept()` on it and
wired the fd into the `consolesock` chardev's read/write path yet -
`VmProcessManager.StartAsync`'s own equivalent console-connect already
polls `query-chardev`'s "connected" flag over QMP before ever resuming
the guest; `TryReattach` never did the same check. Fixed by adding the
identical bounded (up to 1s, 10x100ms) QMP poll to `TryReattach` right
after its own console `Connect` succeeds. Not reproduced again in this
session's own testing (the original flake was a true one-off, ~1 in
~870 runs) - this run's own `UHP.SelfTest` (with `UHP/fetch-ovmf.ps1`
run so the UEFI scenarios are no longer skipped) exercised this exact
scenario cleanly 4 times in a row (3 standalone SelfTest runs plus
`finish.ps1`'s own), consistent with "fixes a real, narrow race" rather
than "coincidence." The fix is kept regardless, since it closes a real,
demonstrated gap in `TryReattach`'s own reasoning, independent of
whether the original flake would have recurred on its own.

## Open item: while running, guest state (QMP) shows twice on the Summary tab

Manual test feedback on #76 (2026-12-29), found right after that PR's
own General-card fix shipped: the running-state tile row
(`MainWindow.xaml` ~539-545, `Visibility="{Binding
Hardware.SupportsGuestDetail, ...}"`) already has its own "Guest
Detail (QMP)" tile, and the General card's "Guest state (QMP)" row
(~587-590, now `Visibility="{Binding ShowGuestState, ...}"` as of
#76) is visible at exactly the same time - both read the same
`GuestDetail` value, so a running QEMU Environment shows it twice.
#76's own fix only addressed the *stopped* case (the row used to be
visible-but-blank then); it did not notice this pre-existing,
running-state duplication, since hiding the row while stopped was the
reported bug at the time.

Fix (deliberately deferred to whichever PR next touches this card,
not done as its own tiny PR): remove the General card's "Guest state
(QMP)" row entirely (both the label and value `TextBlock`, and the
now-unused `Grid.RowDefinition` that leaves) - the tile already covers
this while running, and the row no longer has anything to show while
stopped either way. `VmListItem.ShowGuestState` would then have no
remaining caller and can go with it, unless something else grows a
use for it first.

## Resolved (2026-12-29): guest state (QMP) duplicate row

Fixed in #80 (phase 1 PR 4), exactly as the fix above describes - the
General card's "Guest state (QMP)" row and `VmListItem.ShowGuestState`
are both gone.

## Open item: "?" guide links open raw Markdown in Notepad, not a formatted page

Phase 1 PR 5 (#81) wired the Developer/Classic editors' own "?" links
to real `docs/*.md` content via `GuideLinks.Open` - notepad.exe,
showing the file's raw Markdown source (`#`/`-`/`` ` `` characters and
all), not a rendered page. This was the deliberate, low-risk choice
for PR 5 itself (reusing `OpenEngineLogButton_Click`'s own existing
notepad.exe pattern rather than building a new viewer), not an
oversight - but it is not what a 1.0 release should ship as the final
experience for a feature meant to read like a short in-app help
article.

Before 1.0, consider rendering these as a real formatted page instead
- `WebView2` is already a dependency (`TerminalControl`'s own Console
tab already uses it, see `UHP.Desktop.csproj`'s own WebView2
`PackageReference` and its "Phase 5's own terminal" remarks), so a
small Markdown-to-HTML pass feeding a second `WebView2` instance (or a
shared one) is the obvious route rather than adding a different
rendering technology just for this. Not started - no spike has been
done on whether a Markdown renderer dependency is worth adding, or
whether something hand-rolled covers the plain Markdown these 7 files
actually use (headings, lists, bold, code spans/blocks - no tables or
images) without one.

## Note (2026-12-30, #72 triage): `CheckKnownFail`/`knownFailCount` is dormant - nothing is currently quarantined

Checked directly (`UHP.SelfTest/Program.cs`): the one-off `CheckKnownFail`
quarantine mechanism issue #72 asks to "eliminate every check ever
quarantined with" was removed once `guest-images-v2` (PR #22) fixed the
single check it ever covered (see this file's own `/proc`/`/sys` section
above) - `knownFailCount`/the summary's own "KNOWN-FAIL" label were left in
place afterward "in case a future issue needs the same mechanism again"
(the removal comment's own words), but nothing has reused it since, and
grepping the whole repo for `CheckKnownFail`/`KnownFail` finds no other
call site. So #72's own "eliminate every quarantined check" requirement is
already true today - there is nothing left to eliminate.

**Decision: leave `knownFailCount` and the "KNOWN-FAIL" summary label in
place, dormant.** It costs nothing to keep (one counter, one summary
column, always 0), and removing it would also remove the one place a
future genuinely-quarantined check would plug into without reinventing the
mechanism - consistent with the intent the original removal comment
already recorded. No code change from this finding.

## Resolved (2026-12-30, #72 triage): stale `publish\riscv-emu\riscv-emu.exe` going unnoticed

Found while manually testing `fix/consolesock-graceful-close-on-exit`
(#87) in a real, isolated UHP.Desktop instance: a brand-new Environment
picked up `UHP\publish\riscv-emu\riscv-emu.exe` by default
(`AppSettings.DefaultRiscvEmuDir`) and failed immediately with "unknown
option --console-port" - that copy was a build from 2026-11-27, from
before #84 added `--console-port` at all. Root cause: `finish.ps1`
rebuilds+version-checks `riscv-emu.exe` only inside the `riscv-emu/`
checkout itself; only `package-portable.ps1` ever wrote
`publish\riscv-emu\riscv-emu.exe`, and nothing ever re-ran it locally
after the one time someone did, so it silently drifted behind `main`.
The release zip (`release.yml`) was never affected - it always builds
riscv-emu fresh on a clean CI checkout before bundling.

**Fixed** in `fix/refresh-bundled-riscv-emu`: `finish.ps1` now refreshes
`publish\riscv-emu` from the same `riscv-emu.exe` it just built and
version-checked, every run, if that folder already exists locally (never
creates it - that stays `package-portable.ps1`'s own opt-in step), and
verifies the refreshed copy's own `--version` again afterward. The copy
logic itself was pulled out of `package-portable.ps1` into a new shared
`scripts/riscv-emu-bundle.ps1`, dot-sourced by both, instead of
duplicating it. Also refuses (throws, kills nothing) if the bundled
`riscv-emu.exe` is currently backing a running guest - since #84/#87, a
riscv-emu guest can keep running fully detached from UHP, and overwriting
a running .exe's on-disk bytes would desync the file from what is
actually executing without any error at all.

**Idea, not implemented**: `RiscvEmuLocator.LooksLikeRiscvEmuDir` (and
its QEMU equivalent) only check that the expected files exist, never
their version - `finish.ps1`'s own fix above only helps the one bundled
copy it knows to look at (`publish\riscv-emu`), not a `RiscvEmuDir`
pointed anywhere else (a different portable install, a stale manual
checkout). A warning on the Engines page when a located/configured
engine's own reported version looks suspicious (can't build a kernel/host
build, or EngineId's own version check fails some other way) would catch
this class of problem at run time instead of relying on every local dev
environment staying disciplined about re-running a packaging script.
Deferred - no concrete design yet (what counts as "suspicious" without a
good notion of "expected version" at runtime is the open question), and
not blocking anything today.

## Idea, not implemented: manual NIC model override in the Developer editor

`VmProcessManager.NicModelFor` picks the `-device` model for the
`-netdev user,id=net0` backend from `Platform.MachineType` alone
("virt" -> `virtio-net-device`, everything else -> `e1000`) - confirmed
directly (2026-12-31) against real `qemu-system-riscv64`'s own QMP
`info qtree` that this is the correct default for every machine type
this project's own kernels actually target today. A manual override
(a Developer-editor field letting a user pick a different NIC model
explicitly, the same "automatic, with an Override..." pattern the
Firmware section already uses for UEFI) would help anyone pointing a
Developer Environment at a different guest kernel/image than this
project's own - one that, unlike `linux-riscv-emu.config`, *does*
enable `CONFIG_PCI` and expects `virtio-net-pci`/`e1000` even on a
"virt" machine type. Not implemented now - no concrete UI design yet,
and nothing in this project's own test matrix currently needs it.

## Open item (noted during #67, not implemented): export/import (#68) needs to decide what happens to `Platform.PortForwards`

v1.0 roadmap item 3 (#67, port forwarding/hostfwd) added
`Platform.PortForwards` - a list of host-port -> guest-port rules, with
a chosen host address (defaulting to loopback-only). Whenever #68
(export/import an Environment) is actually designed, it needs to decide
explicitly what happens to this list on import, rather than silently
carrying it over: a host port that was free on the machine the export
came from can easily already be taken (by another Environment, or an
unrelated program) on the machine it is imported into - the same
collision #67's own Save-time warning / Power-On-time block already
guard against for a single machine, but import is the one path that
hands a whole rule set to a different machine at once, possibly many
rules in one step. Not designed here - just flagged so #68's own design
pass does not overlook it.

## Resolved: column-width persistence removed entirely - no DataGrid column in this app was ever actually resizable

A real user's own `settings.json` (2026-12-31) showed Storage's own
Format/Virtual size/Size on disk columns rendered clamped to a couple
of characters each ("Fc", "Vi", "Si") - the same symptom #93's own
Networking fix addressed, but #93's star/pixel-key-separation fix could
not catch this one, because these columns' own set of headers never
changed, so the fingerprint it added still matched and the stale,
tiny saved pixel value was faithfully restored exactly as before.

Investigating why a value this bad was ever saved in the first place
found the actual root cause, for both grids: `App.xaml`'s own
`DataGridColumnHeader` style replaces the whole default `ControlTemplate`
with a plain `Border` + `ContentPresenter`, never including the two
named `Thumb` parts (`PART_LeftHeaderGripper`/`PART_RightHeaderGripper`)
WPF's own `DataGridColumnHeader.OnApplyTemplate` looks for to wire up a
resize drag at all. Since this style has no `x:Key`, it is the implicit
default for every `DataGridColumnHeader` in the whole app - meaning no
column, in any of the four DataGrids this app has (Environments,
Storage, Networking, Recent Tasks), has ever actually been resizable by
dragging in the real running app. An earlier investigation (#93's own
follow-up note, since superseded by this entry) had guessed this might
be Networking-specific ("unlike Environments/Storage/Recent Tasks") -
that guess was wrong; it is the one shared style, not anything grid-
specific, and Storage's own bug here is the proof.

Given that, persisting a column width nobody could ever actually set by
hand had no upside and a real, demonstrated downside (a bad value, once
saved by any means, could never be corrected by the user and would keep
getting reapplied forever) - removed entirely rather than patched again
per grid: `MainWindow.xaml.cs`'s `ResizableGrids()`/`RestoreColumnWidths()`/
`SaveColumnWidths()`, `AppSettings.ColumnWidths`/`ColumnSetFingerprints`,
and `ColumnWidthPersistence.cs` are all gone. Any such keys still
present in an existing `settings.json` are silently ignored on load
(unmapped JSON properties) and never written back out once anything
calls `AppSettings.Save()` again.

Not resolved here, and not needed for this fix: whether column resize
is actually a feature worth having (restoring working `Thumb` parts to
the header template) is a separate, future decision - this entry is
only about no longer persisting widths that were never genuinely
user-set to begin with. **Decided shortly after this entry was written:
see "Open item: auto-size grid columns to their content" below -
manual resize is explicitly not wanted; the direction is auto-sizing
instead.**

## Open item: auto-size grid columns to their content (Phase 1 - visual polish)

Decision (2026-12-31, following the column-width-persistence removal
above): manual column resize is not a feature this app wants at all,
for any of its four DataGrids (Environments, Storage, Networking,
Recent Tasks) - not "fix the missing resize grip," not "bring back
persistence once resize works." Instead, column widths should size
themselves automatically to their own content: wide enough that no
cell's text is ever truncated, with genuinely free leftover space
divided sensibly among columns, rather than each column's width being
either a fixed pixel guess or a fixed star ratio chosen once by hand
in XAML and never revisited.

Not implemented here - this is explicitly a task for a future PR under
Phase 1 (visual polish), not part of this fix. Whatever that PR turns
out to need (e.g. `DataGridLengthUnitType.Auto`/`SizeToCells` per
column, `MinWidth` derived from a header's own measured text, a
one-time content-aware pass after data loads, or something else once
actually investigated) is a decision for that PR to make, not
prescribed here.
