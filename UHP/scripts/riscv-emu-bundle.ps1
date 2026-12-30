<#
.SYNOPSIS
  Dot-sourced by finish.ps1 and package-portable.ps1: the one place that
  copies riscv-emu's own runtime surface (riscv-emu.exe + boot\firmware.bin
  - exactly what RiscvEmuLocator.LooksLikeRiscvEmuDir checks for) into a
  bundled copy next to UHP.Desktop.exe, and the one place that reads a
  riscv-emu.exe's own --version output.

  Written after #72 triage (2026-12-30) found UHP\publish\riscv-emu\
  riscv-emu.exe silently stuck at a build from before #84 added
  --console-port: package-portable.ps1 is the only thing that ever wrote
  it, finish.ps1 never touched it, and nothing compared its version to
  anything - see vision/NEXT.md's own note on this. Pulled out of
  package-portable.ps1 (which used to do this copy inline) instead of
  duplicating the same four lines into finish.ps1 too.
#>

function Copy-RiscvEmuBundle {
    <#
    .SYNOPSIS
      Copies riscv-emu.exe and boot\firmware.bin from $SourceDir (a
      checkout/build) into $DestDir (a bundled copy, e.g. publish\riscv-emu).
      Never creates $DestDir itself if it does not already exist as a
      concept - callers decide whether a missing destination means "nothing
      to do" or "create it the first time"; this function only ever writes
      into one once a caller has decided to.
    .OUTPUTS
      $true if the copy happened, $false if $SourceDir has no real build to
      copy (logged as a warning, not an error - matches this function's own
      very first caller, package-portable.ps1, which has always treated an
      unbuilt -RiscvEmuDir as "skip bundling", not a hard failure).
    #>
    param(
        [Parameter(Mandatory)] [string]$SourceDir,
        [Parameter(Mandatory)] [string]$DestDir
    )

    $sourceExe = Join-Path $SourceDir "riscv-emu.exe"
    $sourceFirmware = Join-Path $SourceDir "boot\firmware.bin"
    if (-not (Test-Path $sourceExe) -or -not (Test-Path $sourceFirmware)) {
        Write-Warning "riscv-emu.exe or boot\firmware.bin not found under '$SourceDir' - skipping riscv-emu bundling."
        return $false
    }

    $destExe = Join-Path $DestDir "riscv-emu.exe"
    # #72: since the console-socket fix (consolesock_drain_and_close), a
    # riscv-emu guest can keep running fully detached from UHP (that is the
    # point of reattach) - if $destExe is the actual image backing a
    # currently-running guest, overwriting it on disk would not fail (Windows
    # lets a running .exe's on-disk bytes be replaced; the running process
    # keeps whatever it already mapped), it would just silently desync the
    # file on disk from what is actually executing. Never kill that guest to
    # work around this - just refuse, the same "do not touch a thing you
    # don't own" instinct as everywhere else riscv-emu/QEMU processes are
    # handled in this repo.
    if (Test-Path $destExe) {
        $resolvedDestExe = (Resolve-Path $destExe).Path
        $runningFromDest = Get-Process -Name "riscv-emu" -ErrorAction SilentlyContinue | Where-Object {
            try { $_.Path -and ($_.Path -ieq $resolvedDestExe) } catch { $false }
        }
        if ($runningFromDest) {
            $pids = ($runningFromDest | ForEach-Object { $_.Id }) -join ", "
            throw "'$destExe' is currently running (PID $pids) - refusing to overwrite a running riscv-emu.exe. Shut down that guest (Force Stop if needed) and re-run; nothing was killed or changed."
        }
    }

    New-Item -ItemType Directory -Force -Path (Join-Path $DestDir "boot") | Out-Null
    Copy-Item $sourceExe $destExe -Force
    Copy-Item $sourceFirmware (Join-Path $DestDir "boot\firmware.bin") -Force
    return $true
}

function Get-RiscvEmuVersionOutput {
    <#
    .SYNOPSIS
      Runs "<ExePath> --version" and returns its trimmed stdout. Bounded
      and killed explicitly by its own PID on a timeout (CLAUDE.md's own
      rule for any ad-hoc riscv-emu invocation), even though --version
      itself is documented (src/main.c) to do no real setup first and
      should return instantly.
    #>
    param(
        [Parameter(Mandatory)] [string]$ExePath,
        [int]$TimeoutMs = 10000
    )
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $ExePath
    $psi.ArgumentList.Add("--version")
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardInput = $true
    $psi.UseShellExecute = $false
    $psi.WorkingDirectory = Split-Path $ExePath -Parent
    $proc = [System.Diagnostics.Process]::Start($psi)
    $proc.StandardInput.Close()
    $output = $proc.StandardOutput.ReadToEnd()
    $finished = $proc.WaitForExit($TimeoutMs)
    if (-not $finished) {
        $proc.Kill($true)
        throw "'$ExePath --version' did not exit within $($TimeoutMs / 1000)s."
    }
    return $output.Trim()
}
