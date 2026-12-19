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
        [Parameter(Mandatory)] [int]$TimeoutMinutes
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
    $psi.WorkingDirectory = $PSScriptRoot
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
