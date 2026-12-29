# Feature audit (as of v0.8.0)

A complete inventory of every feature UHP Desktop actually has today,
read directly from the running UI and the code behind it - not from
memory, a changelog, or an earlier plan. For each feature: where it
lives in the UI, who it's realistically for, whether it overlaps
another feature, and a merge/keep/move/remove suggestion. The audit
itself makes no changes - see the end of this file for the proposed
merges and simplifications, which the repo owner reviews and decides
on separately.

"Advanced" below means: a setting or action a classic-hypervisor user
(someone who just wants to install an OS and click Start) never needs
to touch, as opposed to someone doing kernel/bootloader/bare-metal/
firmware work, who the Developer template and the Monitor tab are
built for.

## Navigator (left sidebar)

| Feature | UI path | For | Overlaps | Suggestion |
|---|---|---|---|---|
| Host node | Navigator → Host | Everyone (host facts: OS, CPU, memory, free disk, WHPX) | Host CPU/Memory also shown per-Environment on Summary; Running/Total also shown here | Keep - this is the one place for host-wide totals, the others are correctly per-Environment |
| Environments node | Navigator → Environments | Everyone | - | Keep |
| Storage node | Navigator → Storage | Disk images across every Environment | - | Keep |
| Networking node | Navigator → Networking | Advanced (read-only today) | - | Keep, but see "no port forwarding" below |
| Engines node | Navigator → Engines | Advanced (QEMU/riscv-emu install path, version, status) | Engine info also shown per-Environment (Summary/Hardware cards) | Keep - this is install-level status, the others are per-Environment facts |

## Top bar

| Feature | UI path | For | Overlaps | Suggestion |
|---|---|---|---|---|
| Search box | Top bar | Everyone (filters the Environment list by name) | - | Keep |
| Settings button (gear icon) | Top bar → gear | Advanced (riscv-emu Shut Down timeout; app version) | QEMU/riscv-emu install paths used to live here, moved to Engines page | Keep as-is - genuinely general, not engine-specific, settings |

## Environment list (toolbar + context menu + grid)

| Feature | UI path | For | Overlaps | Suggestion |
|---|---|---|---|---|
| New Environment | List toolbar "+ New Environment", or right-click empty space | Everyone | - | Keep |
| Power On / Shut Down / Force Stop | List toolbar, detail page toolbar, context menu (all three places, same handlers) | Everyone | Three separate but consistent entry points to the same action | Keep - this triplication is deliberate and already consistent, not drift |
| Console (list toolbar button) | List toolbar / context menu | Everyone | Already unified: always opens the detail page's own Console tab (`ConsoleButton_Click`'s `Stream` case) - `OpenConsoleWindow`'s only call site is the Console tab's own "Pop out" button, the one deliberate second window | **Correction (2026-12-29): this row was wrong** - see merge item 4 below, nothing left to fix |
| Edit / Delete | List toolbar, detail page, context menu | Everyone | "Edit" now opens the Settings tab (not a dialog) - name kept from the old `EnvironmentEditWindow` era | Rename the button to "Settings" to match what it now opens (see merges) |
| Reset UEFI variables | Context menu (only visible when `Firmware.UefiProfile` is set), and again as a button on the Summary tab's General card | Advanced (UEFI-firmware Environments only) | Two places, same action, same condition - not actually a duplicate implementation (one handler, `ResetUefiVariablesButton_Click`, reads `SelectedItem`) | Keep - this is "quick access from two places," not drift |
| Sort/resize columns, column width persisted | Grid header | Everyone | - | Keep |
| Row tooltip (Description) | Hover a row / tree node | Everyone | Same Description also shown on the Summary tab's General card | Keep - a tooltip and a detail-page field serve different moments |
| Double-click a row | List grid | Everyone | Opens the same detail page Edit/Console/toolbar already reach | Keep |

## VM detail page - Summary tab

| Feature | UI path | For | Overlaps | Suggestion |
|---|---|---|---|---|
| Live stats (Host CPU/Memory/Uptime, Speed, Guest Detail) | Summary tab, while running | Everyone | Host CPU/Memory repeated on the main grid's own columns | Keep both - the grid is a scan view, Summary is the focused view |
| Configuration summary (CPU/Memory/Disk/Network text) | Summary tab, while stopped | Everyone | Same facts repeated in the "Hardware" card just below, just differently worded/sized | **Possible merge** - two cards (the stopped-state 4-tile row and the Hardware card) show almost the same five facts right next to each other; see merges |
| General card (Engine, Architecture, Created, Config file, Description, Guest state, UEFI profile + Reset button) | Summary tab | Everyone (Config file/Guest state: advanced) | Engine/Architecture repeated in the Hardware card directly below | **Possible merge** - General and Hardware together list Engine and Architecture twice in two adjacent cards |
| Hardware card (Engine, Architecture, CPU, Memory, Disk, Network, Console) | Summary tab | Everyone | See above | See merges |

## VM detail page - Console tab

| Feature | UI path | For | Overlaps | Suggestion |
|---|---|---|---|---|
| Live terminal (xterm.js via WebView2) | Console tab | Everyone | Also reachable as a separate pop-up window (see below) | Keep |
| Last-run banner (while stopped: start time, duration, exit code) | Console tab, stopped state | Everyone | - | Keep |
| Copy / Clear / Pop out | Console tab toolbar | Everyone (Pop out: more useful for advanced multi-window workflows) | Pop-out opens the same `ConsoleWindow` the list's own Console button can open when no detail page exists yet | Keep - "Pop out" is the one deliberate second window; see merges for the *other* path into a second window |
| "Treat LF as CRLF" (Debug section, Developer editor) | Settings tab → Developer editor → Debug | Advanced (bare-metal/kernel guests with no tty layer) | - | Keep |

## VM detail page - Monitor tab

| Feature | UI path | For | Overlaps | Suggestion |
|---|---|---|---|---|
| GDB card (endpoint, attach command + Copy, "Waiting for debugger") | Monitor tab, while `Debug.GdbEnabled` and running | Advanced (kernel/bare-metal debugging, both engines) | "Waiting for debugger" only ever shows for riscv-emu (QEMU's equivalent is `GetGuestDetailAsync`'s own "paused" QMP status, elsewhere on Summary) | Keep - different engines, different channel, same card is still the right place |
| Performance graph (Host CPU, last hour) | Monitor tab, while running | Advanced/curious | Same Host CPU number shown live on Summary and the grid | Keep - a history graph is a genuinely different view from a live number |
| Engine log (Open / Show in folder) | Monitor tab | Advanced/troubleshooting | - | Keep |

## VM detail page - Settings tab

| Feature | UI path | For | Overlaps | Suggestion |
|---|---|---|---|---|
| Classic editor (Name, Description, ISO, Disk, Memory, CPU, Firmware BIOS/UEFI, Network, "Show advanced") | Settings tab, for an "Operating system"-template Environment | Everyone | Advanced panel repeats Engine/Machine type/Accelerator/Display/Boot order/Extra args, a subset of what Developer always shows | Keep - this is the intended simple/advanced split, not drift |
| Developer editor (Name, Description, workload-type switch, Engine, Architecture, Platform, Workload, Firmware "Automatic + Override", Debug, Extra arguments, command preview) | Settings tab, for a "Kernel/bootloader" or "Bare-metal" template Environment | Advanced | Command preview is a second, hand-written reconstruction of the real argument list (`vision/NEXT.md`'s own open item) - can drift from what actually launches | **Known risk, not yet fixed** - see merges |
| Save / Cancel, unsaved-changes prompt | Settings tab | Everyone | - | Keep |
| Read-only banner while running | Settings tab | Everyone | - | Keep |

## Host / Engines / Storage / Networking pages

| Feature | UI path | For | Overlaps | Suggestion |
|---|---|---|---|---|
| Host facts + running/total summary | Host page | Everyone | Running/Total also implicitly visible by counting the grid | Keep |
| Engine install status (path, Browse, version, architectures, Environment count, WHPX) | Engines page | Advanced (first-run setup, troubleshooting) | - | Keep |
| Create disk / Add existing disk / Open folder / Remove from list | Storage page | Everyone (Create/Add), Advanced (Remove from list, Open folder) | "Create disk" also reachable from inside the Classic/Developer editor's own Disk field (opens the same `CreateDiskWindow`) | Keep - one dialog, two entry points, already unified |
| App trash card (size, Open, Empty) | Storage page | Advanced (cleanup) | Distinct from the real Windows Recycle Bin, which is where a deleted disk/Environment/NVRAM file actually goes first | Keep, but the distinction from the Recycle Bin is easy to miss - see merges for a wording fix |
| Disk list (Name, Format, Virtual size, Size on disk, Used by, Exists) | Storage page | Everyone | - | Keep |
| Network list (read-only: Environment, Engine, Mode, Guest address, Gateway) | Networking page | Advanced | No way to change anything from here - port forwarding/bridge/custom MAC don't exist at all yet (tracked in `vision/NEXT.md`, and in `ROADMAP-1.0.md`) | Not a duplicate - a genuine gap, see roadmap |

## New Environment wizard

| Feature | UI path | For | Overlaps | Suggestion |
|---|---|---|---|---|
| "Operating system" card | New Environment | Everyone | Opens the Classic editor | Keep |
| "Kernel / bootloader" card | New Environment | Advanced | Opens the Developer editor, `KernelWorkloadRadio` pre-selected | Keep |
| "Bare-metal / embedded" card | New Environment | Advanced | Opens the Developer editor, `BareMetalWorkloadRadio` pre-selected - but the UEFI workload radio sits right next to it in the same editor, so this card is also, non-obviously, the only way to create a brand-new UEFI Environment | **Decided (2026-12-29)**: add a fourth card, "UEFI development" ("Run a .efi application directly in UEFI firmware (OVMF): bootloaders, UEFI Shell, firmware experiments.") - see `ROADMAP-1.0.md` goal 5. Not implemented yet; this audit makes no changes itself |

## Recent Tasks panel

| Feature | UI path | For | Overlaps | Suggestion |
|---|---|---|---|---|
| Collapsible, resizable history list (Task, Target, Started, Completed, Result) | Bottom of the main window, below the Navigator/content area, every page | Everyone | Result's own color (Running/Failed/Warning) duplicates state already visible elsewhere (the grid's status dot, Summary's own live state) | Keep - this is the one place for a chronological history, the others are current-state-only |
| Double-click a row → full detail | Recent Tasks panel | Everyone (a long/truncated Target or Result especially) | `RowDetailWindow` is the same generic "full text + copy" dialog the Storage/Networking pages could also use for their own truncated cells, but don't yet | Keep as-is; reusing `RowDetailWindow` elsewhere (if a truncated cell turns up there too) is a possible future consistency improvement, not tracked as a merge here |
| Hide / Show toggle, user-resizable height (persisted bounds) | Recent Tasks panel header | Everyone | - | Keep |

## Engine-level feature gaps (confirmed directly against `IEngine.GetConfigSchema`/`EngineCapabilities`, not assumed)

These aren't UI duplicates - they're places where the two engines'
own capabilities genuinely differ, confirmed by reading
`VmProcessManager`/`RiscvEmuProcessManager`'s schemas and
`EngineCapabilities` directly:

- **riscv-emu has no multi-CPU support at all** (`SupportsSmp = false`,
  no `Platform.CpuCores`/`Platform.Architecture` in its schema) -
  `DeveloperEditor` already hides the CPU-cores field when Engine is
  riscv-emu (`CpuPanel.Visibility = isQemu ? Visible : Collapsed`),
  correctly. The v0.8.0 release notes briefly misattributed a QEMU-only
  multi-CPU bug fix to riscv-emu before this was caught and corrected -
  a direct product of not having read this schema carefully the first
  time.
- **GDB fields are shown for both engines in the Developer editor**,
  but `IsWaitingForDebugger` is hard-coded `false` for QEMU (its own
  QMP "paused" status already covers the same information through
  Guest Detail on Summary) - correct, not a bug, but easy to assume is
  one without reading `IEngine.IsWaitingForDebugger`'s own remarks.
- **riscv-emu's console cannot survive an app restart** (stdio pipes,
  not a socket like QEMU's) - `ConsoleAvailability.NoLiveConsole`
  already says so explicitly instead of showing a broken-looking empty
  terminal. Tracked as a real fix, not covered by this audit (see
  `ROADMAP-1.0.md`).

## Proposed merges and simplifications

**Decisions (2026-12-29, repo owner):** 1-4, 6, 7, and 8 approved as
proposed below. 5 approved with a specific resolution (a fourth wizard
card, not just a description tweak). 9 deferred - low priority, no
observed bug, revisit later. None of this is implemented yet - see
`ROADMAP-1.0.md` for the work-order these feed into.

1. **Approved. Summary tab: merge the two near-duplicate hardware
   summaries.** The stopped-state "configuration" tile row and the
   "Hardware" card immediately below it both show CPU/Memory/Disk/
   Network - just differently sized and worded. Fold the tile row
   into the Hardware card (or vice versa) so a stopped Environment's
   own hardware appears once, not twice in a row on the same screen.
2. **Approved. Summary tab: merge Engine/Architecture out of "General"
   into "Hardware" only.** Both cards list Engine and Architecture
   today; General should keep only what Hardware doesn't already have
   (Created, Config file, Description, Guest state, UEFI profile +
   Reset button).
3. **Approved. Rename "Edit" to "Settings."** The button/menu item
   still says "Edit" everywhere (toolbar, detail page, context menu)
   from the `EnvironmentEditWindow` era; it has opened the Settings
   tab, not a dialog, since UX-2 PR 4. Purely a label fix - same
   handler, same behavior.
4. **Correction (2026-12-29): this item was wrong, nothing to fix.**
   Re-reading `ConsoleButton_Click` while implementing PR 1 of phase 1
   (`fix/summary-settings-merges`) found that its `Stream` case already
   unconditionally calls `OpenDetailPageFor(item)` then selects the
   Console tab - `OpenConsoleWindow`'s only call site in the whole file
   is `ConsolePopOutButton_Click` (the Console tab's own deliberate
   "Pop out" button), not this handler. There never were two different
   UI shapes for this button; the original audit entry was simply
   mistaken. No code change made for this item.
5. **Approved, with a specific resolution: a fourth wizard card.**
   Today, creating a brand-new UEFI application Environment means
   picking "Bare-metal / embedded" in the wizard, then switching the
   Developer editor's own workload-type control to "UEFI app (.efi)"
   before the first Save - nothing in the wizard itself mentions this.
   **Decided (2026-12-29): add a fourth card, "UEFI development"**
   ("Run a .efi application directly in UEFI firmware (OVMF):
   bootloaders, UEFI Shell, firmware experiments.") - not the
   lighter-weight alternative (a description tweak on the existing
   "Bare-metal / embedded" card) this item originally offered as a
   fallback.
6. **Approved. Unify Developer editor's command preview with the real
   argument builder**, per `vision/NEXT.md`'s own open item - today
   it's a second, hand-maintained reconstruction that can silently
   drift from what `VmProcessManager`/`RiscvEmuProcessManager`
   actually launch. Needs `BuildArguments`'s pure argument-construction
   logic split from its side-effecting UEFI-state I/O first (see that
   open item for the exact shape).
7. **Approved. Unify Save-time and Power-On-time validation.**
   `vision/NEXT.md`'s own "manual test feedback on #50" item 2: a
   Machine type the editor accepts at Save can still be rejected by
   `VmProcessManager`'s own start-time check (e.g. an OVMF profile
   paired with a non-`q35` Machine type) - two independent validation
   paths that can disagree. Same root cause as item 6: logic
   duplicated between the UI layer and the engine.
8. **Approved. Clarify "App trash" vs. the Windows Recycle Bin in its
   own UI.** The Storage page's "App trash" card and the real Recycle
   Bin are two different fallback destinations for a deleted file, and
   nothing on that card currently says so - a one-line hint ("separate
   from the Windows Recycle Bin - used when it isn't available") would
   prevent a user from thinking "Empty" here empties their actual
   Recycle Bin, or vice versa.
9. **Deferred (low priority).** Not a merge, but worth deciding
   alongside the above: whether `EnginesPage`'s per-engine
   "Environments" count and the Host/Summary "Running/Total" count
   should be pulled into one shared small component, since both are
   "how many Environments are in state X" counters computed slightly
   differently today (`VmService.GetEngineStatusesAsync` vs. the Host
   page's own `RefreshHostPage`/`RefreshSummary`). No observed bug,
   just duplicated counting logic - revisit later, not blocking v1.0.
