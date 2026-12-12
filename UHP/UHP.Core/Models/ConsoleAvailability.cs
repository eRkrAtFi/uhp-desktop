namespace UHP.Core.Models;

/// <summary>What clicking "Console" on a VM should actually do, decided by
/// the owning engine (riscv-emu is always Stream; QEMU depends on its own
/// Display setting) rather than by the UI asking "is this RiscvEmu?" - see
/// Services.IVmEngineService.GetConsoleAvailability.</summary>
public enum ConsoleAvailability
{
    /// <summary>VM is not running - nothing to show.</summary>
    NotRunning,
    /// <summary>A live text stream this app can render itself (riscv-emu's
    /// guest UART, or a QEMU VM with Display == "console").</summary>
    Stream,
    /// <summary>A QEMU VM with Display == "vnc" - no stream here, connect a
    /// VNC client to the endpoint instead.</summary>
    Vnc,
    /// <summary>A QEMU VM with Display == "gtk"/"sdl" - it owns its own
    /// window; there is nothing for this app to show.</summary>
    ExternalWindow,
    /// <summary>Running, but this session's own engine instance never had
    /// a live connection to the guest's console - reattached to an
    /// already-running riscv-emu.exe by PID rather than having started it
    /// itself, so there are no stdio pipes to read/write (see
    /// RiscvEmuProcessManager.TryReattach's own remarks). Only riscv-emu
    /// can return this today - VmProcessManager's own QEMU console is a
    /// TCP socket (PR #11), which TryReattach there simply reconnects a
    /// fresh client to.</summary>
    NoLiveConsole,
    /// <summary>Not running, but a previous run's output was captured and
    /// is still available (VmService.GetLastRunInfo) - the Console tab can
    /// show it read-only instead of a dead end. Only VmService itself ever
    /// returns this (wrapping whichever of NotRunning/Stream/Vnc/
    /// ExternalWindow each engine reports on its own) - no IEngine
    /// implementation returns it directly, since only VmService knows
    /// about LastRunStore.</summary>
    StoppedWithLastRun,
}
