# Roadmap to v1.0

v0.8.0 is the current release. This is a planning document, not a
commitment to a date - each goal below is scoped so its own "done"
line is checkable by someone other than whoever implemented it,
without having to re-read the whole implementation first.

## 1. A third engine: VirtualBox

Fulfills `vision/VISION.md`'s own roadmap item 5 ("a third engine...
to prove the engine interface") - the real test of `IEngine` is
whether it generalizes to something genuinely different from QEMU and
riscv-emu, not just two engines that already happen to fit the same
shape.

**Scope**: only VirtualBox's own GPLv3 base package (the normal
installer from virtualbox.org, or the distro package). The Extension
Pack (PUEL-licensed - USB 2.0/3.0, disk encryption, NVMe, cloud
integration) is never bundled, never required, and never
auto-downloaded by anything this project ships; an Environment that
needs it is simply out of scope for the VirtualBox engine, the same
way UEFI/OVMF is out of scope for riscv-emu today.

**Likely shape** (not finalized - the actual implementation may
reveal a cleaner split): a new `VBoxEngine : IEngine`, driving
`VBoxManage` (VirtualBox's own scriptable CLI - no COM/XPCOM API
binding needed, the same "drive the real CLI, not a private API"
approach `VmProcessManager` already takes with `qemu-system-*.exe`).
`GetConfigSchema` only exposes what VirtualBox's base package actually
supports; anything Extension-Pack-only is never offered as a choice at
all, not shown-then-rejected at Start time.

**Done when**:
- `VBoxEngine` implements every member of `IEngine` with no
  not-implemented stub left anywhere in it.
- At least one full vertical slice works end-to-end through the real
  UI: create a VirtualBox Environment from the New Environment wizard,
  Power On, see live console output, Shut Down/Force Stop, Delete -
  the same lifecycle QEMU/riscv-emu Environments already have.
- `EngineCapabilities` accurately reflects what the GPLv3 package can
  and cannot do (no Extension-Pack-only fields ever offered).
- `UHP.SelfTest` has real coverage for the VirtualBox engine, not just
  QEMU/riscv-emu as today.
- README's own Status section lists VirtualBox as a working engine,
  with the same "what works / what doesn't" honesty the QEMU/riscv-emu
  entries already have.
- A fresh machine with only the GPLv3 VirtualBox package installed
  (no Extension Pack) can complete the full vertical slice above with
  no missing-feature error for anything the UI actually let the user
  configure.

## 2. QEMU snapshots (qcow2)

**Scope**: QEMU Environments backed by a `qcow2` disk only - `qemu-img
snapshot`/QMP's own `snapshot-save`/`snapshot-load`/`snapshot-delete`
equivalents. Not in scope: riscv-emu (its disk format is always flat
`raw`, which has no internal snapshot capability at all - this is a
real engine capability gap, not an oversight to "fix" later) or a
`raw`-backed QEMU Environment (same reason).

**Open decision - NVRAM for UEFI Environments**: QMP's own
`snapshot-save` (a live, running-VM snapshot via `savevm`) requires
every writable disk attached to the VM to itself support internal
snapshots - and a UEFI Environment's NVRAM variable store (the `.fd`
file `Firmware.UefiProfile` points at) is always flat `raw`, the same
capability gap as a `raw`-backed main disk. Two ways to resolve this,
not decided yet:
1. Convert the NVRAM store to `qcow2` too, so a live snapshot can
   cover it the normal way; or
2. Restrict snapshotting to stopped UEFI Environments only (NVRAM is
   then just copied as a plain file alongside the disk snapshot,
   never needing live internal-snapshot support).
**Resolved when**: one of the two is chosen and documented here (or
in `EngineCapabilities`'s own doc comment for `SupportsSnapshots`),
with a reason - before any snapshot UI ships for a UEFI Environment,
not discovered as a bug after it does.

**Done when**:
- A running or stopped QEMU Environment on a `qcow2` disk can take a
  named snapshot, list its existing snapshots, restore one, and delete
  one - all from the UI, not just a `qemu-img` command typed by hand.
- The NVRAM open decision above is resolved, and a UEFI Environment's
  snapshot behavior matches whichever option was chosen - not silently
  broken or silently excluded.
- `EngineCapabilities` gains a `SupportsSnapshots` flag so the UI can
  hide this entirely for riscv-emu and for a `raw`-backed QEMU
  Environment, rather than offering it and failing.
- Deleting an Environment with snapshots still works predictably
  (either blocks with a clear reason, or deletes all of them along
  with the disk - decided and documented, not left as whatever happens
  to occur).
- `UHP.SelfTest` covers create/list/restore/delete, including the "not
  supported for this disk format/engine" case and a UEFI Environment's
  NVRAM behavior.

## 3. Networking: port forwarding (hostfwd)

**Scope**: QEMU's own user-mode NAT `hostfwd` rule
(`-netdev user,hostfwd=tcp::<host>-:<guest>`) - a list of host-port ->
guest-port rules per Environment, editable from the Networking page
(today read-only) **and** the Classic editor's own Network section -
not an either/or. Goal 5's Classic mode hides the Networking page
entirely, and port forwarding (SSH, RDP into a classic VM) is exactly
the kind of thing an ordinary, non-advanced user needs - so the
Classic editor's own Network section is not an optional second place
to find this, it is the one a Classic-mode user actually has. The
Developer editor gets it too, same as every other Network field.
riscv-emu's own NAT backend (`src/net.c`) does not implement port
forwarding today - either implement the same concept there too, or
scope this item to QEMU only and say so plainly in both the roadmap
and the README, rather than silently.

**Done when**:
- At least one rule can be added, edited, and removed per Environment,
  and actually works (a host-side `curl`/`nc` against the forwarded
  port reaches a real service running in the guest).
- Rules are addable/editable/removable from the Classic editor's own
  Network section, not only from the (Classic-mode-hidden) Networking
  page - confirmed by actually adding a rule in Classic mode without
  ever visiting the Networking page.
- The Networking page shows each Environment's own rules, not just the
  NAT/none mode it shows today.
- `UHP.SelfTest` has a real, working end-to-end check (host connects
  through a forwarded port, gets a real response from the guest) - not
  just "the config round-trips," which proves nothing about whether
  forwarding actually works.
- Decided and documented whether riscv-emu gets this too, or is
  explicitly out of scope for v1.0.

## 4. Export / import of an Environment

**Scope**: a single Environment's own configuration (not its disk
image, unless explicitly requested per-export) as a portable file
someone can hand to another machine or another UHP install, and import
back. Distinct from the existing, one-time legacy-data import
(`AppPaths.ImportLegacyConfigs`, for the old `%APPDATA%\QemuManager`
layout specifically) - this is a general, repeatable, per-Environment
feature.

**Security**: an imported Environment can carry QEMU `Workload.ExtraArgs`
that write to arbitrary files on the importing machine (e.g. `-chardev
file,path=...`, `-pflash file=...`) - a config file handed over by
someone else is not inherently trustworthy input. Before the first
Power On of a freshly-imported Environment, show the imported Extra
arguments explicitly and require the user to review/confirm them (not
a generic one-time "this came from outside" notice that doesn't
actually show what they're agreeing to) - the same spirit as a browser
warning before running a downloaded executable, specific enough to
actually inform the decision.

**Done when**:
- Export produces one file (a reasonable container - plausibly a zip
  of the Environment's own JSON config plus, as a clearly-labeled
  optional checkbox, its disk image) that round-trips through Import
  on the same machine with no data loss (deep-equal to the original,
  the same bar `UHP.SelfTest`'s own backward-compatibility check
  already holds the Settings editor to).
- Import on a machine with neither engine installed fails with a
  clear, specific message (which engine/version is missing), not a
  silent partial import or a generic crash.
- Importing an Environment whose name collides with an existing one
  is handled the same way New Environment's own naming already is
  (`VmService.SuggestEnvironmentName`/`IsNameTaken`), not two
  Environments secretly sharing one name.
- The Extra-arguments review/confirm step above exists and actually
  blocks the first Power On of an imported Environment until
  confirmed - verified by importing one with a file-writing Extra
  argument and confirming Power On is blocked until reviewed.
- `UHP.SelfTest` covers export-then-import round-tripping for at least
  one Environment per engine.

## 5. Redesigned frontend: a genuinely simple mode for a classic VM

UX-2 (the Classic/Developer editor split, the New Environment wizard,
the Settings tab) already did the first half of this - `FEATURE-AUDIT.md`
lists where it still falls short: merge-worthy duplicate cards on the
Summary tab, a stale "Edit" label, a Console button that opens two
different kinds of window depending on prior state, a new-UEFI path
hidden behind the wrong wizard card, a hand-maintained command preview
that can drift from what actually launches, and two independent
validation paths (Save-time vs. Power-On-time) that can disagree.

**Principle** (user's own framing): the base case should be as simple
as possible; advanced functionality should be easy to find, not
hidden or removed. This is not "simplify by deleting" - it's "the
Classic editor and the main Environment list should need nothing an
OS-installing newcomer wouldn't already expect, and everything else
should be one click away (an 'advanced' toggle, a Developer template,
a Settings tab), not three."

**Mode selection** (new, 2026-12-29): on first launch, UHP asks "How
will you use UHP?" with two choices - "Classic virtual machines" or
"Development (kernel, bare-metal, UEFI, debugging)". The choice is
saved and can be changed later from Settings.

- **Classic mode**: the Navigator shows only Environments, Storage,
  and Host - Networking and Engines stay hidden (both are advanced/
  engine-specific today, per `FEATURE-AUDIT.md`). The detail page has
  Summary/Console/Settings only, no Monitor tab. Summary's General
  card omits Config file and Guest state. The New Environment wizard
  shows only the "Operating system" card, plus an unobtrusive "More
  options..." - either switches to Development mode outright, or
  reveals the other cards without changing the saved mode (an
  implementation choice to make when this is actually built, not
  decided here; either way keeps "advanced is one click away," just at
  a different scope).
- **Development mode**: everything as it is today, plus the new
  fourth "UEFI development" wizard card decided in `FEATURE-AUDIT.md`
  item 5.

**Missing engine**: Classic mode hides the Engines node, and even in
Development mode a user may never think to look there. If an engine a
new Environment needs (QEMU today; VirtualBox once goal 1 lands) isn't
installed or found, that must surface as a clear, actionable message -
what's missing and a direct link to install it or set its path - at
the point the user actually hits it (New Environment, Power On), in
both modes. Not installed-path status quietly sitting only on a page
Classic mode doesn't show, and Development mode users could easily
miss too.

**Done when**:
- Every merge/fix in `FEATURE-AUDIT.md`'s own "Proposed merges and
  simplifications" section is either applied or explicitly rejected
  with a reason (not silently dropped), including the fourth "UEFI
  development" wizard card from item 5.
- The first-launch mode question exists, the choice persists, is
  changeable from Settings, and Classic mode actually hides what's
  listed above (Networking/Engines nodes, Monitor tab, Config
  file/Guest state, the three non-Operating-system wizard cards) -
  confirmed by actually running the app, not just by reading the code.
- A missing/unfound engine shows the actionable message above, in both
  Classic and Development mode, at New Environment and at Power On -
  confirmed by actually running the app with an engine path cleared or
  the engine itself not installed, in each mode.
- **Newcomer test**: someone other than whoever implemented this -
  a colleague, not the author - creates their first VM from an ISO
  unaided. This is the real "done," not a re-reading of the form by
  whoever built it.
- Every advanced/developer-only feature already in the app today
  (GDB, UEFI firmware overrides, extra arguments, machine type,
  accelerator override, engine log, command preview) remains reachable
  within Development mode's Developer template or an "advanced"
  toggle - "easy to find" means never more than one extra click from
  where it naturally belongs, not removed.

## 6. Feature revision: merge duplicates, document everything

**Scope**: act on `vision/FEATURE-AUDIT.md`'s own findings (items 1-9
in its "Proposed merges and simplifications" section), and write real
`docs/*.md` content plus the in-app "?" guide links `vision/NEXT.md`'s
own "DeveloperEditor has no 'Guides' panel" open item already
describes but was deferred out of UX-2 PR 4.

**Done when**:
- Every item in `FEATURE-AUDIT.md`'s merge list has a linked PR (either
  the merge itself, or a dated note explaining why it was rejected).
- `docs/` has real, short (a few paragraphs each) content for at least:
  choosing an engine, bare-metal workloads, kernel/bootloader
  workloads, UEFI applications, debugging with GDB/LLDB - the exact
  topic list `Developer.dc.html`'s own mockup already specified - plus,
  for the classic-VM user introduced by goal 5's mode split, at least
  "Getting started" and "Install Linux or Windows from an ISO."
- The Developer editor's own "?" links point at this real content, not
  removed and not pointing at an empty file; Classic mode's own "?"
  links (goal 5) point at the newcomer-facing docs above.
- No feature in the shipped app has zero documentation anywhere (not
  even a one-line docs/ paragraph) once this item is done.

## 7. A stable, migration-tested data format

**Scope**: `EnvironmentConfig`'s own on-disk JSON shape. v1.0 is the
line after which a schema change must come with a tested migration
path from every prior schema version, not just the newest one or two -
and after v1.0, a breaking (non-additive) change to the format is not
allowed at all; only additive changes (a new optional field with a
safe default) are.

**Done when**:
- `UHP.SelfTest` has a fixture for every schema version that has ever
  shipped (v1 through whatever v1.0 ships as), and a single test loads
  every one of them and asserts it still opens, still saves, and is
  never quarantined as corrupt.
- A documented, explicit rule (in `UHP.Core`, next to
  `EnvironmentMigration` itself, not just in this roadmap file) states
  that no field is ever removed or repurposed after v1.0 - only added,
  with a default that makes an old file's absence of it unambiguous.
- The quarantine mechanism (`AtomicFile.QuarantineCorruptFile`,
  `EnvironmentMigration.LooksLikeNewShapeMissingSchemaVersion`) has a
  regression test proving it still correctly distinguishes "genuinely
  corrupt" from "an older, valid schema version" for every version in
  the fixture set above - not just the one or two versions it was
  originally written against.

## 8. No known data-loss or output-loss bugs; no flaky SelfTest checks

**Scope**: close out every "Known issue" in `vision/NEXT.md` whose
title or body describes actual data loss, output loss, or corruption
(not a cosmetic/UX issue), and eliminate every SelfTest check that is
currently flaky (fails intermittently without a real product bug
behind it) or was ever quarantined with `CheckKnownFail`/an equivalent
mechanism. Includes riscv-emu's own console-on-reattach gap (stdio
pipes, not a socket like QEMU's own TCP console) - a running
riscv-emu guest's console output is permanently lost the moment UHP
itself restarts or reattaches, which is real output loss, not a UX
nit.

**Done when**:
- `vision/NEXT.md` has no open "Known issue" describing data loss,
  output loss, or corruption - each either has a linked, merged fix,
  or has been re-investigated and confirmed not to be real (with that
  conclusion recorded, not just the item deleted).
- riscv-emu's console survives a UHP restart/reattach the same way
  QEMU's already does - concretely, `RiscvEmuProcessManager` talks to
  the running guest over a socket (the same shape as QEMU's own
  console channel) instead of the stdio pipes it uses today, and
  `ConsoleAvailability.NoLiveConsole` is no longer reported for a
  still-running riscv-emu guest after a reattach.
- `UHP.SelfTest` has zero `KNOWN-FAIL`/`SKIP` results on a normal run,
  and zero checks that have ever needed a retry loop to pass
  reliably in CI.
- A dedicated flake-hunting run (the existing stress-test pattern
  already used for the fast-exiting-guest and multi-hart-race fixes -
  many consecutive runs in a row) passes cleanly for every check that
  was ever flagged as occasionally flaky.

## 9. UEFI console: fix the reattach/escape-sequence root cause (TtyTerm)

**Scope**: `vision/NEXT.md`'s two related, not-yet-unified open items:
"UEFI terminal type TtyTerm (Option A)" (OVMF's console defaults to
`VT-UTF8`, which doesn't support Delete/Home/End/Insert at all -
worked around today by an escape-sequence allowlist in
`VmProcessManager.SendInput`) and "UEFI console on reattach: previous
screen content is missing" (found during manual testing of #50,
suspected - not confirmed - to be the same underlying gap).

**Done when**:
- Either OVMF's console is switched to `TTY Terminal` and confirmed,
  by actually testing it (not just reading OVMF's own menus), to (a)
  persist across at least three consecutive reboots and (b) support
  Delete/Home/End/Insert correctly, making `AllowedUefiEscapeSequences`
  unnecessary - or this is confirmed not to be viable, with the actual
  blocker documented, and the existing allowlist is kept as the
  permanent fix instead of a workaround.
- The reattach screen-loss bug is independently confirmed fixed or
  not fixed by the above - "probably the same underlying gap" from
  `vision/NEXT.md` is resolved to an actual yes or no, not left as a
  guess.
- If the reattach bug turns out to be unrelated to TtyTerm, it still
  gets its own real fix before v1.0 (it's listed as a Known Issue in
  the v0.8.0 release notes specifically because it wasn't fixed yet) -
  not carried forward into v1.0's own Known Issues.

## 10. Visibility: a README that sells the project, GitHub Pages

**Scope**: `vision/NEXT.md`'s own "Open item: project visibility"
checklist, which already covers this in full detail - repeated here
only as the v1.0 gate, not re-specified:

**Done when**:
- The GitHub repo has a real description and topics set.
- README has real, user-approved screenshots (not placeholders, not
  committed without the explicit "screenshot approved"/"screenshot
  schválený" CLAUDE.md already requires).
- A tagged release exists with real, user-facing release notes (the
  v0.8.0 process this project just went through for the first time is
  the template - `release.yml`'s own draft-from-repo-notes workflow).
- A GitHub Pages site for the project exists and is registered with
  Google Search Console.
- Posting to r/RISCV, r/emulation, and Hacker News happens only after
  every item above is real and live - not before, and not automatically
  as part of "done" (that's a decision for the repo owner to make at
  the time, not something to script).

## 11. riscv-emu on Linux: a real `.deb` package, installable via `apt`

**Scope**: riscv-emu itself (the standalone emulator binary, not UHP
Desktop - which stays Windows-only until after v1.0, see below)
already builds and passes its own test suite on Linux (the
`emulator-linux` CI job, `ubuntu-latest`) - this item is about
*distributing* that existing, already-working Linux build as a real
package, not about porting anything new.

**Done when**:
- Every tagged release attaches a `.deb` package for riscv-emu (Linux,
  x86_64 at minimum) alongside the existing Windows portable zip -
  built and tested in CI (the same `emulator-linux` job, extended to
  package rather than just build/test), not assembled by hand.
- A real APT repository exists that a person can add once (hosted on
  this project's own GitHub Pages, or a registered Ubuntu PPA) and
  then run a plain `apt install riscv-emu` (or whatever the package
  ends up named), with upgrades picked up by the normal `apt update &&
  apt upgrade` - not a one-off `dpkg -i` of a manually downloaded file
  as the only install path.
- The installed package's own `riscv-emu --version` matches the git
  tag it was built from - the same version-matches-HEAD guarantee
  `finish.ps1` already holds the Windows build to.
- Documented in README (Linux install instructions, next to the
  existing Windows ones) and in the release notes template, so this
  doesn't silently bit-rot the way an undocumented manual step would.

## Explicitly after v1.0, not before

Per the user's own instruction:

- **UHP Desktop itself on Linux** - a full port of the desktop app,
  either via Avalonia (a native, cross-platform .NET UI) or a web UI -
  stays deferred past v1.0. This is distinct from item 11 above
  (riscv-emu's own Linux packaging, which is in scope for v1.0):
  riscv-emu already runs on Linux today; UHP Desktop itself does not,
  and porting it is a materially larger effort than packaging an
  already-working Linux binary.
- **A CLI and a plugin system** stay deferred past v1.0 too -
  `VISION.md`'s own roadmap already lists plugins last ("only after
  that, if needed").
- **Hyper-V as a fourth engine** is a candidate worth considering after
  v1.0, not committed to and not ruled out - it's Windows
  Pro/Enterprise/Education only (unavailable on Windows Home at all,
  unlike QEMU/VirtualBox/riscv-emu), a real deployability constraint
  to weigh before deciding.
- **No winget package for UHP Desktop** - not planned at all, at any
  point, per explicit instruction (the portable-zip-plus-GitHub-release
  distribution model stays the one supported way to get UHP Desktop
  itself; riscv-emu's own APT distribution above is a separate,
  narrower thing specific to that one binary).

## Suggested v1.0 milestone breakdown (for review, not yet created)

A GitHub Milestone "v1.0" with one issue per roadmap item above (11
issues: engine, snapshots, port forwarding, export/import, simple-mode
frontend, feature-merge/docs, stable data format, no known data-loss
bugs, UEFI TtyTerm fix, visibility, riscv-emu Linux packaging) is the
natural first cut - each issue's own body would just be that item's
"Scope"/"Done when" text from this file, so the two stay in sync by
construction rather than by hand-copying. Items 1 (VirtualBox engine)
and 5 (simple-mode frontend) are large enough that they would likely
each split into several issues once actually scoped into PRs, the same
way UX-2 split into 4 PRs during planning rather than shipping as one.
No issues are created yet - this is something to decide together once
the audit above has been reviewed, per the user's own instruction.

## Suggested order of work (repo owner, 2026-12-29)

1. **5 + 6** (simple/Development mode split, and the feature-merge +
   documentation it depends on) - the frontend reshuffle every other
   goal's own UI surface (wizard cards, Settings tab, docs links)
   should land on top of, not be reworked around later.
2. **7 + 8** (stable/migration-tested data format, and no known data-
   loss/output-loss bugs incl. riscv-emu's console-reattach fix) -
   closing these out before adding more config-shape-touching features
   (snapshots, export/import) means those features are built against
   a format and a reliability bar that's already settled, not one
   still moving underneath them.
3. **2, 3, 4** (QEMU snapshots, port forwarding, Environment export/
   import) - the three concrete new capabilities, once the ground
   under them (order 1-2 above) is stable.
4. **1 and 9** (VirtualBox third engine; UEFI TtyTerm/reattach
   root-cause fix) run in parallel - the engine is the largest single
   effort and doesn't block or get blocked by anything else left, and
   the UEFI console fix is self-contained enough to proceed alongside
   it.
5. **11 and 10** (riscv-emu Linux packaging; visibility - README,
   screenshots, GitHub Pages) last - both are self-contained and don't
   gate anything else in this list.
