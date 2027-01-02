#Requires -Version 7.0
<#
.SYNOPSIS
  Puts the bundled/installed build toolchain (w64devkit's make, the
  real QEMU, LLVM/clang) on PATH for the current shell, and prints
  each tool's version so "it's not on PATH" or "it's not installed"
  is never guessed.

.DESCRIPTION
  `make test-all` and `make compare` under riscv-emu/ need all three
  of these on PATH at once: `make` itself (bundled in this repo under
  tools/w64devkit, not normally on PATH), the real
  qemu-system-riscv64/qemu-img (used by `make compare` and by
  UHP.SelfTest's own default qemuDir), and clang/lld (w64devkit's own
  GCC toolchain has no clang, but the riscv-emu build needs one that
  targets riscv64-unknown-elf).

  This script must be dot-sourced, not just run, or the PATH change
  stays local to the child scope and never reaches the calling shell:

    . .\scripts\dev-env.ps1

  Safe to dot-source more than once in the same shell - each tool's
  directory is only prepended if it is not already on PATH.

.PARAMETER W64DevkitBin
  Where this repo's own bundled make/gcc toolchain lives.

.PARAMETER QemuDir
  Where the real qemu-system-riscv64.exe/qemu-img.exe are installed.

.PARAMETER LlvmBin
  Where clang.exe/lld.exe are installed.
#>
param(
    [string]$W64DevkitBin = (Join-Path $PSScriptRoot "..\tools\w64devkit\bin"),
    [string]$QemuDir = "C:\Program Files\qemu",
    [string]$LlvmBin = "C:\Program Files\LLVM\bin"
)

function Add-ToPathIfMissing {
    param([string]$Dir)
    $resolved = (Resolve-Path -LiteralPath $Dir -ErrorAction SilentlyContinue).Path
    if (-not $resolved) {
        Write-Warning "Not found, skipping: $Dir"
        return
    }
    $already = $env:Path -split ";" | Where-Object { $_ -eq $resolved }
    if (-not $already) {
        $env:Path = "$resolved;$env:Path"
    }
}

Add-ToPathIfMissing $W64DevkitBin
Add-ToPathIfMissing $QemuDir
Add-ToPathIfMissing $LlvmBin

function Show-ToolVersion {
    param([string]$Name, [string]$VersionArg = "--version")
    $cmd = Get-Command $Name -ErrorAction SilentlyContinue
    if (-not $cmd) {
        Write-Warning "$Name is still not on PATH after running this script - check the matching parameter above."
        return
    }
    $firstLine = (& $cmd.Source $VersionArg 2>&1 | Select-Object -First 1)
    Write-Host "$Name -> $($cmd.Source)" -ForegroundColor Green
    Write-Host "  $firstLine"
}

Show-ToolVersion "make"
Show-ToolVersion "qemu-system-riscv64"
Show-ToolVersion "clang"
