# CLAUDE.md

Project-specific instructions for Claude Code sessions working in this
repository (`riscv-emu/`, `UHP/`, `vision/`, `docs/`).

## Language

Everything that ends up in the repository - code, comments, commit
messages, documentation - is in English, even when the request for it
arrives in Slovak (or any other language): translate any quoted text
from the request itself rather than carrying it over verbatim. This
has slipped before (a Slovak phrase in a code comment, another in
CLAUDE.md/CONTRIBUTING.md's own screenshot rule) - check anything
quoted from a conversation before it is committed. The one deliberate
exception: a real, locale-dependent string being documented as a fact
(e.g. a Windows dialog's own button captions under a non-English
locale) - quote it as it actually is, do not translate the fact away.

## Temporary files

Any file Claude creates only for its own use during a session (a quick
probe script, a captured log, a scratch output to grep through) goes
under the OS temp directory - `$TEMP`/`$TMPDIR` (or `mktemp`/
`New-TemporaryFile`/the session's own scratchpad directory, whichever
tool is in use) - never directly under `/` or `C:\` themselves. Clean
these up afterward once they are no longer needed, the same as any
other throwaway artifact. Confirmed directly (2026-12-28): `tmp_out.log`
and `C:/tmp_out.log` were both written straight to repo-root-adjacent
drive roots during a manual smoke test instead of the scratchpad - a
repeat of the same mistake behind the pre-existing `tmp_ci_log_app.txt`/
`tmp_extract_initramfs_inspect`/`tmp_pr46_body_unused` already sitting
in `/` from an earlier session, which were left in place rather than
guessed-and-deleted since nothing confirms why they are still there.

## Git workflow

- Never commit or push directly to `main`.
- Every phase or larger change gets its own branch, named `phase/<name>`
  or `fix/<name>`. Commits on it can be frequent; push it anytime as a
  backup - that does not need to wait for the work to be finished.
- When the change is done and green locally (`UHP/finish.ps1`
  for UHP.Desktop/UHP.Core; `make test-all` and `make compare` for
  riscv-emu, as applicable), open a pull request into `main` with a
  summary of the change.
- Before `make test-all` or `make compare` under `riscv-emu/`, always
  dot-source `scripts\dev-env.ps1` first (`. .\scripts\dev-env.ps1`) -
  it puts this repo's own bundled `make` (`tools\w64devkit\bin`, never
  on PATH by default), the real QEMU, and LLVM/clang all on PATH for
  the current shell and prints each one's version. "This tool isn't
  installed" may only be said after actually running this script and
  still not finding it - not from a `make` failure alone, which is at
  least as likely to mean it was simply never on PATH this session.
- Claude opens the pull request itself, with `gh pr create` - the repo
  owner only reviews and merges, never opens one by hand (changed
  2027-01-01; before this, Claude gave the repo owner the title/body as
  plain text to paste themselves). Write the full title and body to a
  temporary file under `%TEMP%` first, pass it via `--body-file`, then
  delete that file once the command has run - never `--body` with the
  text inlined on the command line. If auto mode (or anything else)
  blocks the `gh pr create` call itself, do not try another way around
  it - tell the repo owner and let them open that one PR by hand.
- For UHP.Desktop/UHP.Core specifically, the order is always **commit
  -> `finish.ps1` -> push**, never `finish.ps1` before the commit.
  Confirmed directly to have happened three times in a row otherwise:
  `finish.ps1` run against still-uncommitted work reports a version
  baked from that dirty tree, which no longer matches what actually
  ends up on the branch once that work is committed and pushed
  afterward - `finish.ps1` itself now refuses to run this way at all
  (see its own `-AllowDirty` switch, for local debugging only, never
  when about to report "done"). Every "done" report (to the user, or
  in a PR description) includes the version `finish.ps1` printed from
  `publish\UHP.Desktop.exe`, and that version must contain no
  `-dirty` and must match the branch's own current HEAD - `finish.ps1`
  itself now asserts both before printing it, but the report should
  still say the version, not just "finish.ps1 passed", so a stale one
  is obvious on sight.
- A version string, a PASS/FAIL count, or a CI result reported in a
  commit message, a PR body, or to the user comes only from the actual
  output of a run started in the current session - never estimated,
  assumed, or copied from a different run (a different branch, an
  earlier attempt, a run described elsewhere in the conversation).
  Confirmed directly to have happened (2026-12-19): a PR body claimed a
  specific `finish.ps1`-printed version for a branch that had, in
  fact, never had a single clean `finish.ps1` run - the number was
  copied from a different branch's own successful run from earlier in
  the same session. If the relevant run has not actually completed
  successfully yet, say so plainly instead of filling in a number.
- **"Approval" means the repo owner clicks Merge on the pull request
  themselves, once CI is green - not an approving review.** (A solo
  repo has no second person who could approve the author's own PR.)
  Claude never merges a pull request itself, regardless of how green
  CI is - it opens the PR, confirms CI is passing, and then waits; the
  repo owner merges it whenever they choose to.
- Squash-merge into `main`, then tag and create the release - never tag
  a branch directly, and never tag/release before the merge has
  actually landed on `main`.
- Once a GitHub Release has been published (by the repo owner, not
  left as a draft), never change anything about it - notes text,
  attached files, or its draft/prerelease/latest state - without the
  repo owner's own explicit, separate approval for that specific
  change, even to fix a real mistake found in it. A draft is fair game
  to edit freely while preparing it (see this file's own release-notes
  workflow); a published release is not, regardless of who published
  it or when. Confirmed directly (2026-12-29): `gh release edit
  v0.8.0 --notes-file ...`, run to fix a factual error in the notes
  text, silently rewrote the body of a release the repo owner had
  already published minutes earlier - correcting a real mistake did
  not make editing published, public content without asking for it
  first okay. Found and fixed, show a diff of exactly what changed and
  why, and wait for the repo owner to decide whether to keep it or
  revert.
- `main` is protected on GitHub (see repo Settings -> Branches): changes
  only land through a pull request with a passing `ci-ok` check (a
  summary job that always runs and passes once every other job either
  succeeded or was cleanly skipped - see `.github/workflows/ci.yml`);
  force-pushes and branch deletion are disabled. No approving review
  count is required (there is no second reviewer to require it from) -
  the merge button itself is the approval.

## Documentation

- Every pull request that changes functionality (not a pure refactor,
  test, or CI change) also updates the root [`README.md`](README.md)'s
  own Status section - what works and what doesn't - in the same PR,
  not as a separate follow-up. If a `CHANGELOG` file exists by the time
  you read this, update it the same way, in the same PR.
- A README/doc describing a point-in-time state (an audit, a phase-by-
  phase build log) is not expected to be rewritten after the fact - add
  a dated note or a short "since then" correction instead of editing
  old prose, the same way `UHP/ARCHITECTURE_AUDIT.md` and the
  phase sections in `riscv-emu/README.md` already do. The root
  `README.md`'s own Status section is the one place that must always
  describe the current state, not a historical one.

## Real user data (QemuManager / UHP)

- `publish\data`, under EITHER `QemuManager\` (the pre-rename layout, if
  it still exists locally - see `UHP/scripts/migrate-local-layout.ps1`)
  or `UHP\` (the current one), and the real roaming data folder, under
  EITHER `%APPDATA%\QemuManager` (pre-rename) or `%APPDATA%\UHP`
  (current) - all four locations - are the user's own data: real VM
  configs, settings, and disk images. Claude never writes to any of
  them, deletes, moves, or replaces anything in them, and never runs a
  test (or the app itself, for a demo/screenshot/manual check) against
  any of them directly - not even for "just a quick check," not even
  something that looks like harmless build output living nearby
  (`publish\` itself is gitignored and fine to rebuild; `publish\data`
  next to it is not build output at all once portable mode has ever
  been used there). Demos and tests run exclusively against a separate,
  throwaway `UHP_DATA_DIR` (a temp folder, deleted after; the pre-rename
  `QEMUMANAGER_DATA_DIR` still works too, as a deprecated alias - see
  `AppPaths.ResolveDataDirOverride`) - `UHP.SelfTest` already does this
  itself (see its own `Program.cs` remarks); apply the same isolation by
  hand for anything SelfTest does not cover.
- Real disk images and VM configs went missing from `publish\data`
  between 2026-11-27 and 2026-12-02, with Recent Tasks' own history
  reset to empty around the same time. A full-session audit found one
  clear, earlier incident - a demo Environment written straight into
  the real `%APPDATA%\QemuManager` (which the app's own one-time
  roaming-to-portable migration then copied into `publish\data` too)
  and a backup of that folder later deleted on the user's own explicit
  instruction - but that was weeks before the data confirmed still
  being there on 2026-11-27, so it does not explain this specific loss.
  The actual cause of the 11-27-to-12-02 loss was never found and is not
  being investigated further; the two rules/checks below exist so
  whatever it was cannot do this again, not because the mechanism is
  understood.
- `UHP/publish-safely.sh` (wired into `finish.ps1`) checksums every
  file in `publish\data` before and after `dotnet publish` and fails on
  any difference - that catches the build step corrupting it, not a
  person (or Claude) directly deleting something from it, which only
  the rule above can prevent. `finish.ps1`/`publish-safely.sh`/
  `package-portable.ps1` additionally all refuse to run at all if the
  pre-rename `..\QemuManager\publish\data` still exists locally and
  this folder's own `publish\data` does not yet - that "layout not
  migrated" state would otherwise make a plain publish silently create
  a brand-new, EMPTY `publish\data` right next to the old one that
  still has the real data. The fix in that state is
  `UHP/scripts/migrate-local-layout.ps1`, run once, by hand, by the
  user - never automatically, and never by Claude without being asked.
- The app's own deletions (a disk image, an Environment's own config,
  UEFI NVRAM state) go to the Windows Recycle Bin (`RecycleBin.Delete`),
  never removed outright - recoverable through the one mechanism every
  Windows user already knows. State files it owns (`tasks.json`,
  `disks.json`, `settings.json`, each Environment's own config) are
  written through `AtomicFile.WriteAllTextAtomic` (a temp file + atomic
  rename, never a direct truncate-and-rewrite of the real file) and, on
  a read that fails to parse, the unreadable file is copied aside to
  `<name>.bak` (`AtomicFile.QuarantineCorruptFile`) before the caller's
  own empty/default fallback value is used - so a later save of that
  fallback can never permanently erase the only copy of whatever the
  corruption actually was.

## Manual UI verification before reporting a UI change done

- Before reporting any UHP.Desktop UI change as done (a fix, a new
  control, a layout tweak), actually run the app and drive the real
  control through Windows UI Automation (e.g. `System.Windows.
  Automation` from the `PowerShell` tool - no extra tool needed) rather
  than concluding from reading the code alone. This caught a real bug a
  pure code read missed entirely (2026-12-18: `SettingsSaveButton`'s own
  `IsDefault="True"` let a stray Enter keystroke silently Save a
  brand-new, never-reviewed Environment the instant one landed in the
  Settings tab - reading `NewButton_Click` and everything it calls
  showed no Save call anywhere, because the actual trigger was a
  routed keyboard event, not a code path at all). A screenshot is a
  separate, later step (see "Screenshots and other images" below) -
  this is about actually exercising the control, not about looking at
  it.
- Test data (a demo Environment's own name/description, an ELF/kernel
  path used for a manual UI check) uses realistic paths, not short
  convenient ones - long, with spaces, and with diacritics (e.g.
  `C:\Users\test\Môj Projekt\Testovací Účet\...`) - a short path picked
  for convenience can pass a check that a real one (this repo's own
  checkout path already has both: "claude projects", "reverse
  engeneering qemu") would fail. Confirmed directly (2026-12-19): a
  GDB-card layout bug (a long lldb attach command pushed the Copy
  button AND a live status line both completely past the right edge of
  the window, with no horizontal scroll to ever reach them) was
  invisible to a UI Automation check run against a short, temp-folder
  ELF path, and only showed up once tested with this repo's own real,
  space-containing checkout path - the one the repo owner's own manual
  test actually used.
- Also check the UI at something other than a maximized window (e.g.
  1200px wide, not whatever the monitor's own full width happens to
  be) - a control pushed off-screen only shows up at a realistic window
  size, which is exactly what the same 2026-12-19 bug needed to be
  caught at all. Windows UI Automation finds a control's text by its
  own Name/AutomationId regardless of whether that control is actually
  inside the visible window or clipped out of it - a check that only
  reads `Current.Name`/dumps matching text, without also comparing each
  element's own `BoundingRectangle` against the window's, can report
  success for a control a person running the real app could never
  actually see or click.
- Prefer verifying without putting any window on the user's own
  screen at all: a `UHP.SelfTest` check, a direct API/library call
  (e.g. `PathMatchSpecEx` from `shlwapi.dll` to check a file-dialog
  filter pattern the same way Windows itself matches it, instead of
  opening the real dialog to look at it), or Windows UI Automation
  driving an already-open window without stealing focus. Only fall
  back to an actual window on the user's screen (Windows Explorer, an
  `OpenFileDialog`, a test `UHP.Desktop` instance) when nothing
  window-less can answer the question - always announced to the user
  beforehand, kept small (never maximized/full-screen), and closed
  again immediately once the check is done. Confirmed directly
  (2026-12-30): repeatedly opening and maximizing real file-open
  dialogs on the user's own screen while verifying a Browse-filter fix
  got in the way of their own concurrent work on the same machine -
  the same filter-matching question was answerable from `UHP.SelfTest`
  via `PathMatchSpecEx` without ever showing a window at all.
- Tell the user before launching a test instance - do not just do it
  silently mid-turn.
- Always point the test run at a throwaway `UHP_DATA_DIR` (a temp
  folder, deleted after) - never `publish\data`, `%APPDATA%\UHP`, or
  either one's pre-rename `QemuManager` equivalent, same as every other
  rule in "Real user data" above.
- Check whether the user's own real instance of UHP is already running
  (e.g. a `UHP.Desktop` process already present) before launching a
  test instance. If it is, do not close it, and do not launch a test
  instance alongside it either - wait for the user to close their own
  instance first. (A single-instance Mutex scoped to the data directory
  would in principle let an isolated-`UHP_DATA_DIR` test instance run
  concurrently without touching the user's own instance at all - see
  `vision/NEXT.md`'s own note on this - but that is a later idea, not
  something to rely on now.)
- Afterward, stop only the process(es) the test itself started, by
  their own PID (`taskkill /PID ... /F` or equivalent) - never a
  process found by name alone, which could just as easily be the user's
  own real instance - and delete the temp `UHP_DATA_DIR` itself.
- Any screenshot taken for this still needs the user's own explicit
  "screenshot approved"/"screenshot schválený" before it is ever
  committed - this rule does not relax that one.
- The "done" report says what was actually exercised in the running
  app (which control, which click/keystroke sequence, what was checked
  afterward - e.g. "no file appeared under `vms\` until Save was
  clicked"), not just "fixed" or "tested." The user's own manual test
  of the real build remains the last step before a merge either way -
  this does not replace it, it is what should already have caught the
  bug before asking for that manual test in the first place.

## Manual ad-hoc runs of riscv-emu/QEMU

- Any one-off `riscv-emu.exe`/`qemu-system-*` invocation started by hand
  from a shell for a manual check (not through a script that owns its
  own cleanup, like `UHP.SelfTest` or `scripts/gdb-test.py`) must always
  carry a bound on how long it can run - either `--max <count>` (never
  unbounded/`--max` left at its default of effectively infinite) or an
  external timeout wrapping the invocation. When `--gdb` is passed,
  bound it the same way even though a debugger is expected to attach -
  if the debugger never attaches (or detaches and the session ends),
  the process must not be left waiting forever.
- After the check is done, kill that process explicitly by its own PID
  - never assume the shell session ending takes it with it. A plain
  child process started this way outlives a parent shell that exits
  normally, with nothing to stop it.
- Why: on 2026-12-20, 4 `riscv-emu.exe` processes from earlier ad-hoc
  GDB-attach verification (`--gdb <port> --net --mem 2147483648 --max`
  left unbounded) were found still running hours later, parents long
  dead, one of them holding `riscv-emu.exe` locked and blocking a later
  local rebuild - see `vision/NEXT.md`'s own "Incident (2026-12-20)"
  entry for the full investigation. Not a product bug - `UHP.SelfTest`'s
  own Job Object isolation only wraps processes it launches itself, and
  does not help here.

## Stress-test runs (UHP.SelfTest loop)

- `UHP/scripts/stress-selftest-loop.ps1` repeats an already-built
  `UHP.SelfTest.dll` N times in a row (`dotnet <dll>` directly, not
  through `dotnet build`/`finish.ps1`) to surface anything that only
  reproduces once in several runs. While a stress loop like this is
  actively running in the main working directory, never run `make
  clean`, `dotnet build`/`finish.ps1`, `git checkout`/`switch`, or
  anything else that rebuilds or replaces files under that directory
  (`riscv-emu/`, `UHP/`) from the same shell or a second one - the loop
  is reading the already-published Release DLL (and, for any `riscv-emu`
  scenario it starts, the already-built `riscv-emu.exe`) directly off
  disk on every single iteration; replacing either mid-run risks a
  spurious failure that looks like a real regression but is actually
  just the file being rewritten out from under a still-running process,
  or genuinely corrupting a riscv-emu guest process that is mid-run
  against a binary that is being overwritten at the same time. Let the
  loop finish (or stop it first, by its own PID) before touching the
  main working directory again. A separate git worktree is unaffected
  by this - the loop only ever reads the one directory it was pointed
  at.

## Personal data in committed content

- Nothing committed to this repository - code, tests, documentation,
  commit messages, PR descriptions - ever contains a real path, real
  filename, or other identifying detail from the user's own machine
  (a Windows account name, a SID, a personal filename, a device model/
  serial). In tests and examples needing a plausible Windows path, use
  an anonymized one with the same shape instead (e.g.
  `C:\Users\example\Music\...`, `C:\Users\example\AppData\Local\...`) -
  the structure is what a test usually needs, never the specific name.
- This applies even to a commit later amended, squashed away, or
  force-pushed over: once pushed, the old commit object stays fetchable
  on GitHub by its exact SHA (via the API and the website) regardless
  of whether any branch or PR still points at it - confirmed directly
  (2026-12-13: a regression test's first version used two real paths
  from an actual incident investigation; even after squashing them away
  and force-pushing, both now-orphaned commits remained fetchable by
  SHA). Rewriting history after the fact only cleans up what a branch
  or PR currently shows, not what GitHub has already stored - so get it
  right before the first push, not after.

## Screenshots and other images

- Never add, replace, or edit an image committed to this repository
  (`docs/`, README images, any `.png`/`.jpg`/`.gif`) without being asked
  to - not even to fix a stale one noticed in passing. A screenshot
  captured unsupervised has repeatedly leaked things a published repo
  should not show (the real machine's hostname/username in the app's
  own title bar, a badly cropped window edge) - this happened more than
  once before this rule existed.
- The actual process: Claude prepares the app (starts it, pointed at an
  isolated `UHP_DATA_DIR`, with a demo Environment already set
  up there - never the real data folder, see "Real user data" above)
  and tells the user exactly where to save the file. The user takes the
  screenshot themselves, crops and checks
  it, and only then explicitly says "screenshot approved". Only after
  that does Claude commit that exact file, unmodified - never a
  screenshot Claude captured itself.
