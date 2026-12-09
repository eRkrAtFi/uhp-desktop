# Decisive test for ProcessJobIsolation.EnableKillOnClose (Program.cs) -
# rewritten after direct feedback that the first version's own verification
# logic (CIM/process-name matching) was exactly the kind of bug this whole
# fix is about, and could not be trusted to identify the right PIDs (it did,
# in fact, once match a deliberately-foreign process instead of a real
# scenario one, by name, and wrongly reported KILL_ON_JOB_CLOSE as broken).
#
# Fully deterministic now - no process name, no parent-process lookup:
# 1. This script starts its OWN foreign riscv-emu.exe (temp copy, temp
#    paths) BEFORE UHP.SelfTest even starts. It has no relationship to
#    SelfTest's own process tree or Job Object at all - a genuinely
#    unrelated sibling process, not something SelfTest created itself.
# 2. UHP.SelfTest.dll runs with UHP_SELFTEST_PAUSE_AT=both-engines-running.
#    Its own "decisive-crash-test checkpoint" (Program.cs) starts one real
#    QEMU VM and one real RiscvEmu VM side by side, confirms both are
#    genuinely running, writes BOTH their real PIDs to a file in TEMP named
#    with its own PID, then blocks there forever instead of continuing.
# 3. This script waits for that exact file to appear - a deterministic
#    filesystem signal, not a race against how long either process happens
#    to stay alive - and reads the two PIDs straight out of it.
# 4. Force-kills SelfTest itself (TerminateProcess via Stop-Process -Force -
#    a simulated crash, not a graceful exit SelfTest's own code could react
#    to or clean up after), then checks, by those exact two PIDs, that both
#    are gone within a few seconds - the actual KILL_ON_JOB_CLOSE guarantee.
# 5. Confirms its own foreign process (from step 1) is still running
#    (correctly unaffected - it was never in SelfTest's job to begin with).
#
# Everything from the moment the foreign process exists onward runs inside
# a try/finally: the foreign process (and SelfTest/qemu/riscv-emu if still
# alive) get force-killed in the finally block NO MATTER HOW this script
# exits - an early failure return, an unexpected exception from any cmdlet
# (real risk here: $ErrorActionPreference = "Stop" turns even a transient
# Get-Content/Start-Process failure into a terminating error), or Ctrl+C.
# A script that only cleans up on its own success/expected-failure paths
# is exactly the kind of leak this whole fix exists to prevent - confirmed
# directly: earlier runs of this very script (before this try/finally
# existed) left UHPSelfTestForeignProcess_* copies and their foreign
# riscv-emu.exe processes running, orphaned, after a failed attempt.
param(
    [string]$QemuDir = "C:\Program Files\qemu",
    [string]$RiscvEmuDir = (Join-Path $PSScriptRoot "..\..\riscv-emu"),
    [string]$SelfTestDll = (Join-Path $PSScriptRoot "bin\Release\net8.0\UHP.SelfTest.dll")
)
$ErrorActionPreference = "Stop"

function Start-ForeignRiscvEmu {
    $exePath = Join-Path $RiscvEmuDir "riscv-emu.exe"
    $firmwarePath = Join-Path $RiscvEmuDir "boot\firmware.bin"
    $kernelPath = Join-Path $RiscvEmuDir "boot\KernelImage"
    if (-not (Test-Path $exePath) -or -not (Test-Path $firmwarePath) -or -not (Test-Path $kernelPath)) {
        throw "riscv-emu.exe/boot/firmware.bin/KernelImage not found under '$RiscvEmuDir' - cannot run this test."
    }
    $tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("verify-job-object-kill-foreign-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $tempDir | Out-Null
    Copy-Item $exePath (Join-Path $tempDir "riscv-emu.exe")
    Copy-Item $firmwarePath (Join-Path $tempDir "firmware.bin")
    Copy-Item $kernelPath (Join-Path $tempDir "KernelImage")
    $initrdPath = Join-Path $RiscvEmuDir "boot\initramfs.cpio.gz"
    $hasInitrd = Test-Path $initrdPath
    if ($hasInitrd) { Copy-Item $initrdPath (Join-Path $tempDir "initramfs.cpio.gz") }

    $cmdArgs = @("--firmware", "firmware.bin", "--kernel", "KernelImage")
    if ($hasInitrd) { $cmdArgs += @("--initrd", "initramfs.cpio.gz") }
    $cmdArgs += @("--max", "18446744073709551615")

    $p = Start-Process -FilePath (Join-Path $tempDir "riscv-emu.exe") -ArgumentList $cmdArgs -WorkingDirectory $tempDir -PassThru -WindowStyle Hidden
    return [PSCustomObject]@{ Pid = $p.Id; TempDir = $tempDir }
}

Write-Host "=== Decisive crash-isolation test ===" -ForegroundColor Cyan

# Started before the try/finally below so Start-ForeignRiscvEmu's own
# failure (e.g. riscv-emu.exe not found) is a plain, uncaught early exit -
# there is nothing yet to clean up if it never got this far.
$foreign = Start-ForeignRiscvEmu
Write-Host "Started this script's OWN foreign riscv-emu.exe, pid=$($foreign.Pid) - no relationship to SelfTest's process tree at all."

$pass = $false
$selfTestPid = $null
$qemuPid = $null
$riscvPid = $null
$stdoutFile = $null
$pauseFile = $null

try {
    # Clear any stale pause file from a previous aborted run so a leftover
    # cannot be mistaken for this run's own.
    Get-ChildItem (Join-Path ([System.IO.Path]::GetTempPath()) "uhp-selftest-pause-pids-*.txt") -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

    $env:UHP_SELFTEST_PAUSE_AT = "both-engines-running"
    # Each argument individually quoted - Start-Process's own -ArgumentList
    # does not auto-quote array elements containing spaces, and every one
    # of these paths can genuinely contain one.
    $quotedArgs = @($SelfTestDll, $QemuDir, $RiscvEmuDir) | ForEach-Object { '"' + $_ + '"' }
    $stdoutFile = Join-Path ([System.IO.Path]::GetTempPath()) ("selftest-crash-test-" + [Guid]::NewGuid().ToString("N") + ".log")
    $p = Start-Process -FilePath "dotnet" -ArgumentList $quotedArgs -RedirectStandardOutput $stdoutFile -PassThru -WindowStyle Hidden
    $selfTestPid = $p.Id
    Write-Host "SelfTest started, pid=$selfTestPid, waiting for its own pause-point PID file..."

    $pauseFile = Join-Path ([System.IO.Path]::GetTempPath()) "uhp-selftest-pause-pids-$selfTestPid.txt"
    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Date) -lt $deadline) {
        if ($p.HasExited) {
            Write-Host "FAIL - SelfTest exited on its own (pid=$selfTestPid, exit=$($p.ExitCode)) before reaching the pause point." -ForegroundColor Red
            Get-Content $stdoutFile -ErrorAction SilentlyContinue | Write-Host
            return
        }
        # -ErrorAction SilentlyContinue on both: File.WriteAllText on the
        # SelfTest side can race a read here (file exists but is not fully
        # flushed yet) - a transient failure must retry, not abort the
        # whole script (which, with $ErrorActionPreference = "Stop" above,
        # it otherwise would).
        if (Test-Path $pauseFile -ErrorAction SilentlyContinue) {
            foreach ($line in (Get-Content $pauseFile -ErrorAction SilentlyContinue)) {
                if ($line -match '^qemu=(\d+)$') { $qemuPid = [int]$Matches[1] }
                if ($line -match '^riscvemu=(\d+)$') { $riscvPid = [int]$Matches[1] }
            }
            if ($qemuPid -and $riscvPid) { break }
        }
        Start-Sleep -Milliseconds 200
    }

    if (-not ($qemuPid -and $riscvPid)) {
        Write-Host "FAIL - pause-point PID file never appeared (or was incomplete) within the timeout." -ForegroundColor Red
        return
    }
    Write-Host "Read from SelfTest's own PID file: qemu-system pid=$qemuPid, riscv-emu pid=$riscvPid - both confirmed running by SelfTest itself, no name/parent lookup involved."

    Write-Host "Force-killing SelfTest itself (pid=$selfTestPid) - simulated crash."
    Stop-Process -Id $selfTestPid -Force

    Start-Sleep -Seconds 5
    $qemuAlive = $null -ne (Get-Process -Id $qemuPid -ErrorAction SilentlyContinue)
    $riscvAlive = $null -ne (Get-Process -Id $riscvPid -ErrorAction SilentlyContinue)

    $allOk = $true
    if ($qemuAlive) {
        Write-Host "FAIL - qemu-system (pid=$qemuPid) is STILL RUNNING 5s after SelfTest was force-killed. KILL_ON_JOB_CLOSE did not work." -ForegroundColor Red
        $allOk = $false
    } else {
        Write-Host "PASS - qemu-system (pid=$qemuPid) died along with SelfTest." -ForegroundColor Green
    }
    if ($riscvAlive) {
        Write-Host "FAIL - riscv-emu (pid=$riscvPid) is STILL RUNNING 5s after SelfTest was force-killed. KILL_ON_JOB_CLOSE did not work." -ForegroundColor Red
        $allOk = $false
    } else {
        Write-Host "PASS - riscv-emu (pid=$riscvPid) died along with SelfTest." -ForegroundColor Green
    }

    $foreignAlive = $null -ne (Get-Process -Id $foreign.Pid -ErrorAction SilentlyContinue)
    if ($foreignAlive) {
        Write-Host "PASS - this script's own foreign process (pid=$($foreign.Pid)) is still running - correctly unaffected (it was never SelfTest's child or job member)." -ForegroundColor Green
    } else {
        Write-Host "FAIL - this script's own foreign process (pid=$($foreign.Pid)) is gone - it should have been completely unaffected." -ForegroundColor Red
        $allOk = $false
    }

    $pass = $allOk
}
finally {
    # Runs on every exit path: the success fallthrough above, an early
    # `return` on a FAIL, or an uncaught exception from any cmdlet in the
    # try block. Order matters only in that none of these can throw past
    # this block - every one is already wrapped or uses -ErrorAction
    # SilentlyContinue.
    if ($selfTestPid) { try { Stop-Process -Id $selfTestPid -Force -ErrorAction SilentlyContinue } catch {} }
    if ($qemuPid) { try { Stop-Process -Id $qemuPid -Force -ErrorAction SilentlyContinue } catch {} }
    if ($riscvPid) { try { Stop-Process -Id $riscvPid -Force -ErrorAction SilentlyContinue } catch {} }
    try { Stop-Process -Id $foreign.Pid -Force -ErrorAction SilentlyContinue } catch {}
    Start-Sleep -Milliseconds 500
    $foreignGoneAfterCleanup = $null -eq (Get-Process -Id $foreign.Pid -ErrorAction SilentlyContinue)
    Write-Host "Cleanup: foreign process (pid=$($foreign.Pid)) killed by this script - confirmed gone: $foreignGoneAfterCleanup"
    try { Remove-Item -Path $foreign.TempDir -Recurse -Force -ErrorAction SilentlyContinue } catch {}
    if ($pauseFile) { try { Remove-Item -Path $pauseFile -Force -ErrorAction SilentlyContinue } catch {} }
    if ($stdoutFile) {
        if ($pass) { try { Remove-Item -Path $stdoutFile -Force -ErrorAction SilentlyContinue } catch {} }
        else { Write-Host "SelfTest's own stdout kept for debugging: $stdoutFile" -ForegroundColor Yellow }
    }
    $env:UHP_SELFTEST_PAUSE_AT = $null
}

Write-Host "`n=== Summary ===" -ForegroundColor Cyan
if ($pass) { Write-Host "PASS" -ForegroundColor Green; exit 0 }
else { Write-Host "FAIL" -ForegroundColor Red; exit 1 }
