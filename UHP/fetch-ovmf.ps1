# Downloads a known-good OVMF (UEFI firmware) build for the "Firmware /
# UEFI" template's own SelfTest coverage (roadmap item 4) - never
# installed on the user's actual behalf by the app itself, only used
# here and in CI to have something real to start a QEMU+OVMF Environment
# against. QEMU's own Windows builds (choco's qemu package) do not bundle
# OVMF at all - confirmed directly (its share\ folder has per-NIC option
# ROMs with "efi" in the name, but no OVMF_CODE.fd/OVMF_VARS.fd) - so
# this does not try to find one there either.
#
# Source: rust-osdev/ovmf-prebuilt (https://github.com/rust-osdev/ovmf-prebuilt) -
# a widely-used, regularly-updated mirror of real upstream edk2 OVMF
# release builds (Gerd Hoffmann's own, the same ones Linux distributions
# package), published as an ordinary GitHub Release asset. Same
# sha256-pinned fetch-on-demand convention as riscv-emu's own
# scripts/fetch-guest-images.ps1 - this is third-party, not something
# this repository bundles or redistributes.
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$ReleaseTag = "edk2-stable202605-r1"
$AssetName = "$ReleaseTag-bin.tar.xz"
$ExpectedSha256 = "8ae4d2d73161cc2335f5675d3b8b6edfa0642301679764a246940488ea3ce20d"
$Url = "https://github.com/rust-osdev/ovmf-prebuilt/releases/download/$ReleaseTag/$AssetName"
$OutDir = Join-Path $PSScriptRoot "ovmf"
$CodePath = Join-Path $OutDir "code.fd"
$VarsPath = Join-Path $OutDir "vars.fd"
$ShellPath = Join-Path $OutDir "shell.efi"

if ((Test-Path $CodePath) -and (Test-Path $VarsPath) -and (Test-Path $ShellPath)) {
    Write-Host "fetch-ovmf: $OutDir already present - skipping download"
    exit 0
}

$archivePath = Join-Path $env:TEMP "$AssetName"
Write-Host "fetch-ovmf: downloading $AssetName from $Url"
Invoke-WebRequest -Uri $Url -OutFile $archivePath

$got = (Get-FileHash -Path $archivePath -Algorithm SHA256).Hash.ToLower()
if ($got -ne $ExpectedSha256.ToLower()) {
    Write-Error "fetch-ovmf: FAIL - $archivePath does not match the expected sha256`n  expected: $ExpectedSha256`n  got:      $got"
    Remove-Item -Path $archivePath -Force -ErrorAction SilentlyContinue
    exit 1
}
Write-Host "fetch-ovmf: OK - $archivePath ($ExpectedSha256)"

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$extractDir = Join-Path $env:TEMP "fetch-ovmf-extract"
if (Test-Path $extractDir) { Remove-Item -Recurse -Force $extractDir }
New-Item -ItemType Directory -Force -Path $extractDir | Out-Null
tar -xJf $archivePath -C $extractDir "$ReleaseTag-bin/x64/code.fd" "$ReleaseTag-bin/x64/vars.fd" "$ReleaseTag-bin/x64/shell.efi"
Copy-Item (Join-Path $extractDir "$ReleaseTag-bin/x64/code.fd") $CodePath -Force
Copy-Item (Join-Path $extractDir "$ReleaseTag-bin/x64/vars.fd") $VarsPath -Force
Copy-Item (Join-Path $extractDir "$ReleaseTag-bin/x64/shell.efi") $ShellPath -Force
Remove-Item -Recurse -Force $extractDir
Remove-Item -Force $archivePath

Write-Host "fetch-ovmf: extracted $CodePath, $VarsPath, $ShellPath from $ReleaseTag"
