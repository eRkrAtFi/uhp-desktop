<#
.SYNOPSIS
  Run this after every change to QemuManager/UHP.Core, no exceptions:
  build, the full SelfTest suite, publish-safely.sh, and finally the
  version actually baked into publish\QemuManager.exe - printed on its
  own last line so a summary can end with it instead of a claim that
  might not be true. Written after forgetting to publish twice in a row
  made that claim unverifiable from the chat alone.

  Refuses to run against a dirty working tree (uncommitted changes to
  TRACKED files - same convention QemuManager.csproj's own
  SetSourceRevisionId uses: an untracked file says nothing about
  whether the tracked source this would publish matches HEAD) unless
  -AllowDirty is passed - confirmed directly to have happened three
  times in a row otherwise: this run against uncommitted work, so the
  version/hash it then reports does not match what actually ends up on
  the branch once that work is committed and pushed afterward. See
  CLAUDE.md's own "commit -> finish.ps1 -> push" order - -AllowDirty
  is for local debugging only, never when about to report "done".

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

if (-not $AllowDirty) {
    $dirtyTrackedFiles = git status --porcelain --untracked-files=no
    if ($dirtyTrackedFiles) {
        Write-Host "Uncommitted changes to tracked files:" -ForegroundColor Yellow
        Write-Host $dirtyTrackedFiles
        throw "Refusing to publish from a dirty working tree - commit first (CLAUDE.md: commit -> finish.ps1 -> push), or pass -AllowDirty for local debugging only (never when reporting 'done')."
    }
}

Write-Host "`n=== Build ===" -ForegroundColor Cyan
dotnet build QemuManager.SelfTest/QemuManager.SelfTest.csproj -c Release
if ($LASTEXITCODE -ne 0) { throw "SelfTest build failed" }
dotnet build QemuManager/QemuManager.csproj -c Release
if ($LASTEXITCODE -ne 0) { throw "QemuManager build failed" }

Write-Host "`n=== SelfTest ===" -ForegroundColor Cyan
dotnet QemuManager.SelfTest/bin/Release/net8.0/QemuManager.SelfTest.dll $QemuDir $RiscvEmuDir
if ($LASTEXITCODE -ne 0) { throw "SelfTest itself exited non-zero (a genuine assertion FAIL, or an unhandled exception - see its own 'N PASS / M FAIL' summary line above for which)" }

Write-Host "`n=== Publish ===" -ForegroundColor Cyan
# Explicit Git Bash, not whatever plain "bash" resolves to - on this
# machine that is WSL's own bash (a separate Linux environment with no
# access to Windows PATH entries like dotnet.exe), confirmed the hard
# way: publish-safely.sh failed with "dotnet: command not found" under
# plain `bash`, despite dotnet working fine everywhere else in this same
# script.
$gitBash = "C:\Program Files\Git\bin\bash.exe"
if (-not (Test-Path $gitBash)) { throw "Git Bash not found at '$gitBash' - publish-safely.sh needs it" }
& $gitBash publish-safely.sh
if ($LASTEXITCODE -ne 0) { throw "publish-safely.sh failed - publish/ may not reflect this change" }

Write-Host "`n=== Published version ===" -ForegroundColor Cyan
$publishedExe = Join-Path $PSScriptRoot "publish\QemuManager.exe"
if (-not (Test-Path $publishedExe)) { throw "publish\QemuManager.exe does not exist after publish-safely.sh" }
$version = (Get-Item $publishedExe).VersionInfo.ProductVersion
Write-Host "publish\QemuManager.exe version: $version" -ForegroundColor Green

if (-not $AllowDirty) {
    # The actual guarantee this whole script exists to provide (see its
    # own .SYNOPSIS) - checked here, not just assumed from the earlier
    # dirty-tree refusal above, in case anything changed in between (a
    # commit made mid-run, another process touching a tracked file,
    # ...). "-dirty" itself, or a hash not matching HEAD, both mean the
    # same thing: do not report this version as "done".
    if ($version -match "-dirty") {
        throw "publish\QemuManager.exe still reports '$version' ('-dirty') - something changed a tracked file during this run. Re-run finish.ps1 once the tree is clean before reporting anything as done."
    }
    $headShort = (git rev-parse --short HEAD).Trim()
    if ($version -notmatch [regex]::Escape($headShort)) {
        throw "publish\QemuManager.exe reports version '$version', which does not contain the current branch HEAD ('$headShort') - do not report this as done; re-run finish.ps1 (commit -> finish.ps1 -> push) and verify again."
    }
    Write-Host "Version contains no '-dirty' and matches branch HEAD ($headShort) - safe to report as done." -ForegroundColor Green
}
