#Requires -Version 7.0
<#
.SYNOPSIS
  Runs UHP.SelfTest N times in a row on an already-built Release DLL,
  for issue #72's stress-run ask: repeated runs of every previously-
  flaky check (UEFI Shell console-reattach, Stop-during-Power-On,
  UHP_SELFTEST_PAUSE_AT) to look for anything that still reproduces
  now that #84/#85 are both on main. Logs each run's own PASS/FAIL/
  SKIP summary line and exit code to a results file.
#>
param(
    [int]$Runs = 6,
    [string]$QemuDir = "C:\Program Files\qemu",
    [string]$RiscvEmuDir = (Join-Path $PSScriptRoot "..\..\riscv-emu"),
    [string]$ResultsFile = (Join-Path $PSScriptRoot "..\stress-results-main.txt")
)

$selfTestDll = Join-Path $PSScriptRoot "..\UHP.SelfTest\bin\Release\net8.0\UHP.SelfTest.dll"
if (-not (Test-Path $selfTestDll)) { throw "UHP.SelfTest.dll not found at '$selfTestDll' - build it first" }

"Stress run started $(Get-Date -Format o), $Runs runs, main @ $(git -C (Join-Path $PSScriptRoot "..\..") rev-parse --short HEAD)" | Out-File -FilePath $ResultsFile -Encoding utf8

for ($i = 1; $i -le $Runs; $i++) {
    Write-Host "`n=== Run $i of $Runs ===" -ForegroundColor Cyan
    $output = & dotnet $selfTestDll $QemuDir $RiscvEmuDir 2>&1
    $exitCode = $LASTEXITCODE
    $summaryLine = ($output | Select-String -Pattern "PASS / .* FAIL") | Select-Object -Last 1
    $resultLine = "Run $i`: exit=$exitCode summary='$summaryLine' at $(Get-Date -Format o)"
    Write-Host $resultLine
    $resultLine | Out-File -FilePath $ResultsFile -Append -Encoding utf8
    if ($exitCode -ne 0) {
        "--- FULL OUTPUT FOR FAILED RUN $i ---" | Out-File -FilePath $ResultsFile -Append -Encoding utf8
        $output | Out-File -FilePath $ResultsFile -Append -Encoding utf8
    }
}

Write-Host "`nStress run complete - see $ResultsFile" -ForegroundColor Green
