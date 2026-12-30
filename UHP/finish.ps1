#Requires -Version 7.0
<#
.SYNOPSIS
  Run this after every change to UHP.Desktop/UHP.Core, no exceptions:
  build, the full SelfTest suite, publish-safely.sh, and finally the
  version actually baked into publish\UHP.Desktop.exe - printed on its
  own last line so a summary can end with it instead of a claim that
  might not be true. Written after forgetting to publish twice in a row
  made that claim unverifiable from the chat alone.

  Refuses to run against a dirty working tree (uncommitted changes to
  TRACKED files - same convention UHP.Desktop.csproj's own
  SetSourceRevisionId uses: an untracked file says nothing about
  whether the tracked source this would publish matches HEAD) unless
  -AllowDirty is passed - confirmed directly to have happened three
  times in a row otherwise: this run against uncommitted work, so the
  version/hash it then reports does not match what actually ends up on
  the branch once that work is committed and pushed afterward. See
  CLAUDE.md's own "commit -> finish.ps1 -> push" order - -AllowDirty
  is for local debugging only, never when about to report "done".

  Also refuses to run if the pre-rename ..\QemuManager\publish\data
  still exists locally and this folder's own publish\data does not yet -
  that is exactly the "layout not migrated yet" state
  scripts\migrate-local-layout.ps1 exists to fix by hand; publishing
  here first would otherwise create a brand-new, EMPTY publish\data
  right next to the old one that still has the real data (refactor/
  rename-uhp).

.PARAMETER QemuDir
  Passed through to SelfTest. Default matches AppSettings' own fallback.

.PARAMETER RiscvEmuDir
  Passed through to SelfTest. Default: the riscv-emu checkout next to
  this one.

.PARAMETER AllowDirty
  Skips the clean-working-tree check above. Local debugging only -
  never pass this when the result is about to be reported as "done".
#>
param(
    [string]$QemuDir = "C:\Program Files\qemu",
    [string]$RiscvEmuDir = (Join-Path $PSScriptRoot "..\riscv-emu"),
    [switch]$AllowDirty
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

# fix/finish-script: everything below runs inside one top-level try/catch
# that explicitly calls `exit 1` on any failure, rather than relying on
# pwsh's own implicit terminating-error-to-process-exit-code behavior -
# confirmed directly (2026-12-19) that `pwsh -File finish.ps1` already
# propagates an uncaught `throw` to exit code 1 in at least that one
# invocation style, but that is exactly the kind of guarantee that can
# vary by HOW this is invoked (dot-sourced into an already-running
# session vs. run as a file/command, wrapped by another script that
# captures $LASTEXITCODE differently, ...) - this script's own
# correctness should not depend on an implicit behavior of whichever
# shell happens to be running it. $QemuDir/$RiscvEmuDir/$AllowDirty
# stay in scope below: a try block does not introduce a new variable
# scope in PowerShell, unlike a function.
try {

if (-not $AllowDirty) {
    $dirtyTrackedFiles = git status --porcelain --untracked-files=no
    if ($dirtyTrackedFiles) {
        Write-Host "Uncommitted changes to tracked files:" -ForegroundColor Yellow
        Write-Host $dirtyTrackedFiles
        throw "Refusing to publish from a dirty working tree - commit first (CLAUDE.md: commit -> finish.ps1 -> push), or pass -AllowDirty for local debugging only (never when reporting 'done')."
    }
}

$oldLegacyPublishData = Join-Path $PSScriptRoot "..\QemuManager\publish\data"
$newPublishData = Join-Path $PSScriptRoot "publish\data"
if ((Test-Path $oldLegacyPublishData) -and -not (Test-Path $newPublishData)) {
    throw "Found the pre-rename '..\QemuManager\publish\data' (your real data) but no 'publish\data' here yet - run scripts\migrate-local-layout.ps1 first. Refusing to publish here, which would otherwise create an empty publish\data next to your real one instead of moving it."
}

function Invoke-StepWithTimeout {
    # Runs an external command with stdin explicitly redirected from NUL
    # and a bounded wall-clock timeout, so a step that silently blocks on
    # input (a NuGet credential prompt falling back to the console, or
    # anything else) fails loudly instead of hanging this script forever
    # under a non-interactive host - confirmed directly to happen: a
    # finish.ps1 -AllowDirty run sat for 30+ minutes with zero CPU and no
    # child process, with nothing in this script's own source reading
    # from the console. Stdout/stderr are left attached to this script's
    # own console handles (not captured here) so output still streams
    # through unchanged, including into `finish.ps1 2>&1 | Out-File`.
    param(
        [Parameter(Mandatory)] [string]$StepName,
        [Parameter(Mandatory)] [string]$FilePath,
        [string[]]$ArgumentList = @(),
        [Parameter(Mandatory)] [int]$TimeoutMinutes,
        # fix/finish-rebuild-riscv-emu: defaults to $PSScriptRoot (every
        # existing call site's own actual behavior, unchanged) - the one
        # new call site below needs riscv-emu's own directory instead,
        # since that is where its Makefile actually lives.
        [string]$WorkingDirectory = $PSScriptRoot
    )
    # Start-Process's own -RedirectStandardInput validates the path
    # through the FileSystem provider, which rejects the NUL device
    # outright ("parameter ... has a value that is not valid") whether
    # given bare or as a \\.\NUL device path - confirmed directly. Using
    # System.Diagnostics.Process directly and immediately closing
    # StandardInput achieves the same thing (any read gets instant EOF
    # instead of blocking) without going through that validation at all.
    # Stdout/stderr are left unredirected so they still inherit this
    # script's own console handles, same as before.
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FilePath
    foreach ($a in $ArgumentList) { $psi.ArgumentList.Add($a) }
    $psi.RedirectStandardInput = $true
    $psi.UseShellExecute = $false
    # Explicit, not left to default (empty WorkingDirectory, which falls
    # back to [System.Environment]::CurrentDirectory): this script's own
    # Set-Location $PSScriptRoot above only moves PowerShell's own $PWD -
    # confirmed directly that pwsh 7 does NOT keep
    # [System.Environment]::CurrentDirectory in sync with it, so every
    # relative path argument below (UHP.SelfTest/UHP.SelfTest.csproj, ...)
    # was being resolved against whatever directory this script happened
    # to be *launched* from, not $PSScriptRoot - "Project file does not
    # exist" the one time this was actually launched from somewhere else.
    $psi.WorkingDirectory = $WorkingDirectory
    $proc = [System.Diagnostics.Process]::Start($psi)
    $proc.StandardInput.Close()
    $finished = $proc.WaitForExit($TimeoutMinutes * 60 * 1000)
    if (-not $finished) {
        $proc.Kill($true)
        throw "'$StepName' did not finish within $TimeoutMinutes minute(s) and was killed. Stdin is closed (immediate EOF for any read), so this is a real hang (or a genuinely stuck build/test), not a prompt waiting on input - investigate before re-running."
    }
    if ($proc.ExitCode -ne 0) { throw "'$StepName' exited with code $($proc.ExitCode)" }
}

Write-Host "`n=== Build ===" -ForegroundColor Cyan
# Every project/script path below is built from $PSScriptRoot, not left
# relative - belt-and-suspenders alongside Invoke-StepWithTimeout's own
# WorkingDirectory fix above, so none of this depends on CWD-at-launch
# a second time, by any mechanism (WorkingDirectory sync, a relative
# argument, or anything else).
$selfTestCsproj = Join-Path $PSScriptRoot "UHP.SelfTest\UHP.SelfTest.csproj"
$desktopCsproj = Join-Path $PSScriptRoot "UHP.Desktop\UHP.Desktop.csproj"
$selfTestDll = Join-Path $PSScriptRoot "UHP.SelfTest\bin\Release\net8.0\UHP.SelfTest.dll"
$publishSafelyScript = Join-Path $PSScriptRoot "publish-safely.sh"

Invoke-StepWithTimeout -StepName "SelfTest build" -TimeoutMinutes 5 -FilePath "dotnet" `
    -ArgumentList @("build", $selfTestCsproj, "-c", "Release")
Invoke-StepWithTimeout -StepName "UHP.Desktop build" -TimeoutMinutes 5 -FilePath "dotnet" `
    -ArgumentList @("build", $desktopCsproj, "-c", "Release")

Write-Host "`n=== Build riscv-emu ===" -ForegroundColor Cyan
# fix/finish-rebuild-riscv-emu: SelfTest's own QEMU-vs-riscv-emu
# differential checks are only as trustworthy as whatever riscv-emu.exe
# actually sits at $RiscvEmuDir when they run - this used to just take
# that on faith (whatever was already built there, however stale, or
# built from a different commit entirely), with no rebuild and no
# check that it even matches this branch's own riscv-emu/ sources at
# all. Rebuilt fresh here every run instead, the same way ci.yml's own
# "app" job already does it (`make` in riscv-emu/, confirmed via its
# own "Build riscv-emu" step). riscv-emu.exe is deleted first, then
# `make` is run rather than relying on its own file-timestamp-based
# incremental rebuild: confirmed directly that this is necessary, not
# just extra caution - the Makefile's own single `cc ... -o
# riscv-emu.exe $(SRC)` recipe compiles every source file in one
# command with no intermediate per-file .o caching at all, so a full
# rebuild (~5s locally) costs no more than `make` would have spent
# anyway whenever it actually decides to run that recipe; the real
# problem `make` alone cannot catch is that GIT_COMMIT/GIT_VERSION are
# baked in via a `$(shell git ...)`-computed command-line macro, not a
# file `make` has any dependency on - committing something elsewhere in
# this same repo (anything outside riscv-emu/ entirely included, since
# HEAD still moves) changes what GIT_COMMIT should say without
# touching a single riscv-emu/ source file's own mtime, so `make` alone
# reported "Nothing to be done" and happily kept serving an
# accurate-looking but stale-commit binary the one time this was
# tested without the delete-first step.
# tools/w64devkit is this machine's own documented GCC+make (see
# SETUP.md) - gitignored, so not guaranteed on every checkout, same as
# finish.ps1's own existing hard dependency on a specific Git Bash path
# a few lines below.
$w64devkitBin = Join-Path $PSScriptRoot "..\tools\w64devkit\bin"
$makeExe = Join-Path $w64devkitBin "make.exe"
if (-not (Test-Path $makeExe)) {
    throw "make.exe not found at '$makeExe' - see SETUP.md for how this project's own GCC+make (w64devkit) is set up locally."
}
if (-not (Test-Path $RiscvEmuDir)) {
    throw "RiscvEmuDir '$RiscvEmuDir' does not exist - pass -RiscvEmuDir explicitly if riscv-emu is not checked out next to this repo."
}
$riscvEmuDirResolved = (Resolve-Path $RiscvEmuDir).Path
$riscvEmuExeForRebuild = Join-Path $riscvEmuDirResolved "riscv-emu.exe"
if (Test-Path $riscvEmuExeForRebuild) { Remove-Item $riscvEmuExeForRebuild -Force }
# make itself only needs gcc on PATH (see riscv-emu/Makefile's own
# CC ?= gcc) - prepended, not replacing $env:Path outright, so anything
# else make's own recipes might resolve through PATH still works.
# Restored in a finally below regardless of how the build step below
# finishes, so this never leaks into anything that runs after it.
$prevPath = $env:Path
try {
    $env:Path = "$w64devkitBin;$env:Path"
    Invoke-StepWithTimeout -StepName "riscv-emu build" -TimeoutMinutes 5 -FilePath $makeExe `
        -WorkingDirectory $riscvEmuDirResolved
} finally {
    $env:Path = $prevPath
}

# riscv-emu.exe --version prints its own embedded git commit (see
# src/main.c/Makefile's own GIT_COMMIT) - read directly here (not
# through Invoke-StepWithTimeout, which deliberately never captures
# stdout) and both printed and checked against this same repo's own
# current HEAD, so a stale/mismatched riscv-emu.exe - built fresh above
# or not - is never silently used for SelfTest's own differential
# checks. Bounded and killed explicitly by its own PID like any other
# ad-hoc riscv-emu invocation (CLAUDE.md), even though --version itself
# is documented (src/main.c) to do no real setup first and should
# return instantly.
$riscvEmuExe = Join-Path $riscvEmuDirResolved "riscv-emu.exe"
if (-not (Test-Path $riscvEmuExe)) { throw "riscv-emu.exe does not exist at '$riscvEmuExe' after the build above." }
$versionPsi = New-Object System.Diagnostics.ProcessStartInfo
$versionPsi.FileName = $riscvEmuExe
$versionPsi.ArgumentList.Add("--version")
$versionPsi.RedirectStandardOutput = $true
$versionPsi.RedirectStandardInput = $true
$versionPsi.UseShellExecute = $false
$versionPsi.WorkingDirectory = $riscvEmuDirResolved
$versionProc = [System.Diagnostics.Process]::Start($versionPsi)
$versionProc.StandardInput.Close()
$riscvEmuVersionOutput = $versionProc.StandardOutput.ReadToEnd()
$versionFinished = $versionProc.WaitForExit(10000)
if (-not $versionFinished) {
    $versionProc.Kill($true)
    throw "riscv-emu.exe --version did not exit within 10s - this should be instant (see src/main.c's own remarks: no real setup happens before --version is handled)."
}
Write-Host "riscv-emu.exe --version: $($riscvEmuVersionOutput.Trim())" -ForegroundColor Green

# Computed unconditionally (not just under -not $AllowDirty like the throw
# below) - the "refresh publish\riscv-emu" step further down needs this
# same value regardless of $AllowDirty, to print what it found even when
# not treating a mismatch as fatal.
$headShortRiscv = (git rev-parse --short HEAD).Trim()
if ((-not $AllowDirty) -and ($riscvEmuVersionOutput -notmatch [regex]::Escape($headShortRiscv))) {
    # Same guarantee, and same reasoning, as the UHP.Desktop.exe
    # version/HEAD check further below - checked here too since
    # riscv-emu.exe is built from a completely separate toolchain
    # (gcc/make, not dotnet publish) with no shared code path with that
    # later check at all.
    throw "riscv-emu.exe --version reports '$($riscvEmuVersionOutput.Trim())', which does not contain the current branch HEAD ('$headShortRiscv') - a stale or out-of-tree riscv-emu.exe would otherwise be used for SelfTest's own differential checks without anyone noticing."
}

# #72 triage (2026-12-30): publish\riscv-emu only exists locally once
# package-portable.ps1 has been run here at some point - but once it does,
# AppSettings.DefaultRiscvEmuDir picks it by default for any brand-new
# settings.json (a portable install, or this machine's own first-run
# isolated test data dirs), and RiscvEmuLocator.LooksLikeRiscvEmuDir only
# checks that riscv-emu.exe/boot\firmware.bin exist there, never their
# version - so a copy made once and never refreshed drifts behind main
# with nothing ever noticing. Confirmed directly: this machine's own
# publish\riscv-emu\riscv-emu.exe was still a build from 2026-11-27, before
# #84 added --console-port, and a UHP.Desktop test instance pointed at it
# failed immediately ("unknown option --console-port") - see
# vision/NEXT.md's own note on this. Refreshed here, from the same
# riscv-emu.exe just built and version-checked above, every finish.ps1 run
# - never creates publish\riscv-emu itself if it does not already exist,
# that opt-in stays package-portable.ps1's own job.
$publishRiscvEmuDir = Join-Path $PSScriptRoot "publish\riscv-emu"
if (Test-Path $publishRiscvEmuDir) {
    Write-Host "`n=== Refresh bundled riscv-emu (publish\riscv-emu) ===" -ForegroundColor Cyan
    . (Join-Path $PSScriptRoot "scripts\riscv-emu-bundle.ps1")
    Copy-RiscvEmuBundle -SourceDir $riscvEmuDirResolved -DestDir $publishRiscvEmuDir | Out-Null
    $publishRiscvEmuVersionOutput = Get-RiscvEmuVersionOutput -ExePath (Join-Path $publishRiscvEmuDir "riscv-emu.exe")
    Write-Host "publish\riscv-emu\riscv-emu.exe --version: $publishRiscvEmuVersionOutput" -ForegroundColor Green
    if ((-not $AllowDirty) -and ($publishRiscvEmuVersionOutput -notmatch [regex]::Escape($headShortRiscv))) {
        throw "publish\riscv-emu\riscv-emu.exe --version reports '$publishRiscvEmuVersionOutput' after refreshing it from the build just verified above, which does not contain the current branch HEAD ('$headShortRiscv') - investigate before trusting this bundled copy; the refresh above should have made this impossible."
    }
}

Write-Host "`n=== SelfTest ===" -ForegroundColor Cyan
# SelfTest has a real pass/fail exit code (nonzero on any FAIL or an
# unhandled exception - see its own "N PASS / M FAIL / K KNOWN-FAIL"
# summary line above for which), propagated by Invoke-StepWithTimeout's
# own generic exit-code check below. Generous timeout: it boots several
# real QEMU/OVMF VMs in sequence (UEFI Shell, NVRAM persistence round
# trips, console reattach).
Invoke-StepWithTimeout -StepName "SelfTest run" -TimeoutMinutes 20 -FilePath "dotnet" `
    -ArgumentList @($selfTestDll, $QemuDir, $RiscvEmuDir)

Write-Host "`n=== Publish ===" -ForegroundColor Cyan
# Explicit Git Bash, not whatever plain "bash" resolves to - on this
# machine that is WSL's own bash (a separate Linux environment with no
# access to Windows PATH entries like dotnet.exe), confirmed the hard
# way: publish-safely.sh failed with "dotnet: command not found" under
# plain `bash`, despite dotnet working fine everywhere else in this same
# script.
$gitBash = "C:\Program Files\Git\bin\bash.exe"
if (-not (Test-Path $gitBash)) { throw "Git Bash not found at '$gitBash' - publish-safely.sh needs it" }
Invoke-StepWithTimeout -StepName "publish-safely.sh" -TimeoutMinutes 10 -FilePath $gitBash -ArgumentList @($publishSafelyScript)

Write-Host "`n=== Published version ===" -ForegroundColor Cyan
$publishedExe = Join-Path $PSScriptRoot "publish\UHP.Desktop.exe"
if (-not (Test-Path $publishedExe)) { throw "publish\UHP.Desktop.exe does not exist after publish-safely.sh" }
$version = (Get-Item $publishedExe).VersionInfo.ProductVersion
Write-Host "publish\UHP.Desktop.exe version: $version" -ForegroundColor Green

if (-not $AllowDirty) {
    # The actual guarantee this whole script exists to provide (see its
    # own .SYNOPSIS) - checked here, not just assumed from the earlier
    # dirty-tree refusal above, in case anything changed in between (a
    # commit made mid-run, another process touching a tracked file,
    # ...). "-dirty" itself, or a hash not matching HEAD, both mean the
    # same thing: do not report this version as "done".
    if ($version -match "-dirty") {
        throw "publish\UHP.Desktop.exe still reports '$version' ('-dirty') - something changed a tracked file during this run. Re-run finish.ps1 once the tree is clean before reporting anything as done."
    }
    $headShort = (git rev-parse --short HEAD).Trim()
    if ($version -notmatch [regex]::Escape($headShort)) {
        throw "publish\UHP.Desktop.exe reports version '$version', which does not contain the current branch HEAD ('$headShort') - do not report this as done; re-run finish.ps1 (commit -> finish.ps1 -> push) and verify again."
    }
    Write-Host "Version contains no '-dirty' and matches branch HEAD ($headShort) - safe to report as done." -ForegroundColor Green
}

} catch {
    # $_ is this catch's own ErrorRecord - .Exception.Message is just the
    # thrown text (what every `throw "..."` call above already reads as
    # one clean line); the full $_ itself would also print pwsh's own
    # "At C:\...\finish.ps1:NN char:M" position noise ahead of it, which
    # is a worse first line to read than the message alone for someone
    # staring at a failed run.
    Write-Host "`nfinish.ps1 FAILED: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
