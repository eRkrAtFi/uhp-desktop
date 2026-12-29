# UHP Desktop – UX design proposal (Dec 2026)

Design mockups for the next UX phases (UX-1: console tab, UX-2: environment editor).
They are a **visual reference, not code to reuse**: the app is WPF/XAML, these are
HTML mockups exported from a design canvas.

## How to read the files

Each `*.dc.html` file is one screen. The markup between `<x-dc>` and `</x-dc>` is plain
HTML with inline styles – read it for layout, wording, colors and spacing. The
`<script type="text/x-dc">` block at the end holds the small amount of mockup logic
(toggles), it is not meant to be ported. `canvas.json` only lists the screens and their sizes.

The files will not render on their own in a browser (they need the design tool's
runtime, `support.js`, which is not included).

## Screens

| File | Screen | Phase |
|---|---|---|
| `Main.dc.html` | **New environment – step 1: choose type.** Three cards: *Operating system* (recommended), *Kernel / bootloader*, *Bare-metal / embedded*. The choice decides which editor opens. | UX-2 |
| `Classic.dc.html` | **Simple editor for a classic OS.** Only: Name (unique, numbered default such as "Operating system 3"), Installation media (ISO), Disk (create new with size in GB / use existing), Memory, CPU cores, Firmware (BIOS / UEFI segmented), Connect to network (NAT). A read-only line "Chosen automatically: QEMU · x86_64 · acceleration WHPX · display in a window · boot from ISO first while it is attached". Everything else is behind a collapsed **Show advanced** (engine, machine type, accelerator, display, extra arguments). | UX-2 |
| `Developer.dc.html` | **Developer editor (bare-metal / kernel / UEFI app).** Workload type segmented control (Linux kernel / Bare-metal ELF / UEFI app). Sections Platform, Workload, Firmware, Debug, Extra arguments. Firmware is chosen **automatically** with a visible badge (e.g. bare-metal ELF on riscv64 virt → "None – UHP adds `-bios none`", with an Override button). Right column: read-only **command preview** of the exact engine command line; UHP's own plumbing lines (`-S`, `-qmp`, `-serial` socket) shown greyed as "managed by UHP", extra arguments go last. "?" links to guides (to be written under `docs/`). | UX-2 |
| `Console.dc.html` | **Environment detail with tabs** Summary / Console / Monitor / Settings. The console is its own tab and fills the whole area (no scrolling page around it – fixes the WebView2 airspace overlap over Recent Tasks). For a stopped environment it shows the **output of the last run, read-only**, with a banner and a run summary ("Last run 22:32:23 · ran 0.5 s · exit code 0"); toolbar Copy / Clear / Pop out. Recent Tasks shows "Ran to completion · Exit code 0" for short-lived guests instead of a red "Started.". | UX-1 |
| `FirstRun.dc.html` | **First launch - "How will you use UHP?"** Two selectable cards, *Classic virtual machines* vs. *Development (kernel, bare-metal, UEFI, debugging)*, one pre-selected by default, a Continue button, and a footer note that the choice is changeable later from Settings (the gear icon). Also shown on an existing install with no mode saved yet - defaults to Development instead of Classic if a Developer-kind Environment already exists. | Phase 1 PR 4 |

## Principles

- Classic OS users see only what a classic hypervisor asks for; everything else is automatic and visible as such, never hidden silently.
- Developer modes show everything, but still with working defaults – nobody should have to know QEMU quirks (like `-bios none`) to run the template.
- The command preview is read-only; the escape hatch is *Extra arguments*.
- Visual language follows the current app: dark theme (#181A1F window
  background, #20232B/#252932 panels and cards, #343a46 borders, #12161D
  input fields - these mockups' own hex values were a close
  approximation, not a pixel-exact match, until UX-3 polish corrected
  this line to the app's real `App.xaml` brushes), primary button
  #2272B5, accent/focus/links #3DA5F4, Power On green #2E7D4F.

Not in the mockups but part of the same phases: Reset UEFI also in the context menu, app-own dialogs instead of system MessageBox (Áno/Nie), F2 rename, Description field, 80x25 terminal for UEFI.
