<#
.SYNOPSIS
  One-time, MANUAL migration of local, gitignored content left behind by
  refactor/rename-uhp's own git mv. git mv never touches ignored files, so
  after that PR merges, QemuManager\publish\ (including the user's own
  real publish\data - VM configs, disks, NVRAM) and QemuManager\ovmf\ are
  still sitting at the pre-rename path; this moves them to UHP\publish
  and UHP\ovmf.

  Never runs on its own - nothing in finish.ps1, package-portable.ps1, or
  any CI workflow calls this script. Run it by hand, once, after pulling
  the merged refactor/rename-uhp.

  Refuses to run if UHP.Desktop.exe, the legacy QemuManager.exe, or any
  qemu-system-*/riscv-emu.exe process whose own command line points into
  the OLD QemuManager\ folder is currently running - moving publish\data
  (NVRAM pflash, disk images) out from under a live QEMU process would
  corrupt it.

  Never overwrites an existing destination - if UHP\publish (or
  UHP\ovmf) already exists, that one item is skipped with a warning
  instead of being silently merged into or clobbered; resolve that by
  hand before re-running.

  A real (non -WhatIf) run does NOT just rename the folder: it copies to
  the destination first, computes an MD5 of every source file and
  compares it against the same file at the destination, and only once
  every single one matches does it remove the source. Any mismatch stops
  the script immediately (leaves both source and the partial destination
  in place for inspection) rather than deleting anything unverified.

.PARAMETER RepoRoot
  Defaults to this script's own repo root (two levels up: UHP\scripts\ ->
  UHP\ -> repo root).

.EXAMPLE
  # Dry run - prints exactly what would be moved where, with file counts
  # and sizes, and changes nothing on disk at all.
  .\migrate-local-layout.ps1 -WhatIf

.EXAMPLE
  # The real thing, once the dry run above looks right.
  .\migrate-local-layout.ps1
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$RepoRoot = (Join-Path $PSScriptRoot "..\..")
)

$ErrorActionPreference = "Stop"
$RepoRoot = (Resolve-Path $RepoRoot).Path
$oldDir = Join-Path $RepoRoot "QemuManager"
$newDir = Join-Path $RepoRoot "UHP"

if (-not (Test-Path $oldDir)) {
    Write-Host "No '$oldDir' found - nothing to migrate." -ForegroundColor Green
    exit 0
}

Write-Host "=== Checking for running processes that must be stopped first ===" -ForegroundColor Cyan
# UHP.Desktop.exe or the legacy QemuManager.exe, running at all - either
# one could have publish\data open (settings, task history, a live
# Environment's own NVRAM/disk files). qemu-system-*/riscv-emu.exe are
# only a problem here if their OWN command line points into the old
# folder specifically (a real Environment's VM process, started with a
# disk/NVRAM/kernel path under QemuManager\publish\data) - an unrelated
# QEMU process started some other way is not this script's concern.
$blocking = Get-CimInstance Win32_Process | Where-Object {
    ($_.Name -match '^(UHP\.Desktop|QemuManager)\.exe$') -or
    (($_.Name -match '^qemu-system|^riscv-emu\.exe$') -and $_.CommandLine -and ($_.CommandLine -like "*$oldDir*"))
}
if ($blocking) {
    Write-Host "Refusing to migrate - these processes are still running:" -ForegroundColor Red
    $blocking | Select-Object ProcessId, Name, CommandLine | Format-Table -AutoSize
    Write-Host "Stop them first (close UHP/QemuManager, stop any Environment whose process still points into '$oldDir'), then re-run this script." -ForegroundColor Yellow
    exit 1
}
Write-Host "None found." -ForegroundColor Green

function Format-ByteSize {
    param([long]$Bytes)
    if ($Bytes -ge 1GB) { return "{0:N2} GB" -f ($Bytes / 1GB) }
    if ($Bytes -ge 1MB) { return "{0:N2} MB" -f ($Bytes / 1MB) }
    if ($Bytes -ge 1KB) { return "{0:N2} KB" -f ($Bytes / 1KB) }
    return "$Bytes bytes"
}

$script:TotalFilesVerified = 0
$script:TotalBytesVerified = 0L

function Move-IfSafe {
    param([string]$Name)
    $src = Join-Path $oldDir $Name
    $dst = Join-Path $newDir $Name
    if (-not (Test-Path $src)) {
        Write-Host "'$src' does not exist - nothing to move." -ForegroundColor DarkGray
        return
    }
    if (Test-Path $dst) {
        Write-Warning "'$dst' already exists - skipping '$Name' entirely rather than overwriting or merging it. Resolve by hand, then re-run this script to pick up anything still outstanding."
        return
    }

    $sourceFiles = @(Get-ChildItem -Path $src -Recurse -File -ErrorAction SilentlyContinue)
    $totalBytes = ($sourceFiles | Measure-Object -Property Length -Sum).Sum
    if (-not $totalBytes) { $totalBytes = 0 }
    $sizeDisplay = Format-ByteSize -Bytes $totalBytes
    $description = "Move '$src' ($($sourceFiles.Count) file(s), $sizeDisplay) to '$dst' - copy, verify MD5 of every file against the source, then remove the source"

    if ($PSCmdlet.ShouldProcess($dst, $description)) {
        Write-Host "Moving '$src' -> '$dst' ($($sourceFiles.Count) file(s), $sizeDisplay)..." -ForegroundColor Cyan

        Write-Host "  Hashing source..." -ForegroundColor DarkGray
        $sourceHashes = $sourceFiles | ForEach-Object {
            [PSCustomObject]@{
                RelativePath = $_.FullName.Substring($src.Length + 1)
                Hash         = (Get-FileHash -Path $_.FullName -Algorithm MD5).Hash
            }
        }

        Copy-Item -Path $src -Destination $dst -Recurse

        Write-Host "  Verifying destination..." -ForegroundColor DarkGray
        $mismatches = @()
        foreach ($entry in $sourceHashes) {
            $destFile = Join-Path $dst $entry.RelativePath
            if (-not (Test-Path $destFile)) {
                $mismatches += "$($entry.RelativePath) (missing at destination)"
                continue
            }
            $destHash = (Get-FileHash -Path $destFile -Algorithm MD5).Hash
            if ($destHash -ne $entry.Hash) {
                $mismatches += "$($entry.RelativePath) (MD5 mismatch)"
            }
        }

        if ($mismatches.Count -gt 0) {
            Write-Host "MD5 verification FAILED for $($mismatches.Count) of $($sourceHashes.Count) file(s) under '$Name':" -ForegroundColor Red
            $mismatches | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
            throw "Refusing to delete '$src' - the copy at '$dst' does not verify as identical. Both the original and the unverified copy are left in place; investigate before re-running."
        }

        Remove-Item -Path $src -Recurse -Force
        Write-Host "Done - $($sourceHashes.Count) file(s) verified byte-for-byte via MD5 (source vs. destination), source removed." -ForegroundColor Green
        $script:TotalFilesVerified += $sourceHashes.Count
        $script:TotalBytesVerified += $totalBytes
    }
}

Move-IfSafe "publish"
Move-IfSafe "ovmf"

if (-not $WhatIfPreference) {
    Write-Host "`n=== Summary ===" -ForegroundColor Cyan
    Write-Host "$($script:TotalFilesVerified) file(s), $(Format-ByteSize -Bytes $script:TotalBytesVerified) total, verified MD5-identical between source and destination before the source was removed." -ForegroundColor Green
}

Write-Host "`nMigration step complete. '$oldDir' may still contain build output (bin\obj, regenerated by any build) - safe to delete by hand, or just leave it; nothing at the new UHP\ layout reads from it." -ForegroundColor Green
