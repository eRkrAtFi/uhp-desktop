using System;

namespace UHP.Core.Models;

/// <summary>
/// The minimum needed to re-discover a VM's actual OS process after this
/// app restarts (crash, update, manual kill) without it having seen that
/// process exit. Written by VmProcessManager/RiscvEmuProcessManager next to
/// the VM's own config (see Services/RuntimeStateStore), deliberately kept
/// out of EnvironmentConfig itself since it is runtime state, not part of the VM's
/// persisted definition.
/// </summary>
public class RuntimeState
{
    public int Pid { get; set; }

    /// <summary>The OS process name (Process.ProcessName, no ".exe") the PID
    /// is expected to belong to - e.g. "qemu-system-x86_64" or "riscv-emu".
    /// Checked on reattach because Windows recycles PIDs: a PID this file
    /// remembers could belong to an unrelated process by the time the app
    /// reads it back, if enough time and process churn happened in between.</summary>
    public string ProcessName { get; set; } = "";

    /// <summary>QEMU's QMP port, so a reattached VM can still be asked for a
    /// graceful shutdown or live status. Null for a RiscvEmu VM - it has no
    /// QMP-equivalent control channel.</summary>
    public int? QmpPort { get; set; }

    /// <summary>QEMU's VNC port (see VmProcessManager.RunningVm.VncPort),
    /// so a reattached VM started with Display == "vnc" can still report
    /// where to connect. Null for every other Display value and for every
    /// RiscvEmu VM.</summary>
    public int? VncPort { get; set; }

    /// <summary>The resolved GDB stub port (see
    /// VmProcessManager/RiscvEmuProcessManager.RunningVm's own GdbPort),
    /// so a reattached Environment started with Debug.GdbEnabled can
    /// still report where to attach a debugger. Null unless
    /// Debug.GdbEnabled was set.</summary>
    public int? GdbPort { get; set; }

    /// <summary>The local TCP port the guest console listens on - QEMU's
    /// own chardev socket (VmProcessManager.RunningVm's own ConsolePort,
    /// set whenever Display == "console") or riscv-emu's own
    /// --console-port listener (RiscvEmuProcessManager.RunningRiscvEmu's
    /// own ConsolePort, set unconditionally - every RiscvEmu VM has one),
    /// so a reattached Environment can reconnect and show live output
    /// again - unlike a "-serial stdio"/stdio-pipe console, a TCP socket
    /// is not tied to the app instance that originally started the
    /// process. Null only for a QEMU VM whose Display is not "console".</summary>
    public int? ConsolePort { get; set; }

    /// <summary>Process.StartTime (UTC) at the moment this app itself
    /// started the process - not just "when this object was saved", which
    /// would be a moment later and not bit-for-bit comparable. Checked on
    /// reattach alongside ProcessName: the same binary name is not enough
    /// to prove it is the SAME process, since two VMs of the same engine
    /// (or an unrelated riscv-emu.exe/qemu-system-*.exe a developer started
    /// by hand) share a ProcessName - a recycled PID could coincidentally
    /// land on one of those instead of genuinely being this VM's own
    /// process. Process.StartTime is read from the OS for the exact same
    /// PID both times, so it either matches exactly or it is provably a
    /// different process.</summary>
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
}
