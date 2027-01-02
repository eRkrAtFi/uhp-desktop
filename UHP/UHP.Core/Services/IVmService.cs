using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UHP.Core.Models;

namespace UHP.Core.Services;

/// <summary>ShutdownAsync's own result. TimedOut is what the caller uses
/// to decide whether to offer Force Stop - see ShutdownAsync's own
/// remarks for why it is never acted on automatically.</summary>
public readonly record struct ShutdownResult(string Message, bool TimedOut);

/// <summary>StartAsync's own result - what Recent Tasks' "Power On" row
/// bases its success/failure on, instead of a later, separately-checked
/// IsRunning() that can already be stale for a guest that finishes very
/// quickly (see vision/NEXT.md's "Known issue: short-lived VM UX").
/// Started: the process launched and is (or, by the time this returned,
/// was) actually running. RanToCompletion: it ran and already exited on
/// its own before this call even returned (e.g. a bare-metal guest that
/// halts itself in well under a second) - not a failure. Failed: it never
/// got to run at all (bad config, the binary could not be found, the OS
/// process itself failed to start, ...).</summary>
public enum StartOutcome { Started, RanToCompletion, Failed }

public readonly record struct StartResult(StartOutcome Outcome, string Message);

/// <summary>
/// The one thing a UI (or, eventually, a web API or CLI) needs to manage
/// and drive VMs of either engine - QEMU or riscv-emu - without ever
/// having to ask "which one is this?" itself, and without holding a
/// VmStore or either per-engine manager directly. Every place that
/// question used to get answered with an if/else in MainWindow.xaml.cs
/// now gets answered once, here, inside <see cref="VmService"/>.
///
/// Extends <see cref="IConsoleSource"/> so the same instance doubles as the
/// console source every <see cref="ConsoleWindow"/>-equivalent view needs
/// (SendInput/ForceStop/OutputReceived/ProcessExited), instead of the
/// caller having to pick which underlying per-engine manager owns a given
/// VM - both managers safely no-op for a VM ID they do not recognize
/// (TryGetValue-and-return), so forwarding a call to both unconditionally
/// is correct, not just convenient.
/// </summary>
public interface IVmService : IConsoleSource, IDisposable
{
    // --- VM list management (was VmStore, called directly by MainWindow) ---

    /// <summary>Every persisted VM, freshly loaded from disk, with any that
    /// were left running by a previous instance of this app re-adopted
    /// (see TryReattach) before being returned.</summary>
    IReadOnlyList<EnvironmentConfig> LoadAll();

    /// <summary>Every config file the most recent LoadAll() quarantined
    /// (left untouched on disk, copied aside for diagnosis, not loaded)
    /// rather than risk loading or migrating - see EnvironmentStore.
    /// LastQuarantinedFiles's own remarks. Callers (MainWindow in
    /// particular) should check this right after calling LoadAll() and
    /// tell the user, since a quarantined Environment otherwise just
    /// silently does not appear in the list with no explanation at all.</summary>
    IReadOnlyList<string> LastQuarantinedFiles { get; }

    void Save(EnvironmentConfig vm);
    void Delete(EnvironmentConfig vm);

    /// <summary>True if this Environment was saved by a build newer than
    /// this one - see EnvironmentMigration.IsFromNewerSchema's own
    /// remarks. Callers should check this before offering to edit/Save,
    /// not only rely on Save's own refusal, so the UI can show a clear
    /// message up front instead of an exception.</summary>
    bool IsReadOnlyNewerSchema(EnvironmentConfig vm);

    /// <summary>Case-insensitive, optionally excluding one Environment's
    /// own Id (for a rename/edit check against every *other* Environment).</summary>
    bool IsNameTaken(string name, string? excludeId = null);

    /// <summary>baseName itself if free, else the first free "baseName 2",
    /// "baseName 3", ... .</summary>
    string SuggestEnvironmentName(string baseName);

    /// <summary>v1.0 roadmap item 3 (#67) - other Environments' own
    /// port-forward rules that collide with vm's, by (Protocol,
    /// HostAddress, HostPort). Save-time warning only, never a block -
    /// see VmService's own FindPortForwardWarnings remarks for why.
    /// Empty means no collision found.</summary>
    IReadOnlyList<string> FindPortForwardWarnings(EnvironmentConfig vm);

    /// <summary>A new EnvironmentConfig of the given Kind, with that engine's own
    /// sensible defaults already applied (e.g. riscv-emu's 512 MB default,
    /// which is sized for it, not inherited from EnvironmentConfig's own class
    /// default sized for QEMU).</summary>
    EnvironmentConfig CreateDraft(string kind);

    /// <summary>engineId's own configuration schema - see
    /// IEngine.GetConfigSchema's own remarks. What EnvironmentEditWindow
    /// renders instead of VmEditWindow/RiscvEmuEditWindow's own hand-laid-
    /// out, per-engine XAML.</summary>
    IReadOnlyList<Models.ConfigField> GetConfigSchema(string engineId);

    /// <summary>engineId's own architecture list (QEMU: whatever
    /// qemu-system-*.exe binaries settings.QemuDir actually has; riscv-emu:
    /// always exactly one, fixed).</summary>
    IReadOnlyList<string> ListArchitectures(string engineId, AppSettings settings);

    /// <summary>engineId's own static capabilities - see
    /// EngineCapabilities' own remarks.</summary>
    Models.EngineCapabilities GetCapabilities(string engineId);

    // --- Engine operations ---

    /// <summary>A VM's engine-agnostic run state right now.</summary>
    VmState GetState(EnvironmentConfig vm);
    bool IsRunning(EnvironmentConfig vm);

    /// <summary>See IEngine.GetProcessId's own remarks - this VM's actual
    /// OS process id, for a caller that needs to act on that exact process
    /// directly rather than through this interface. Null while not
    /// running.</summary>
    int? GetProcessId(EnvironmentConfig vm);

    /// <summary>Real host-side CPU%/memory/uptime for the VM's actual OS
    /// process. All zero/null fields when not running. Prefer subscribing
    /// to StatsReceived for live updates over polling this in a loop - see
    /// its own remarks for why.</summary>
    VmSnapshot GetSnapshot(EnvironmentConfig vm);

    /// <summary>Extra live detail beyond State that only QEMU can report
    /// (over QMP, e.g. "running" vs "paused") - null for a riscv-emu VM
    /// (no QMP-equivalent channel exists) and for a VM that is not
    /// currently Running.</summary>
    Task<string?> GetGuestDetailAsync(EnvironmentConfig vm);

    /// <summary>Display-ready hardware facts (CPU, memory, disk, network,
    /// console, accelerator) for this VM's Kind - see
    /// VmHardwareDescription's own remarks. Feeds Phase 3's "Hardware"
    /// card; today's grid/toolbar do not need it.</summary>
    VmHardwareDescription GetHardwareDescription(EnvironmentConfig vm);

    Task<StartResult> StartAsync(EnvironmentConfig vm, AppSettings settings);

    /// <summary>This VM's last real OS exit code (see IEngine.GetLastExitCode's
    /// own remarks) - null if it has never exited this way yet.</summary>
    int? GetLastExitCode(EnvironmentConfig vm);

    /// <summary>What the Console tab shows read-only for a Stopped VM -
    /// null if this VM has never run at all. See LastRunInfo's own
    /// remarks for why StartedAt specifically can be null even when this
    /// itself is not.</summary>
    Models.LastRunInfo? GetLastRunInfo(EnvironmentConfig vm);

    /// <summary>Graceful shutdown. For QEMU: ACPI power-down over QMP,
    /// then genuinely waits (up to settings.ShutdownTimeoutSeconds) for
    /// the real process to exit on its own - fixed in #95, which found
    /// the guest's own real response to ACPI is unobservable on any other
    /// channel this app reads, so waiting out the process exit is the
    /// only way to tell "ignored" from "still deciding" at all. For
    /// riscv-emu: types Workload.ShutdownCommand at the guest's own
    /// console and genuinely waits (up to the same settings.
    /// ShutdownTimeoutSeconds - generalized to cover both engines once
    /// #95's own first fix proved an 8s fixed wait was too short for a
    /// real guest OS's own ACPI shutdown, which can genuinely take tens
    /// of seconds or, for Windows, minutes) for the real process to exit
    /// on its own - see RiscvEmuProcessManager.ShutdownGracefullyAsync's
    /// own remarks for why neither engine's leg ever auto-escalates to
    /// Force Stop by itself. ShutdownResult.TimedOut is what the UI uses,
    /// for either engine, to decide whether to offer Force Stop for a VM
    /// that did not respond in time - see
    /// VmProcessManager.StopGracefullyAsync's own remarks for why a QEMU
    /// "virt" (riscv64/aarch64) guest in particular can never respond to
    /// this at all, not just occasionally fail to. Either way, this wait
    /// timing out (and the UI's own Force-Stop-offer dialog then being
    /// declined) never stops either engine from continuing to watch the
    /// real OS process - a guest that later shuts itself down on its own
    /// still flips this VM to Stopped with no further action needed.</summary>
    Task<ShutdownResult> ShutdownAsync(EnvironmentConfig vm, AppSettings settings);

    /// <summary>What clicking "Console" on this VM should do right now -
    /// see <see cref="ConsoleAvailability"/>. The second value is the VNC
    /// endpoint ("host:port") when the first is Vnc, otherwise null.</summary>
    (ConsoleAvailability kind, string? detail) GetConsoleAvailability(EnvironmentConfig vm);

    /// <summary>The "host:port" a running VM's GDB stub (Debug.GdbEnabled)
    /// is listening on, or null if that was not set or it is not running.</summary>
    string? GetGdbEndpoint(EnvironmentConfig vm);

    /// <summary>See IEngine.IsWaitingForDebugger's own remarks - also
    /// pushed on every VmStats tick (StatsReceived) for the UI's own live
    /// binding; exposed here too so a caller (UHP.SelfTest included) can
    /// read it directly without waiting on that ~2s tick.</summary>
    bool IsWaitingForDebugger(EnvironmentConfig vm);

    /// <summary>See IEngine.GetGdbStatusText's own remarks - a short
    /// status line meant for a banner above the Console tab, not for the
    /// Console tab's own buffer.</summary>
    string? GetGdbStatusText(EnvironmentConfig vm);

    /// <summary>"Reset UEFI variables" (EnvironmentDetail, roadmap item 4) -
    /// deletes this Environment's own NVRAM file so the next Start copies
    /// a fresh one from Firmware.UefiVarsTemplatePath again. Refuses while
    /// running - see VmProcessManager.ResetUefiVariables's own remarks.
    /// Harmless (and pointless) to call for a riscv-emu Environment; the
    /// UI only ever offers this where EngineCapabilities.SupportsUefi and
    /// Firmware.UefiProfile are both set, which excludes that engine
    /// already.</summary>
    string ResetUefiVariables(EnvironmentConfig vm);

    /// <summary>Closes this Environment's own console connection (Display
    /// == "console") without touching the Environment itself - QEMU's
    /// own chardev socket keeps listening regardless, so a later
    /// TryReattach can simply reconnect (see VmProcessManager's own
    /// remarks on why this moved off a stdio pipe and onto a TCP socket
    /// at all). A no-op otherwise. Not wired to any UI action today - a
    /// real app restart already does this itself, from the OS side, the
    /// instant the old process's own socket handle goes away; this
    /// exists so UHP.SelfTest can exercise that same reconnect
    /// deliberately, inside one continuously-running process where
    /// nothing else ever would.</summary>
    void DisconnectConsole(EnvironmentConfig vm);

    /// <summary>Quits the real qemu-system-*.exe process cleanly via its
    /// own QMP "quit" command, instead of SIGKILL (ForceStop) - see
    /// VmProcessManager.QuitViaQmpAsync's own remarks. Not wired to any
    /// UI action today; used by UHP.SelfTest to compare NVRAM
    /// persistence across an abrupt kill vs. a clean exit.</summary>
    Task<bool> QuitViaQmpAsync(EnvironmentConfig vm);

    /// <summary>Re-adopts this VM's OS process if a previous run of this
    /// app (or this one, after a crash) left it running - see
    /// VmProcessManager/RiscvEmuProcessManager.TryReattach for how each
    /// engine does this. Returns true if the VM is now tracked as running,
    /// whether that is because it was just reattached or already was.</summary>
    bool TryReattach(EnvironmentConfig vm);

    /// <summary>See IEngine.WaitForReattachConsoleAsync's own remarks -
    /// test/diagnostic use only, never called from MainWindow itself.</summary>
    Task WaitForReattachConsoleAsync(EnvironmentConfig vm, TimeSpan timeout);

    // --- Idempotency guards (bug: a double-click on Console, Power On,
    // Shut Down, or Force Stop could race before the UI alone noticed -
    // see VmService's own remarks on why each guard lives here rather than
    // in MainWindow's own dictionary/flag) ---

    /// <summary>Claims the one console session a VM may have open at a
    /// time - returns true only for the first caller for a given vmId;
    /// every later call returns false until <see cref="EndConsoleSession"/>
    /// releases it. The caller (MainWindow.OpenConsoleWindow) uses this to
    /// decide "create a new ConsoleWindow" vs. "just activate the existing
    /// one" - the window itself has to live in the WPF project, but this
    /// decision does not, and is tested without one.</summary>
    bool TryBeginConsoleSession(string vmId);
    void EndConsoleSession(string vmId);

    /// <summary>True while a Power On/Shut Down/Force Stop/Delete is
    /// already running for this VM - StartAsync/ShutdownAsync/ForceStop
    /// all claim and release this internally, so a second call for the
    /// same VM while one is in flight gets turned away with a message
    /// instead of running concurrently. The UI also disables the
    /// corresponding buttons while this is true (see
    /// MainWindow.RefreshToolbarState), but this is the real guard, not
    /// just a UI nicety on top of it.</summary>
    bool IsActionInProgress(string vmId);

    // --- History (Phase 3's Performance/Console-preview cards) - kept
    // here, fed continuously regardless of whether any window is open
    // to look at it, not recomputed/re-captured only once a window
    // happens to ask - see VmService's own remarks on each. ---

    /// <summary>Up to the last hour of host-CPU% samples for this VM,
    /// oldest first.</summary>
    IReadOnlyList<CpuSample> GetCpuHistory(string vmId);

    /// <summary>Everything captured on this VM's console since its
    /// current run started.</summary>
    string GetConsoleBuffer(string vmId);

    /// <summary>The last few lines of <see cref="GetConsoleBuffer"/>.</summary>
    string GetConsolePreview(string vmId, int lines = 15);

    /// <summary>Where this VM's own engine diagnostic log file lives (see
    /// EngineLogService) - not guaranteed to exist yet (a VM that has never
    /// started has no log, and a fresh file is only created on its first
    /// actual write), just the path, for the UI's own "Open engine log"
    /// affordance to point at.</summary>
    string GetEngineLogPath(string vmId);

    // --- Recent Tasks (Phase 4) - a real, persisted history of actions,
    // not the old free-text line-per-action feed. StartAsync/ShutdownAsync/
    // ForceStop already record their own task internally (begin on entry,
    // complete once the result is known) - RecordTask is for the caller's
    // own one-shot actions (Create/Edit/Delete VM, Create Disk) that have
    // no meaningful "in progress" phase of their own, and for anything
    // else worth a row (e.g. a blocked Edit/Delete because the VM is still
    // running). A VM's process exiting on its own is recorded internally
    // too (see VmService's own unexpected-stop detector) - no caller
    // action needed for that one. ---

    /// <summary>Most recent first, capped at 200 regardless of what is
    /// asked for.</summary>
    IReadOnlyList<Models.TaskRecord> GetRecentTasks(int count = 200);

    /// <summary>Records a one-shot action with no "in progress" phase
    /// worth showing - see this section's own remarks for which ones.</summary>
    void RecordTask(string name, string target, bool success, string result);

    /// <summary>Fires after any task is recorded or completed, including
    /// StartAsync/ShutdownAsync/ForceStop's own internal recording and the
    /// unexpected-stop detector - the UI's cue to re-read GetRecentTasks
    /// and rebind, same as ITaskHistory.Changed (which this forwards).</summary>
    event Action? TasksChanged;

    // --- Events ---

    /// <summary>Raised whenever any VM's run state changes, for either
    /// engine - the UI re-reads GetState/IsRunning for whatever it cares
    /// about rather than this event carrying a payload.</summary>
    event Action? StateChanged;

    /// <summary>Pushed roughly every 2 seconds for every currently-running
    /// VM (both engines, one unified cadence) - CPU%/memory/uptime/guest
    /// detail for all of them, plus the latest MIPS/instruction-count
    /// sample for a riscv-emu VM if one has arrived since the last push.
    /// riscv-emu's own stats line can arrive far more often than 2s (it is
    /// tied to simulated instruction count, not wall-clock time) - this
    /// event deliberately does not re-broadcast every single one of those;
    /// it caches the latest and folds it into the next regular tick, so a
    /// subscriber marshaling onto a UI thread never gets flooded.</summary>
    event Action<string, VmStats>? StatsReceived;

    // --- Phase 6: Host/Storage/Networking/Engines pages - UI only ever
    // renders what these return; every fact behind them (host OS/CPU/RAM/
    // disk, WHPX, qemu-img info, --version, which Environment uses which
    // disk) is gathered here, not recomputed in XAML/code-behind. ---

    /// <summary>Host machine facts, independent of any one Environment -
    /// the Host page's data, including the running/total summary that
    /// used to sit above the navigator tree. See HostInfo's own
    /// remarks.</summary>
    Models.HostInfo GetHostInfo();

    /// <summary>Both registered engines' own install status (path,
    /// found/not-found/error, version, architectures) - the Engines
    /// page's data. EnvironmentCount is filled in here (the per-engine
    /// count each IEngine.GetInstallStatusAsync itself leaves at 0 - see
    /// its own remarks), from the same loaded list GetHostInfo uses. A
    /// fresh read every call, not cached - this page's whole point is
    /// "what is actually there right now."</summary>
    Task<IReadOnlyList<Models.EngineStatusInfo>> GetEngineStatusesAsync(AppSettings settings);

    /// <summary>Every disk image this app knows about - every
    /// Environment's own Workload.DiskPath, plus everything in the disk
    /// registry (DiskRegistryStore - every disk ever created via
    /// "Create disk" or added via "Add existing disk", regardless of
    /// where it actually lives) - the Storage page's data. Queries
    /// qemu-img info for format/size when QEMU is available; Format/
    /// sizes are null otherwise, not a wrong zero.</summary>
    Task<IReadOnlyList<Models.DiskInfo>> GetDiskInventoryAsync(AppSettings settings);

    /// <summary>Every Environment's own network configuration, read-only -
    /// the Networking page's data (no port forwarding yet).</summary>
    IReadOnlyList<Models.NetworkInfo> GetNetworkInventory();

    /// <summary>Every Environment (by Name) whose Workload.DiskPath is
    /// this exact file - empty if none. "Create disk" uses this to
    /// decide whether overwriting an existing file can ever be offered
    /// at all (never, if anything is actually using it).</summary>
    IReadOnlyList<string> GetEnvironmentsUsingDisk(string path);

    /// <summary>Un-registers a disk from the list - never deletes the
    /// actual file (PR #7 feedback - "Open folder" is there for anyone
    /// who genuinely wants to delete it themselves). Refuses (returns a
    /// message, removes nothing) unless it is currently used by no
    /// Environment at all, checked twice (once up front, once
    /// immediately before the actual removal) to close a real race
    /// against another Save/StartAsync attaching this exact disk to
    /// some Environment in between.</summary>
    Task<string> RemoveDiskFromListAsync(string path);

    /// <summary>This Environment's own qcow2 internal snapshots (issue
    /// #66) - see Services.SnapshotService's own remarks for exactly how
    /// this is read (QMP live / qemu-img stopped) and why. Empty, not an
    /// error, for a non-QEMU Environment, one with no disk, or a raw-
    /// backed disk.</summary>
    Task<IReadOnlyList<DiskSnapshotInfo>> ListSnapshotsAsync(EnvironmentConfig vm, AppSettings settings);

    /// <summary>Creates a new qcow2 internal snapshot named name - live
    /// (QMP job) or stopped (qemu-img), whichever this Environment
    /// currently is. See Services.SnapshotService's own remarks for the
    /// UEFI/NVRAM and free-space rules this enforces before ever
    /// touching the disk.</summary>
    Task<SnapshotOperationResult> CreateSnapshotAsync(EnvironmentConfig vm, AppSettings settings, string name);

    /// <summary>Restores this Environment's disk (and, for a UEFI
    /// Environment, its NVRAM sidecar) to the state it was in at the
    /// named snapshot.</summary>
    Task<SnapshotOperationResult> RestoreSnapshotAsync(EnvironmentConfig vm, AppSettings settings, string name);

    /// <summary>Deletes the named snapshot (and its NVRAM sidecar, if
    /// any) outright.</summary>
    Task<SnapshotOperationResult> DeleteSnapshotAsync(EnvironmentConfig vm, AppSettings settings, string name);

    /// <summary>Registers an existing disk file in the list ("Add
    /// existing disk", Storage page) - also what CreateDiskWindow calls
    /// right after a successful create, so every disk made that way is
    /// recorded the same way regardless of where it was saved. Refuses
    /// (registers nothing) for a path that does not actually exist.</summary>
    Task<string> RegisterDiskAsync(string path);
}
