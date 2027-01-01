using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UHP.Core.Models;

namespace UHP.Core.Services;

/// <summary>
/// vision/VISION.md's roadmap item 1: what QEMU and riscv-emu have in
/// common, so VmService (and later a web API/CLI) can drive either one
/// without ever asking "which engine is this Environment?" itself - the
/// question <see cref="EngineRegistry.GetFor"/> answers once, in the one
/// place a third engine gets added later (see VISION.md's roadmap item 5).
///
/// <see cref="VmProcessManager"/> (QEMU) and <see cref="RiscvEmuProcessManager"/>
/// (riscv-emu) both implement this directly, alongside their own existing
/// public surface (StartAsync(vm, qemuDir), GetVncEndpoint, etc.) - nothing
/// about either engine's own behavior changes here; this only gives
/// VmService a common way to reach it instead of branching on
/// EnvironmentConfig.EngineId. Extends <see cref="IConsoleSource"/>
/// (OutputReceived/ProcessExited/SendInput/ForceStop), which both already
/// implemented for an unrelated reason (ConsoleWindow/TerminalControl)
/// before this existed.
/// </summary>
public interface IEngine : IConsoleSource
{
    /// <summary>Matches EnvironmentConfig.EngineId exactly ("Qemu"/
    /// "RiscvEmu") - the identity <see cref="EngineRegistry"/> looks
    /// engines up by.</summary>
    string Id { get; }

    /// <summary>"QEMU" / "riscv-emu" - what VmHardwareDescription.EngineDisplayName
    /// already showed per engine, now owned by the engine itself.</summary>
    string DisplayName { get; }

    /// <summary>What this engine can actually do - see EngineCapabilities'
    /// own remarks. Static per engine, unlike GetHardwareDescription
    /// (which needs a real EnvironmentConfig to describe).</summary>
    EngineCapabilities Capabilities { get; }

    /// <summary>Raised whenever any Environment this engine is tracking
    /// changes run state - no payload (same convention as
    /// IVmService.StateChanged); the caller re-reads GetVmState for
    /// whatever Environment it cares about.</summary>
    event Action? StateChanged;

    /// <summary>Raised for vmId once its process has actually exited and
    /// this engine has finished draining its own console/stdio pump -
    /// strictly BEFORE GetState(vmId)/IsRunning(vmId) can ever report
    /// Stopped for this run, and before StateChanged/ProcessExited fire.
    /// Exists for exactly one reason: VmService's own last-run
    /// persistence (LastRunStore.Save) used to run inside its
    /// ProcessExited subscriber, which fires strictly AFTER
    /// OnProcessExited's own _running.Remove/State flip - so a caller
    /// that polls GetState()/IsRunning() directly (not through any event
    /// at all - UHP.SelfTest's own RunToCompletion helper does exactly
    /// this) could observe Stopped a few instructions before that save
    /// had actually run, and read a stale/missing LastRunInfo (confirmed
    /// directly: fix/last-run-before-stopped's own regression test, and
    /// a real CI failure this exact gap caused - see that PR's own
    /// description). Anything that MUST be true of this run's own
    /// persisted state before ANYONE - a poller or an event subscriber -
    /// can ever see it as Stopped belongs in a BeforeStopped subscriber,
    /// not a StateChanged/ProcessExited one.</summary>
    event Action<string>? BeforeStopped;

    /// <summary>Raised during StartAsync with a short, user-facing progress
    /// message (vmId, message) - Recent Tasks' own "Power On" row updates
    /// its Result text live from this instead of staying frozen on the
    /// generic "Running..." placeholder for however long the engine takes
    /// to actually come up. RiscvEmuProcessManager fires this once, right
    /// away, since its own StartAsync has no comparable multi-second wait;
    /// VmProcessManager (QEMU) fires it at the point its own StartAsync
    /// begins waiting on the real process.</summary>
    event Action<string, string>? StartProgress;

    /// <summary>True if this engine is the one that owns env (today: an
    /// exact EnvironmentConfig.EngineId match) - what EngineRegistry.GetFor
    /// asks each registered engine, instead of VmService hardcoding
    /// "EngineId == RiscvEmu means _riscv".</summary>
    bool CanHandle(EnvironmentConfig env);

    /// <summary>A new EnvironmentConfig for this engine's own Id, with
    /// whatever defaults make sense for it already applied (e.g.
    /// riscv-emu's own 512 MB default, sized for it rather than inherited
    /// from Platform's class default, which is sized for QEMU).</summary>
    EnvironmentConfig CreateDraft();

    /// <summary>Every architecture this engine can currently target -
    /// QEMU's own list is whatever qemu-system-*.exe binaries settings.
    /// QemuDir actually has (see QemuLocator.ListArchitectures); riscv-emu
    /// is always exactly one, fixed.</summary>
    IReadOnlyList<string> ListArchitectures(AppSettings settings);

    /// <summary>This engine's own configuration schema (vision/VISION.md's
    /// roadmap item 1: "fields, types, defaults, validation") -
    /// EnvironmentEditWindow renders one row per field instead of
    /// VmEditWindow/RiscvEmuEditWindow's own hand-laid-out, per-engine
    /// XAML. Each field's own Get/Set read and write directly on an
    /// EnvironmentConfig instance.</summary>
    IReadOnlyList<ConfigField> GetConfigSchema();

    /// <summary>This Environment's run state, in the engine-agnostic
    /// VmState enum - each engine's own internal run-state enum
    /// (VmRunState/RiscvEmuRunState) never leaves its own class.</summary>
    VmState GetVmState(string vmId);

    bool IsRunning(string vmId);

    /// <summary>This Environment's actual OS process id - for a caller
    /// that needs to act on that exact process directly (kill it, inspect
    /// it) rather than through this interface, and must not mistake some
    /// OTHER instance of the same engine binary for it. Never
    /// GetProcessesByName or similar for this reason - see
    /// UHP.SelfTest.ProcessJobIsolation's own remarks for the real leak
    /// that came from doing exactly that. Null while not running.</summary>
    int? GetProcessId(string vmId);

    /// <summary>Real host-side CPU%/memory for the actual OS process. Null
    /// when not running.</summary>
    (double cpuPercent, long memoryBytes)? GetResourceUsage(string vmId);

    /// <summary>This Environment's last real OS exit code, captured when
    /// its process exited while this engine instance was tracking it. Null
    /// if it has never exited this way yet (never started, still running,
    /// or the app restarted and this engine instance never saw it exit at
    /// all) - see VmProcessManager/RiscvEmuProcessManager's own
    /// OnProcessExited for where this is actually set.</summary>
    int? GetLastExitCode(string vmId);

    /// <summary>How long the OS process has been alive. Null when not
    /// running.</summary>
    TimeSpan? GetUptime(string vmId);

    Task<StartResult> StartAsync(EnvironmentConfig env, AppSettings settings);

    /// <summary>Graceful shutdown - see IVmService.ShutdownAsync's own
    /// remarks for what "graceful" means per engine and why
    /// ShutdownResult.TimedOut is never acted on automatically here.</summary>
    Task<ShutdownResult> ShutdownAsync(EnvironmentConfig env, AppSettings settings);

    /// <summary>Re-adopts this Environment's OS process if a previous run
    /// of this app left it running. True if it is now tracked as running,
    /// whether that is because it was just reattached or already was.
    /// Returns as soon as the OS process itself is confirmed alive -
    /// never blocks on confirming its console/QMP channel, which is real
    /// network I/O against a process this instance did not itself start
    /// (see VmProcessManager.ReattachConsoleAsync's own remarks for the
    /// real UI-thread deadlock this avoids). Use
    /// WaitForReattachConsoleAsync below when a caller genuinely needs to
    /// know that confirmation has finished, rather than racing it.</summary>
    bool TryReattach(EnvironmentConfig env);

    /// <summary>Waits (bounded by timeout) for the console/QMP confirmation
    /// TryReattach itself never waits for to finish one way or the other -
    /// for a vmId that was not just reattached (started fresh by this
    /// engine instance, or not running at all), returns immediately since
    /// there is nothing pending. Test/diagnostic use only: MainWindow
    /// itself never calls this - it is exactly the synchronous wait this
    /// whole mechanism exists to avoid forcing onto a caller.</summary>
    Task WaitForReattachConsoleAsync(string vmId, TimeSpan timeout);

    /// <summary>Extra live detail beyond GetVmState that only some engines
    /// can report (QEMU: QMP's query-status). Null if this engine has no
    /// such channel, or the Environment is not currently running.</summary>
    Task<string?> GetGuestDetailAsync(EnvironmentConfig env);

    /// <summary>What clicking "Console" on this Environment should do
    /// right now - see ConsoleAvailability's own remarks.</summary>
    (ConsoleAvailability kind, string? detail) GetConsoleAvailability(EnvironmentConfig env);

    /// <summary>Display-ready hardware facts for this Environment, with
    /// this engine's own real capabilities already baked in - see
    /// VmHardwareDescription's own remarks.</summary>
    VmHardwareDescription GetHardwareDescription(EnvironmentConfig env);

    /// <summary>The "host:port" a running Environment's GDB stub is
    /// listening on (Debug.GdbEnabled), or null if that was not set, the
    /// engine does not support it, or it is not running at all.</summary>
    string? GetGdbEndpoint(string vmId);

    /// <summary>True while this run's own GDB stub is blocking guest
    /// execution until a debugger actually connects to GetGdbEndpoint -
    /// the UI's own way to explain an otherwise-silent "Running, nothing
    /// happens" Environment (confirmed directly as a real, reported
    /// regression: before this existed, a bare-metal riscv-emu Environment
    /// with "GDB stub" on sat Running with an empty Console and no visible
    /// reason why). Always false for QEMU here - when Debug.GdbWaitForDebugger
    /// pauses it the same way, that state is already visible through
    /// GetGuestDetailAsync's own QMP "paused" report, so this exists only
    /// for riscv-emu's own stderr-only equivalent, which has no such
    /// channel.</summary>
    bool IsWaitingForDebugger(string vmId);

    /// <summary>A short, human-readable description of this run's current
    /// GDB stub state (waiting for a connection, running and attachable,
    /// debugger attached/detached), or null if Debug.GdbEnabled was not
    /// set, this engine does not support it, or nothing is running.
    /// Meant for a banner shown above the Console tab, not for the
    /// Console tab's own buffer - see
    /// RiscvEmuProcessManager.ReadStderrAsync's own remarks on why none
    /// of riscv-emu's own stderr (GDB status lines included) reaches
    /// OutputReceived at all any more (2026-12-28: the live-attach
    /// "running, can attach" line used to, and got spliced mid-word into
    /// the guest's own UART output - the same unsynchronized-pumps race
    /// that later motivated removing stderr from OutputReceived
    /// entirely, #50). Always null for QEMU, same reasoning as
    /// IsWaitingForDebugger always being false there.</summary>
    string? GetGdbStatusText(string vmId);

    /// <summary>This engine's own install status - path, found/not-found/
    /// error, version, architectures - the Engines page's own status
    /// column (Phase 6). Each engine knows which AppSettings field and
    /// which Locator class is its own; VmService.GetEngineStatusesAsync
    /// just loops over EngineRegistry.All and fills in EnvironmentCount
    /// afterward (not known here - see its own remarks), rather than
    /// branching on EngineId itself to pick a settings field/Locator.</summary>
    Task<EngineStatusInfo> GetInstallStatusAsync(AppSettings settings);
}
