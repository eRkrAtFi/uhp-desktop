using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using UHP.Core.Models;

namespace UHP.Core.Services;

/// <summary>
/// The only place left that still knows "QEMU" and "riscv-emu" are two
/// different engines - everything above this (the WPF app today; a web API
/// or CLI tomorrow) talks to <see cref="IVmService"/> instead. See that
/// interface's own remarks for the overall shape. Also the only place that
/// still touches <see cref="EnvironmentStore"/> directly - the UI holds a
/// list of EnvironmentConfig it got from <see cref="LoadAll"/>, not an
/// EnvironmentStore of its own.
/// </summary>
public class VmService : IVmService, IDisposable
{
    private readonly EnvironmentStore _store = new();
    private readonly VmProcessManager _qemu = new();
    private readonly RiscvEmuProcessManager _riscv = new();
    private readonly DiskRegistryStore _diskRegistry = new();

    // The one place a new engine gets registered (see
    // vision/VISION.md's roadmap item 5) - everything below looks an
    // engine up here by EnvironmentConfig instead of branching on
    // EnvironmentConfig.EngineId itself. _qemu/_riscv stay as typed fields
    // (not just entries in _engines) only because a couple of things
    // below are genuinely engine-specific rather than part of IEngine's
    // own common surface (riscv-emu's own StatsReceived/MIPS signal - no
    // other engine has anything like it, and IEngine does not need to
    // pretend otherwise).
    private readonly EngineRegistry _engines;

    // QEMU-only (issue #66) - constructed directly with this instance's own
    // _qemu, same reasoning as _qemu/_riscv themselves above: snapshots
    // have no riscv-emu equivalent at all and do not belong behind IEngine.
    private readonly SnapshotService _snapshots;

    // The configs this instance knows about - populated by LoadAll, kept in
    // sync by Save/Delete - so the stats timer below has something to poll
    // without the UI having to hand it a list every tick.
    private readonly List<EnvironmentConfig> _configs = new();
    private readonly object _configsLock = new();

    // riscv-emu's own "riscv-emu: stats ..." line can arrive many times a
    // second (tied to simulated instruction count, not wall-clock time) -
    // cached here rather than re-broadcast immediately, so StatsReceived
    // fires on one predictable ~2s cadence for every VM regardless of
    // engine. Cleared on process exit so a stopped VM's last-known MIPS
    // does not linger and get attached to a later, unrelated run.
    private readonly Dictionary<string, (ulong Instructions, double Mips)> _latestRiscvStats = new();

    private readonly Timer _statsTimer;
    private int _polling; // 0/1 guard against overlapping ticks if a QMP round trip runs long

    // "One console per VM" and "one in-flight action per VM" - both just a
    // HashSet.Add's own atomicity (true only for whoever adds the vmId
    // first), not anything WPF-specific: a ConsoleWindow still has to live
    // in the WPF project (it is one), but the yes/no decision of whether to
    // open a new one or just reuse what is already there belongs here,
    // where it can be tested without a window - see IVmService's own
    // remarks and UHP.SelfTest's dedicated test for this.
    private readonly HashSet<string> _activeConsoleSessions = new();
    private readonly object _consoleSessionLock = new();
    private readonly HashSet<string> _busyVmIds = new();
    private readonly Dictionary<string, string> _inProgressAction = new();
    private readonly object _busyLock = new();

    // Force Stop (Process.Kill) is near-instant - EndAction already runs,
    // clearing _inProgressAction, a short moment before the OS's own
    // Process.Exited notification actually arrives (an async callback on
    // a different thread). Without this, that late-arriving StateChanged
    // reaches DetectUnexpectedStop with GetInProgressAction already back
    // to null, so its own in-progress guard no longer applies, and it
    // records a second, duplicate row for the exact same stop Force
    // Stop's own RecordInstant already recorded - confirmed directly as
    // a real race, not a hypothetical, by UHP.SelfTest's own dedicated
    // regression check. Shut Down is deliberately NOT included here: its
    // own ACPI request does not reliably cause an immediate transition
    // (the guest decides if/when), so a later, separate stop is still
    // supposed to get DetectUnexpectedStop's own row - see ShutdownAsync's
    // own remarks. Cleared at the start of the VM's next StartAsync too,
    // so a flag that is somehow never consumed (the process was already
    // gone, no Exited event ever fires) cannot leak into suppressing an
    // unrelated, later stop after a restart.
    private readonly HashSet<string> _suppressNextDetectedStop = new();

    // Recent Tasks (Phase 4) - see ITaskHistory's own remarks. _lastKnownState
    // is this service's own copy of "what did GetState(vm) last report",
    // used only to detect a transition INTO Stopped nobody here asked for
    // (see DetectUnexpectedStop) - deliberately separate from VmListItem's
    // own State property (a WPF-layer concern this has no business
    // depending on).
    private readonly TaskHistoryService _history = new();
    private readonly Dictionary<string, VmState> _lastKnownState = new();
    private readonly object _lastKnownStateLock = new();

    // Same transition-only idea as _lastKnownState above, for a QMP round
    // trip that timed out during routine polling (VmProcessManager.
    // QueryGuestStatusAsync's own "qmp-timeout" sentinel, never surfaced
    // to StatsReceived's own GuestDetail - see DetectQmpTimeout) - a
    // Recent Tasks row the moment QMP goes from responsive to
    // unresponsive, not one on every ~2s tick for as long as it stays
    // that way.
    private readonly HashSet<string> _qmpTimedOutVmIds = new();
    private readonly object _qmpTimedOutLock = new();

    // CPU history for the detail page's "last hour" graph (Phase 3) - kept
    // here, fed from the same PollStatsAsync tick StatsReceived already
    // uses, so it exists and keeps growing whether or not any window is
    // currently showing it (open the detail page an hour into a VM's
    // run and the graph is already full, not starting from empty).
    // 1800 entries at the ~2s polling cadence below = about an hour;
    // RingBuffer's own fixed capacity is what keeps a VM that runs for
    // days from growing this without bound.
    private const int CpuHistoryCapacity = 1800;
    private readonly Dictionary<string, RingBuffer<CpuSample>> _cpuHistory = new();
    private readonly object _cpuHistoryLock = new();

    // Console output, captured continuously for every VM regardless of
    // whether a ConsoleWindow is open - previously output only existed
    // for as long as *something* was subscribed to OutputReceived, so a
    // boot log that finished scrolling by before anyone thought to open
    // the console was gone for good. Cleared at the start of each
    // StartAsync, not kept across runs - "the boot log" means *this*
    // run's, not some stale one from hours ago. Same retention cap
    // ConsoleWindow's own local buffer already uses, applied here too
    // now that this is the buffer ConsoleWindow actually seeds itself
    // from (see GetConsoleBuffer).
    private const int MaxConsoleBufferChars = 500_000;
    private readonly Dictionary<string, StringBuilder> _consoleBuffers = new();
    private readonly object _consoleBuffersLock = new();

    // This run's own start time - recorded directly for a run this
    // VmService instance itself started (StartAsync), backfilled from the
    // OS process's own StartTime for one it only reattached to
    // (TryReattach below, via IEngine.GetUptime) - so only a VM whose
    // process could not be reattached to at all (already gone by the time
    // this instance looked) ever ends up with no entry. See
    // LastRunStore/GetLastRunInfo and ProcessExited below for why a
    // missing entry still produces a record, just with a null StartedAt
    // instead of a guessed one.
    private readonly Dictionary<string, DateTime> _runStartedAt = new();
    private readonly object _runStartedAtLock = new();

    // This run's own "Power On" Recent Tasks row id, for however long
    // StartAsync is actually in flight - what routes each engine's own
    // StartProgress(vmId, message) into TaskHistory.UpdateTaskProgress
    // for the right row, since StartProgress itself only carries vmId.
    private readonly Dictionary<string, string> _activeStartTaskIds = new();
    private readonly object _activeStartTaskIdsLock = new();

    public VmService()
    {
        _engines = new EngineRegistry(_qemu, _riscv);
        _snapshots = new SnapshotService(_qemu);

        _riscv.StatsReceived += (vmId, s) => { lock (_latestRiscvStats) _latestRiscvStats[vmId] = (s.Instructions, s.Mips); };
        ProcessExited += vmId =>
        {
            lock (_latestRiscvStats) _latestRiscvStats.Remove(vmId);
            // A console session that outlives its own process (the window
            // is still open, showing the guest's last output) is fine and
            // deliberate - see ConsoleWindow's own remarks - so this does
            // NOT end the console session, only cleans up the stats cache.
            // The console *buffer* is left alone for the same reason -
            // the last thing the guest said (e.g. "Power down") needs to
            // stay readable after the process is already gone.
        };
        // Wired through _engines.All, not two separate per-engine
        // subscriptions - a third engine registered here later (see
        // EngineRegistry's own remarks) gets these for free.
        foreach (var engine in _engines.All)
        {
            engine.OutputReceived += AppendToConsoleBuffer;
            // Wired directly to each engine's own event, not through this
            // class's own StateChanged property below - that property has
            // no backing delegate of its own (its add/remove just forward
            // to each registered engine directly), so there is nothing for
            // this class itself to subscribe to there even though external
            // callers (MainWindow) can.
            engine.StateChanged += DetectUnexpectedStop;
            // fix/last-run-before-stopped: was a ProcessExited subscriber
            // (which still fires strictly after the engine's own
            // GetState/IsRunning flip to Stopped - see each engine's own
            // OnProcessExited remarks) - moved to BeforeStopped, which
            // fires BEFORE that flip, so a caller that polls GetState()
            // directly (not through any event - UHP.SelfTest's own
            // RunToCompletion helper does exactly this) can never again
            // observe Stopped before this save has actually happened.
            engine.BeforeStopped += SaveLastRunInfo;
            engine.StartProgress += (vmId, message) =>
            {
                string? taskId;
                lock (_activeStartTaskIdsLock) _activeStartTaskIds.TryGetValue(vmId, out taskId);
                if (taskId != null) _history.UpdateTaskProgress(taskId, message);
            };
        }
        // fix/recycle-bin-verify's own shared notification point - see
        // RecycleFallbackNotice's own remarks. Subscribed exactly once per
        // instance and unsubscribed in Dispose (not a one-time, process-
        // wide subscription) because RecycleBin.OnFallback is a static
        // event: UHP.SelfTest creates many VmService instances in the same
        // process over one run, and each would otherwise add yet another
        // handler on top of every previous instance's own, still-live one.
        RecycleBin.OnFallback += OnRecycleBinFallback;
        _statsTimer = new Timer(async _ => await PollStatsAsync().ConfigureAwait(false), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    private void OnRecycleBinFallback(RecycleFallbackNotice notice) =>
        _history.RecordInstant("Recycle Bin", Path.GetFileName(notice.OriginalPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
            notice.Outcome == RecycleOutcome.MovedToAppTrash, notice.Message);

    /// <summary>Last-run persistence (Console tab, Stopped state) - written
    /// here, once, right as the run actually ends, rather than on every
    /// console byte. Only one of _qemu/_riscv will ever have an exit code
    /// for this vmId (each VM belongs to exactly one engine) - null from
    /// both is the "not seen exit yet" case, which cannot happen here
    /// (BeforeStopped only fires once the engine itself has already
    /// recorded it), but is still a safe null rather than a throw if it
    /// ever somehow did. Subscribed to each engine's own BeforeStopped,
    /// not ProcessExited - see this method's own call site for why that
    /// distinction is the entire point of fix/last-run-before-stopped.</summary>
    internal static Action<string>? TestDelayBeforeSave;

    private void SaveLastRunInfo(string vmId)
    {
        // Test-only seam (never set outside UHP.SelfTest's own
        // fix/last-run-before-stopped regression test) - a deliberate,
        // blocking (not async: BeforeStopped is a plain synchronous
        // event, and must stay one - an async subscriber here would be
        // fire-and-forget from OnProcessExited's perspective, which
        // would silently reopen exactly the race this fix closes) stall
        // right where this method starts. Because BeforeStopped fires
        // BEFORE the state flip, this stall - however long - delays the
        // flip along with it: GetState() cannot report Stopped until
        // this method (stall included) has returned. A regression that
        // moved this call back to firing AFTER the flip (e.g. a
        // ProcessExited subscriber, as it used to be) would instead let
        // the flip happen first, then stall HERE while GetState() already
        // says Stopped - exactly the window a poller could land in.
        TestDelayBeforeSave?.Invoke(vmId);

        DateTime? startedAt;
        lock (_runStartedAtLock)
        {
            startedAt = _runStartedAt.TryGetValue(vmId, out var s) ? s : null;
            _runStartedAt.Remove(vmId);
        }
        var exitCode = _qemu.GetLastExitCode(vmId) ?? _riscv.GetLastExitCode(vmId);
        LastRunStore.Save(vmId, new LastRunInfo
        {
            StartedAt = startedAt,
            CompletedAt = DateTime.Now,
            ExitCode = exitCode,
            Output = GetConsoleBuffer(vmId),
        });
    }

    /// <summary>Recent Tasks' own record of a VM's process exiting without
    /// this app itself having asked it to - closing a QEMU gtk/sdl window
    /// directly, a crash, or a graceful ACPI shutdown (StartAsync/
    /// ShutdownAsync/ForceStop's own task-recording already ends the
    /// moment its own call returns, long before the guest's ACPI request
    /// actually finishes) completing well after the fact. Fires on every
    /// StateChanged, for either engine - the event itself carries no vmId,
    /// so every currently-known VM's own last-seen state has to be
    /// compared, the same thing MainWindow's own RefreshRunStatesFromExternalEvent
    /// already did before this moved here (Recent Tasks needing to be
    /// "history that lives in Core" - Core's own history, not the WPF layer's).</summary>
    private void DetectUnexpectedStop()
    {
        EnvironmentConfig[] snapshot;
        lock (_configsLock) snapshot = _configs.ToArray();
        foreach (var vm in snapshot)
        {
            var newState = GetState(vm);
            VmState oldState;
            lock (_lastKnownStateLock)
            {
                _lastKnownState.TryGetValue(vm.Id, out oldState); // default VmState.Stopped if never seen - a VM reattached already-Running at startup just records that as its first-known state, no false "it just stopped"
                _lastKnownState[vm.Id] = newState;
            }
            if (oldState == VmState.Stopped || newState != VmState.Stopped) continue;

            // Only act here when nothing is in progress, or when the one
            // thing in progress is Power On itself (a guest that ran to
            // completion inside StartAsync's own await, before it got a
            // chance to record anything at all - see vision/NEXT.md's
            // "Known issue: short-lived VM UX"). Shut Down/Force Stop in
            // progress already record their own single row through their
            // own CompleteTask/RecordInstant once they return - reacting
            // here too would double it, which is exactly why this used to
            // drop the Power On case outright instead of only the other
            // two.
            var inProgress = GetInProgressAction(vm.Id);
            if (inProgress != null && inProgress != "Power On") continue;

            // See _suppressNextDetectedStop's own remarks - Force Stop's
            // own row for THIS exact transition may already have been
            // recorded a moment ago, even though the in-progress check
            // above no longer sees anything in progress (EndAction
            // already ran). Removed, not just read, so it is consumed at
            // most once per Force Stop.
            lock (_busyLock) { if (_suppressNextDetectedStop.Remove(vm.Id)) continue; }

            var (status, name, result) = DescribeStop(vm);
            _history.RecordInstant(name, vm.Name, status, result);
        }
    }

    /// <summary>Names a Running->Stopped transition by what actually
    /// happened, not a single generic "Environment stopped" regardless of
    /// exit code - fed by GetLastExitCode, which the owning engine already
    /// captured by the time StateChanged (and so this) fires.</summary>
    private (string status, string name, string result) DescribeStop(EnvironmentConfig vm)
    {
        var exitCode = GetLastExitCode(vm);
        return exitCode switch
        {
            0 => ("Succeeded", "Ran to completion", $"Exit code {exitCode}"),
            int code => ("Warning", "Exited", $"Exit code {code}"),
            null => ("Succeeded", "Environment stopped", "Process exited."),
        };
    }

    /// <summary>Translates VmProcessManager.QueryGuestStatusAsync's own
    /// "qmp-timeout" sentinel (riscv-emu's GetGuestDetailAsync never
    /// returns it - always null) into the plain "unknown" every other
    /// StatsReceived subscriber already expects, while recording exactly
    /// one Recent Tasks row for the transition into it - a QMP channel
    /// that is hung (QEMU wedged, or simply too slow) stays wedged for
    /// many ~2s polling ticks in a row, and nobody needs 2-second-
    /// interval spam about the one fact "it is still hung." The VM
    /// itself stays fully controllable throughout - Force Stop never
    /// goes through QMP, only the OS process handle - this exists purely
    /// so "QMP went quiet" is something a user can actually see
    /// happened, and when, rather than only ever showing as a live
    /// "unknown" with nothing written down about it.
    ///
    /// Public on this concrete class (not part of IVmService - callers
    /// only ever reach it indirectly, through PollStatsAsync's own
    /// timer) specifically so UHP.SelfTest can exercise the
    /// transition logic directly: there is no practical way to make a
    /// real running QEMU's own QMP channel hang on command to trigger
    /// this through the real timer instead, the way the raw QmpClient-
    /// level timeout test already does against a fake TcpListener.</summary>
    public string? DetectQmpTimeout(EnvironmentConfig vm, string? detail)
    {
        var timedOut = detail == "qmp-timeout";
        bool wasTimedOut;
        lock (_qmpTimedOutLock)
        {
            wasTimedOut = _qmpTimedOutVmIds.Contains(vm.Id);
            if (timedOut) _qmpTimedOutVmIds.Add(vm.Id);
            else _qmpTimedOutVmIds.Remove(vm.Id);
        }
        if (timedOut && !wasTimedOut)
            _history.RecordInstant("QMP timeout", vm.Name, success: false, "QMP did not respond in time - the Environment is still running and controllable (Force Stop).");
        else if (!timedOut && wasTimedOut)
            _history.RecordInstant("QMP timeout", vm.Name, success: true, "QMP is responding again.");
        return timedOut ? "unknown" : detail;
    }

    private void AppendToConsoleBuffer(string vmId, byte[] data)
    {
        // Raw bytes decoded 1:1 (Latin1), not UTF-8 - same choice
        // ConsoleWindow's own OnOutputReceived already makes, for the
        // same reason: an arbitrary byte from the guest must never throw
        // a decoding exception on this path.
        var text = Encoding.Latin1.GetString(data);
        lock (_consoleBuffersLock)
        {
            if (!_consoleBuffers.TryGetValue(vmId, out var sb))
                _consoleBuffers[vmId] = sb = new StringBuilder();
            sb.Append(text);
            if (sb.Length > MaxConsoleBufferChars)
                sb.Remove(0, sb.Length - MaxConsoleBufferChars);
        }
    }

    /// <summary>Everything captured for this VM since its current run
    /// started (or since the app started, if it was already running and
    /// got reattached) - what a newly-opened ConsoleWindow seeds its own
    /// view from, so a boot log that happened before the window existed
    /// is still there to read.</summary>
    public string GetConsoleBuffer(string vmId)
    {
        lock (_consoleBuffersLock)
            return _consoleBuffers.TryGetValue(vmId, out var sb) ? sb.ToString() : "";
    }

    /// <summary>The last few lines of GetConsoleBuffer, for the detail
    /// page's own console preview tile - trailing newline-split, empty
    /// lines included (a blank line in the real console output is still
    /// a real line), never more than <paramref name="lines"/> of them.</summary>
    public string GetConsolePreview(string vmId, int lines = 15)
    {
        var full = GetConsoleBuffer(vmId);
        if (full.Length == 0) return "";
        var parts = full.Split('\n');
        return string.Join('\n', parts.Skip(Math.Max(0, parts.Length - lines)));
    }

    public string GetEngineLogPath(string vmId) => EngineLogService.LogFilePathFor(vmId);

    /// <summary>Up to the last hour of host-CPU% samples for this VM,
    /// oldest first - what the detail page's "Performance" graph plots.
    /// Empty for a VM that has never been polled while running (never
    /// started this session, or not running long enough to have been
    /// polled even once).</summary>
    public IReadOnlyList<CpuSample> GetCpuHistory(string vmId)
    {
        lock (_cpuHistoryLock)
            return _cpuHistory.TryGetValue(vmId, out var buf) ? buf.ToList() : Array.Empty<CpuSample>();
    }

    /// <summary>Claims the one console session a VM may have open at a
    /// time. Returns true only for the first caller - every later call for
    /// the same vmId returns false until <see cref="EndConsoleSession"/>
    /// releases it, so the caller knows to activate whatever is already
    /// showing instead of opening a second one. Atomic (a lock around
    /// HashSet.Add, which itself reports whether the item was new) - safe
    /// even if two callers somehow raced to get here, not just correct in
    /// the single-threaded case a WPF dictionary check-then-assign already
    /// was.</summary>
    public bool TryBeginConsoleSession(string vmId)
    {
        lock (_consoleSessionLock) return _activeConsoleSessions.Add(vmId);
    }

    public void EndConsoleSession(string vmId)
    {
        lock (_consoleSessionLock) _activeConsoleSessions.Remove(vmId);
    }

    /// <summary>Same idea as console sessions, for "an action (Power On/
    /// Shut Down/Force Stop/Delete) is already running for this VM, ignore
    /// another click" - claimed at the start of StartAsync/ShutdownAsync/
    /// ForceStop/Delete and released when each finishes (see those
    /// methods). The UI also disables the corresponding button while this
    /// is true (see RefreshToolbarState), but this is the actual guard - a
    /// disabled button is a UI nicety on top of it, not a substitute for
    /// it.</summary>
    public bool TryBeginAction(string vmId, string actionName)
    {
        lock (_busyLock)
        {
            if (!_busyVmIds.Add(vmId)) return false;
            _inProgressAction[vmId] = actionName;
            return true;
        }
    }

    public void EndAction(string vmId)
    {
        lock (_busyLock)
        {
            _busyVmIds.Remove(vmId);
            _inProgressAction.Remove(vmId);
        }
    }

    public bool IsActionInProgress(string vmId)
    {
        lock (_busyLock) return _busyVmIds.Contains(vmId);
    }

    /// <summary>Which action (if any) TryBeginAction's own actionName was
    /// called with for vmId, right now - null while none is in progress.
    /// See DetectUnexpectedStop's own remarks for why this matters: only
    /// Power On being in progress should ever produce an extra Recent
    /// Tasks row here, not Shut Down/Force Stop.</summary>
    private string? GetInProgressAction(string vmId)
    {
        lock (_busyLock) return _inProgressAction.TryGetValue(vmId, out var name) ? name : null;
    }

    public event Action? StateChanged
    {
        add { foreach (var e in _engines.All) e.StateChanged += value; }
        remove { foreach (var e in _engines.All) e.StateChanged -= value; }
    }

    public event Action<string, byte[]>? OutputReceived
    {
        add { foreach (var e in _engines.All) e.OutputReceived += value; }
        remove { foreach (var e in _engines.All) e.OutputReceived -= value; }
    }

    public event Action<string>? ProcessExited
    {
        add { foreach (var e in _engines.All) e.ProcessExited += value; }
        remove { foreach (var e in _engines.All) e.ProcessExited -= value; }
    }

    public event Action<string, VmStats>? StatsReceived;

    public IReadOnlyList<string> LastQuarantinedFiles => _store.LastQuarantinedFiles;

    public IReadOnlyList<EnvironmentConfig> LoadAll()
    {
        var loaded = _store.LoadAll();
        foreach (var vm in loaded) TryReattach(vm);
        lock (_configsLock) { _configs.Clear(); _configs.AddRange(loaded); }
        // One-time, no-op after the first real run - see
        // DiskRegistryStore.MigrateIfNeeded's own remarks (PR #7
        // feedback: a regression the registry itself introduced,
        // disks already sitting in AppPaths.DisksDir before it existed
        // otherwise simply vanished from the Storage page).
        _diskRegistry.MigrateIfNeeded(loaded.Select(vm => vm.Workload.DiskPath));
        return loaded;
    }

    public void Save(EnvironmentConfig vm)
    {
        _store.Save(vm);
        lock (_configsLock) { if (!_configs.Any(c => c.Id == vm.Id)) _configs.Add(vm); }
    }

    public bool IsReadOnlyNewerSchema(EnvironmentConfig vm) => EnvironmentMigration.IsFromNewerSchema(vm);

    /// <summary>Case-insensitive - two Environments named "Alpine" and
    /// "alpine" would be indistinguishable in every list/tree/title bar
    /// this app has. excludeId lets a rename/edit check against every
    /// *other* Environment's name without tripping over its own.</summary>
    public bool IsNameTaken(string name, string? excludeId = null)
    {
        lock (_configsLock)
            return _configs.Any(c => c.Id != excludeId && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>baseName itself if free, else "baseName 2", "baseName 3", ...
    /// - the first free one, so New Environment's own template buttons can
    /// suggest "Operating system 3" straight away when two already exist,
    /// without the user ever seeing "Operating system 1".</summary>
    public string SuggestEnvironmentName(string baseName)
    {
        if (!IsNameTaken(baseName)) return baseName;
        for (var i = 2; ; i++)
        {
            var candidate = $"{baseName} {i}";
            if (!IsNameTaken(candidate)) return candidate;
        }
    }

    /// <summary>Other Environments' own PortForward rules that collide
    /// with <paramref name="vm"/>'s, by (Protocol, HostAddress,
    /// HostPort) - Save-time WARNING only (another Environment might
    /// never actually run at the same time as this one - see #67's own
    /// agreed design), not a block. See CheckPortForwardsBeforeStart for
    /// the Power-On-time, BLOCKING equivalent (RUNNING Environments only,
    /// plus an actual trial bind).</summary>
    public IReadOnlyList<string> FindPortForwardWarnings(EnvironmentConfig vm)
    {
        var warnings = new List<string>();
        lock (_configsLock)
        {
            foreach (var rule in vm.Platform.PortForwards)
            foreach (var other in _configs)
            {
                if (other.Id == vm.Id) continue;
                if (other.Platform.PortForwards.Any(o => SamePortForwardEndpoint(rule, o)))
                    warnings.Add($"{rule.Protocol.ToUpperInvariant()} {EffectiveHostAddress(rule)}:{rule.HostPort} is also forwarded by \"{other.Name}\" - only a problem if both run at the same time.");
            }
        }
        return warnings;
    }

    /// <summary>Power-On-time, BLOCKING equivalent of FindPortForwardWarnings
    /// above - checked from StartAsync, before the engine's own StartAsync
    /// is ever called. Two checks: this rule's host endpoint already
    /// forwarded by another Environment that is actually RUNNING right now
    /// (not just configured - see FindPortForwardWarnings for that), and an
    /// actual trial bind on the chosen host address/port (something
    /// entirely unrelated to this app - a different program - could hold
    /// it too). Null means clear to proceed; VmProcessManager.StartAsync's
    /// own ValidatePortForwards still runs after this for the purely
    /// structural (range/duplicate) check this one does not repeat.</summary>
    private string? CheckPortForwardsBeforeStart(EnvironmentConfig vm)
    {
        if (vm.Platform.PortForwards.Count == 0) return null;
        lock (_configsLock)
        {
            foreach (var rule in vm.Platform.PortForwards)
            foreach (var other in _configs)
            {
                if (other.Id == vm.Id) continue;
                if (!IsRunning(other)) continue;
                if (other.Platform.PortForwards.Any(o => SamePortForwardEndpoint(rule, o)))
                    return $"{rule.Protocol.ToUpperInvariant()} {EffectiveHostAddress(rule)}:{rule.HostPort} is already forwarded by the running Environment \"{other.Name}\". Stop it first, or change the host port.";
            }
        }
        foreach (var rule in vm.Platform.PortForwards)
        {
            if (TryBindPortForwardHostEndpoint(rule) is { } bindError) return bindError;
        }
        return null;
    }

    private static string EffectiveHostAddress(PortForward rule) => string.IsNullOrWhiteSpace(rule.HostAddress) ? "127.0.0.1" : rule.HostAddress;

    private static bool SamePortForwardEndpoint(PortForward a, PortForward b) =>
        string.Equals(a.Protocol, b.Protocol, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(EffectiveHostAddress(a), EffectiveHostAddress(b), StringComparison.OrdinalIgnoreCase) &&
        a.HostPort == b.HostPort;

    /// <summary>An actual trial bind on the rule's own host address/port -
    /// catches a port held by something that is not a UHP Environment at
    /// all (an unrelated program on this machine), which the running-
    /// Environments check above cannot see. Immediately released either
    /// way; this only ever proves "was free at this instant," same
    /// narrow guarantee GetFreeTcpPort's own port-picking already relies
    /// on elsewhere in this app - VmProcessManager.DescribeHostfwdFailure
    /// is the fallback for the remaining race between this check and
    /// QEMU's own bind.</summary>
    private static string? TryBindPortForwardHostEndpoint(PortForward rule)
    {
        IPAddress address;
        try { address = IPAddress.Parse(EffectiveHostAddress(rule)); }
        catch (FormatException) { return $"\"{rule.HostAddress}\" is not a valid host address."; }

        try
        {
            if (string.Equals(rule.Protocol, "udp", StringComparison.OrdinalIgnoreCase))
            {
                using var udp = new UdpClient(new IPEndPoint(address, rule.HostPort));
            }
            else
            {
                var listener = new TcpListener(address, rule.HostPort);
                listener.Start();
                listener.Stop();
            }
        }
        catch (SocketException)
        {
            return $"Port {rule.HostPort}/{rule.Protocol.ToUpperInvariant()} on {address} is already in use by another program on this machine.";
        }
        return null;
    }

    public void Delete(EnvironmentConfig vm)
    {
        _store.Delete(vm);
        lock (_configsLock) { _configs.RemoveAll(c => c.Id == vm.Id); }
        VmProcessManager.DeleteUefiState(vm.Id);
        LastRunStore.Delete(vm.Id);
    }

    public string ResetUefiVariables(EnvironmentConfig vm) => _qemu.ResetUefiVariables(vm);

    public void DisconnectConsole(EnvironmentConfig vm) => _qemu.DisconnectConsole(vm.Id);

    public Task<bool> QuitViaQmpAsync(EnvironmentConfig vm) => _qemu.QuitViaQmpAsync(vm.Id);

    public EnvironmentConfig CreateDraft(string kind) => _engines.Get(kind).CreateDraft();

    public IReadOnlyList<ConfigField> GetConfigSchema(string engineId) => _engines.Get(engineId).GetConfigSchema();

    public IReadOnlyList<string> ListArchitectures(string engineId, AppSettings settings) => _engines.Get(engineId).ListArchitectures(settings);

    public EngineCapabilities GetCapabilities(string engineId) => _engines.Get(engineId).Capabilities;

    public VmState GetState(EnvironmentConfig vm) => _engines.GetFor(vm).GetVmState(vm.Id);

    public bool IsRunning(EnvironmentConfig vm) => _engines.GetFor(vm).IsRunning(vm.Id);

    public int? GetProcessId(EnvironmentConfig vm) => _engines.GetFor(vm).GetProcessId(vm.Id);

    public VmSnapshot GetSnapshot(EnvironmentConfig vm)
    {
        var engine = _engines.GetFor(vm);
        var usage = engine.GetResourceUsage(vm.Id);
        var uptime = engine.GetUptime(vm.Id);
        return new VmSnapshot(GetState(vm), usage?.cpuPercent ?? 0, usage?.memoryBytes ?? 0, uptime);
    }

    public Task<string?> GetGuestDetailAsync(EnvironmentConfig vm) => _engines.GetFor(vm).GetGuestDetailAsync(vm);

    public VmHardwareDescription GetHardwareDescription(EnvironmentConfig vm) => _engines.GetFor(vm).GetHardwareDescription(vm);

    public async Task<StartResult> StartAsync(EnvironmentConfig vm, AppSettings settings)
    {
        // One action at a time per VM, not just "don't let Power On race
        // itself": Power On/Shut Down/Force Stop/Delete all end up calling
        // into the same per-engine manager's _running dictionary for this
        // vmId, and two of those running concurrently (e.g. Shut Down
        // firing while Start has not finished yet) is exactly the kind of
        // race a double-click (on the same button or a different one)
        // could trigger - see IVmService's own remarks and
        // UHP.SelfTest's dedicated test for this.
        if (!TryBeginAction(vm.Id, "Power On")) return new StartResult(StartOutcome.Failed, "Another action is already in progress for this VM.");
        var taskId = _history.BeginTask("Power On", vm.Name);
        lock (_activeStartTaskIdsLock) _activeStartTaskIds[vm.Id] = taskId;
        try
        {
            // Manual test feedback, 2026-12-31: this check used to run
            // (and return) BEFORE BeginTask, so a port-forward collision
            // block never recorded anything at all - Power On appeared to
            // do nothing whatsoever, no dialog (StartButton_Click shows
            // none for a generic StartAsync failure, relying entirely on
            // Recent Tasks) and no Recent Tasks row either. Moved inside
            // the same try/CompleteTask machinery every other failure
            // path here already uses, so this one is never silent again.
            if (CheckPortForwardsBeforeStart(vm) is { } portForwardBlockError)
            {
                _history.CompleteTask(taskId, false, portForwardBlockError);
                return new StartResult(StartOutcome.Failed, portForwardBlockError);
            }

            // A fresh run's own boot log, not whatever was left over from
            // a previous one hours ago - see GetConsoleBuffer's own
            // remarks on why this buffer is not cleared on exit (the
            // guest's last words stay readable), only here, on the next
            // actual start.
            lock (_consoleBuffersLock) _consoleBuffers.Remove(vm.Id);

            // See _suppressNextDetectedStop's own remarks - a flag left
            // over from a previous run's own Force Stop (one that, for
            // whatever reason, never got consumed by a matching
            // StateChanged) must never suppress THIS run's own eventual
            // stop.
            lock (_busyLock) _suppressNextDetectedStop.Remove(vm.Id);

            // This run's own start time - only ever set for a run this
            // VmService instance itself started, which is exactly what
            // makes a missing entry (a VM reattached already-running)
            // meaningful instead of an oversight. See LastRunInfo's own
            // remarks.
            lock (_runStartedAtLock) _runStartedAt[vm.Id] = DateTime.Now;

            // PollStatsAsync only iterates _configs, not "whatever is
            // running right now" - normally every VM reaches here via
            // LoadAll or Save first (that's how the real app's "New VM"/
            // startup flow always works), but StartAsync should not
            // silently drop stats just because some caller started a VM it
            // never explicitly saved. The same dedup Save already does, so
            // starting an already-known VM twice is still a no-op here.
            lock (_configsLock) { if (!_configs.Any(c => c.Id == vm.Id)) _configs.Add(vm); }
            var result = await _engines.GetFor(vm).StartAsync(vm, settings).ConfigureAwait(false);
            // Success is read from the engine's own structured outcome,
            // not from a second, later IsRunning() check - that used to
            // be stale for a guest that finishes very quickly (see
            // vision/NEXT.md's "Known issue: short-lived VM UX") and
            // could report a "Power On" row as Failed even though the
            // guest ran fine and simply finished before this returned.
            _history.CompleteTask(taskId, result.Outcome != StartOutcome.Failed, result.Message);
            return result;
        }
        finally
        {
            lock (_activeStartTaskIdsLock) _activeStartTaskIds.Remove(vm.Id);
            EndAction(vm.Id);
        }
    }

    public async Task<ShutdownResult> ShutdownAsync(EnvironmentConfig vm, AppSettings settings)
    {
        // No Recent Tasks row for a VM that is already stopped - the
        // corresponding button is normally disabled in that state (see
        // RefreshToolbarState), but ConsoleWindow's own Shut Down/Force
        // Stop buttons do not share that disabled state once a VM it is
        // showing stops out from under it (see ConsoleWindow's own
        // remarks) - without this, the engine's existing "VM is not
        // running." no-op (VmProcessManager.StopGracefullyAsync) still
        // recorded a Recent Tasks row for an action that did nothing.
        // Checked before TryBeginAction/BeginTask, not after, so neither
        // ever happens for this case.
        if (!IsRunning(vm)) return new ShutdownResult("VM is not running.", false);

        if (!TryBeginAction(vm.Id, "Shut Down")) return new ShutdownResult("Another action is already in progress for this VM.", false);
        var taskId = _history.BeginTask("Shut Down", vm.Name);
        try
        {
            var result = await _engines.GetFor(vm).ShutdownAsync(vm, settings).ConfigureAwait(false);
            // TimedOut is the real success/failure signal here (see
            // ShutdownResult's own remarks) - both engines now genuinely
            // wait for the process to exit before returning (#95 fixed
            // QEMU's own leg to match riscv-emu's, which always did this),
            // so this row reflects whether the guest actually powered off,
            // not just whether the request was sent. A guest that exits
            // while "Shut Down" is still in progress here never also gets
            // a DetectUnexpectedStop row for the same stop - see its own
            // remarks (GetInProgressAction's in-progress guard).
            _history.CompleteTask(taskId, !result.TimedOut, result.Message);
            return result;
        }
        finally { EndAction(vm.Id); }
    }

    public string ForceStop(EnvironmentConfig vm)
    {
        // See ShutdownAsync's own remarks - same guard, same reason
        // (a stale ConsoleWindow's Force Stop button is the concrete
        // case this closes, not just a theoretical double-click).
        if (!IsRunning(vm)) return "VM is not running.";

        if (!TryBeginAction(vm.Id, "Force Stop")) return "Another action is already in progress for this VM.";
        try
        {
            var message = _engines.GetFor(vm).ForceStop(vm);
            // No BeginTask/CompleteTask pair - Force Stop is near-instant
            // (Process.Kill, not an awaited guest-side negotiation), so
            // RecordInstant's "started and completed at once" fits better
            // than a Running row that would never actually be visible.
            _history.RecordInstant("Force Stop", vm.Name, !IsRunning(vm), message);
            // See _suppressNextDetectedStop's own remarks - set
            // unconditionally (even if the kill itself somehow failed, or
            // the process was already not running) rather than only on a
            // confirmed success: the worst case of setting it needlessly
            // is a real, later, unrelated stop for this same vmId getting
            // its own row silently dropped, but that can only happen if
            // this same VM is restarted AND stops again before this flag
            // is ever consumed - and StartAsync clears it on every new
            // run anyway, closing that window.
            lock (_busyLock) _suppressNextDetectedStop.Add(vm.Id);
            return message;
        }
        finally { EndAction(vm.Id); }
    }

    /// <summary>See IEngine.GetLastExitCode's own remarks.</summary>
    public int? GetLastExitCode(EnvironmentConfig vm) => _engines.GetFor(vm).GetLastExitCode(vm.Id);

    /// <summary>See LastRunInfo's own remarks. Null if vm has never run at
    /// all (while this app's own last-run folder has existed).</summary>
    public Models.LastRunInfo? GetLastRunInfo(EnvironmentConfig vm) => LastRunStore.Load(vm.Id);

    public IReadOnlyList<Models.TaskRecord> GetRecentTasks(int count = 200) => _history.GetRecent(count);

    public void RecordTask(string name, string target, bool success, string result) =>
        _history.RecordInstant(name, target, success, result);

    public event Action? TasksChanged
    {
        add => _history.Changed += value;
        remove => _history.Changed -= value;
    }

    // A VM ID belongs to exactly one registered engine's own _running
    // dictionary; every other engine just finds nothing for that ID and
    // no-ops (see VmProcessManager/RiscvEmuProcessManager.SendInput).
    // Forwarding to every registered engine unconditionally is correct,
    // not a shortcut - it avoids this service needing its own vmId-to-
    // engine lookup table that would only ever duplicate what each
    // engine's own _running dictionary already is.
    public void SendInput(string vmId, byte[] data)
    {
        foreach (var engine in _engines.All) engine.SendInput(vmId, data);
    }

    public (ConsoleAvailability kind, string? detail) GetConsoleAvailability(EnvironmentConfig vm)
    {
        var result = _engines.GetFor(vm).GetConsoleAvailability(vm);
        // Upgraded here, not in either engine - IEngine stays decoupled
        // from LastRunStore/VmService. A Stopped VM with a saved last run
        // is not "nothing to show" (NotRunning) any more; the Console tab
        // can show that run's output read-only instead of a dead end.
        if (result.kind == ConsoleAvailability.NotRunning && GetLastRunInfo(vm) != null)
            return (ConsoleAvailability.StoppedWithLastRun, result.detail);
        return result;
    }

    public string? GetGdbEndpoint(EnvironmentConfig vm) => _engines.GetFor(vm).GetGdbEndpoint(vm.Id);

    public bool IsWaitingForDebugger(EnvironmentConfig vm) => _engines.GetFor(vm).IsWaitingForDebugger(vm.Id);

    public string? GetGdbStatusText(EnvironmentConfig vm) => _engines.GetFor(vm).GetGdbStatusText(vm.Id);

    public bool TryReattach(EnvironmentConfig vm)
    {
        var engine = _engines.GetFor(vm);
        if (!engine.TryReattach(vm)) return false;
        // fix/browse-filters-and-last-run-start-time: a reattached VM's
        // own eventual "Last run" row used to show "unknown start" even
        // though the real start time is not actually unknowable here - the
        // OS itself already knows it (Process.StartTime, exposed via
        // GetUptime: DateTime.Now - uptime == StartTime at the moment of
        // this call). Backfilled only when this instance has no entry of
        // its own yet (the normal case for a reattach - see
        // _runStartedAt's own remarks for why a VM this instance actually
        // started through StartAsync is never missing one to begin with).
        lock (_runStartedAtLock)
        {
            if (!_runStartedAt.ContainsKey(vm.Id) && engine.GetUptime(vm.Id) is { } uptime)
                _runStartedAt[vm.Id] = DateTime.Now - uptime;
        }
        return true;
    }

    public Task WaitForReattachConsoleAsync(EnvironmentConfig vm, TimeSpan timeout) =>
        _engines.GetFor(vm).WaitForReattachConsoleAsync(vm.Id, timeout);

    private async Task PollStatsAsync()
    {
        if (Interlocked.Exchange(ref _polling, 1) == 1) return; // previous tick still running (e.g. a slow QMP round trip) - skip rather than overlap
        try
        {
            EnvironmentConfig[] snapshot;
            lock (_configsLock) snapshot = _configs.ToArray();

            foreach (var vm in snapshot)
            {
                if (!IsRunning(vm)) continue;

                var snap = GetSnapshot(vm);
                var detail = DetectQmpTimeout(vm, await GetGuestDetailAsync(vm).ConfigureAwait(false));
                (ulong, double)? riscv;
                lock (_latestRiscvStats) riscv = _latestRiscvStats.TryGetValue(vm.Id, out var r) ? r : null;

                lock (_cpuHistoryLock)
                {
                    if (!_cpuHistory.TryGetValue(vm.Id, out var buf))
                        _cpuHistory[vm.Id] = buf = new RingBuffer<CpuSample>(CpuHistoryCapacity);
                    buf.Add(new CpuSample(DateTime.UtcNow, snap.CpuPercent));
                }

                StatsReceived?.Invoke(vm.Id, new VmStats(
                    snap.State, snap.CpuPercent, snap.MemoryBytes, snap.Uptime, detail,
                    riscv?.Item1, riscv?.Item2, IsWaitingForDebugger(vm)));
            }
        }
        finally
        {
            Interlocked.Exchange(ref _polling, 0);
        }
    }

    // --- Phase 6: Host/Storage/Networking/Engines pages - see IVmService's
    // own remarks on each. ---

    private static string FormatBytes(long bytes) => $"{bytes / (1024.0 * 1024 * 1024):0.#} GB";

    private static string FormatFreeDiskSpace()
    {
        try
        {
            AppPaths.EnsureDirectories();
            var root = Path.GetPathRoot(AppPaths.AppDataDir);
            if (string.IsNullOrEmpty(root)) return "unknown";
            var drive = new DriveInfo(root);
            // DriveInfo.Name is "C:\" - the drive letter this free-space
            // figure is actually about (PR #7 feedback), not just a bare
            // number with no indication of which disk it is.
            return $"{FormatBytes(drive.AvailableFreeSpace)} free on {drive.Name}";
        }
        catch (Exception)
        {
            // A removable/mapped drive that disappeared, or a path
            // DriveInfo otherwise cannot resolve - "unknown" is honest;
            // this is not worth failing the whole Host page over.
            return "unknown";
        }
    }

    private static string NormalizePath(string path)
    {
        try { return Path.GetFullPath(path); } catch (Exception) { return path; }
    }

    /// <summary>The real CPU model name (e.g. "AMD Ryzen 9 5900X 12-Core
    /// Processor"), from the same registry value Windows' own System
    /// Information/Task Manager read it from - PROCESSOR_IDENTIFIER (the
    /// env var this used before PR #7 feedback) only ever gives the
    /// family/model/stepping numbers, not this friendlier name.</summary>
    private static string GetCpuDescription()
    {
        // This app only ever runs on Windows (RuntimeIdentifier win-x64,
        // choco-installed Windows-only tools, WHPX) - CA1416 flags
        // Registry.GetValue as "Windows-only" because this project's own
        // TargetFramework is plain net8.0, not because there is any real
        // cross-platform risk here to fix.
#pragma warning disable CA1416
        var name = Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) as string;
#pragma warning restore CA1416
        return $"{(string.IsNullOrWhiteSpace(name) ? "Unknown CPU" : name.Trim())}, {Environment.ProcessorCount} logical processors";
    }

    /// <summary>"Windows 11 Pro (build 26300)" - edition from the
    /// registry's own ProductName (e.g. "Windows 10 Pro"), but the
    /// "Windows 10"/"Windows 11" part recomputed from the real build
    /// number instead of trusted from that same string: an in-place
    /// upgrade past build 22000 (where Windows 11 actually starts) can
    /// leave ProductName still saying "Windows 10" even though the
    /// running OS already is Windows 11 in every way that matters here.</summary>
    private static string GetOsDescription()
    {
        var build = Environment.OSVersion.Version.Build;
        var windowsName = build >= 22000 ? "Windows 11" : "Windows 10";
#pragma warning disable CA1416 // this app only ever runs on Windows - see GetCpuDescription's own remarks
        var productName = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "ProductName", null) as string ?? "";
#pragma warning restore CA1416
        var edition = Regex.Replace(productName, @"^Windows (10|11)\s*", "").Trim();
        return edition.Length > 0 ? $"{windowsName} {edition} (build {build})" : $"{windowsName} (build {build})";
    }

    public HostInfo GetHostInfo()
    {
        EnvironmentConfig[] snapshot;
        lock (_configsLock) snapshot = _configs.ToArray();

        var runningSnapshots = snapshot.Where(IsRunning).Select(GetSnapshot).ToList();

        return new HostInfo(
            GetOsDescription(),
            GetCpuDescription(),
            // GC.GetGCMemoryInfo().TotalAvailableMemoryBytes is total
            // installed physical RAM on a real machine (the standard
            // .NET technique for this since no direct cross-platform
            // "total RAM" API exists) - not this process's own usage.
            FormatBytes(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes),
            FormatFreeDiskSpace(),
            WhpxStatus.IsEnabled(),
            runningSnapshots.Count,
            snapshot.Length,
            runningSnapshots.Sum(s => s.CpuPercent),
            runningSnapshots.Sum(s => s.MemoryBytes));
    }

    public async Task<IReadOnlyList<EngineStatusInfo>> GetEngineStatusesAsync(AppSettings settings)
    {
        EnvironmentConfig[] snapshot;
        lock (_configsLock) snapshot = _configs.ToArray();

        var result = new List<EngineStatusInfo>();
        foreach (var engine in _engines.All)
        {
            var info = await engine.GetInstallStatusAsync(settings).ConfigureAwait(false);
            var count = snapshot.Count(c => c.EngineId == engine.Id);
            result.Add(info with { EnvironmentCount = count });
        }
        return result;
    }

    public async Task<IReadOnlyList<DiskInfo>> GetDiskInventoryAsync(AppSettings settings)
    {
        EnvironmentConfig[] snapshot;
        lock (_configsLock) snapshot = _configs.ToArray();

        // Every Environment's own disk, grouped by normalized path so two
        // Environments that happen to point at the exact same file both
        // show up under one DiskInfo's own UsedByEnvironmentNames, not as
        // two separate rows for what is actually one file on disk.
        var usedBy = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var rawPathByNormalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Track(string rawPath, string? environmentName)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return;
            var normalized = NormalizePath(rawPath);
            if (!usedBy.TryGetValue(normalized, out var names)) usedBy[normalized] = names = new List<string>();
            if (environmentName != null) names.Add(environmentName);
            rawPathByNormalized[normalized] = rawPath;
        }
        foreach (var vm in snapshot) Track(vm.Workload.DiskPath, vm.Name);

        // Every disk ever created via "Create disk" or added via "Add
        // existing disk" (_diskRegistry), regardless of where it
        // actually lives - not a scan of AppPaths.DisksDir, which could
        // never see a disk saved somewhere else and so silently lost
        // track of it (no longer "removable from the list" at all) the
        // moment its owning Environment was deleted. Stays visible here
        // whether or not any Environment currently references it.
        foreach (var path in _diskRegistry.LoadAll()) Track(path, null);

        var result = new List<DiskInfo>();
        foreach (var (normalized, rawPath) in rawPathByNormalized)
        {
            var exists = File.Exists(rawPath);
            string? format = null;
            long? virtualSize = null;
            if (exists && QemuLocator.LooksLikeQemuDir(settings.QemuDir))
                (format, virtualSize) = await DiskImageService.GetInfoAsync(settings.QemuDir, rawPath).ConfigureAwait(false);

            // Size on disk is always the real file size (PR #7 feedback),
            // not qemu-img info's own "actual-size" - qemu-img is needed
            // for Format/VirtualSizeBytes (this app does not parse qcow2
            // itself), but "how many bytes does this file actually take"
            // has one correct answer regardless of whether QEMU happens
            // to be installed right now, and FileInfo.Length is always
            // that answer directly, for any format.
            long? actualSize = exists ? new FileInfo(rawPath).Length : null;

            result.Add(new DiskInfo(rawPath, exists, format, virtualSize, actualSize, usedBy[normalized]));
        }
        return result.OrderBy(d => d.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // Both engines' NAT network is 10.0.2.0/24 - but with a different
    // degree of certainty each (PR #7 feedback): riscv-emu's net.c
    // hardcodes exactly these two addresses with no way to configure
    // anything else, so they are simply fact for it. QEMU's own user-mode
    // NAT only *defaults* to this network - it is QEMU's own long-
    // standing built-in default, but a real QEMU command line could
    // still override it (e.g. via Workload.ExtraArgs, which this app's
    // UI never inspects for that), so "(default)" is appended there
    // rather than stating it as a fact this app actually verified.
    private const string NatGuestAddress = "10.0.2.15";
    private const string NatGatewayAddress = "10.0.2.2";

    public IReadOnlyList<NetworkInfo> GetNetworkInventory()
    {
        EnvironmentConfig[] snapshot;
        lock (_configsLock) snapshot = _configs.ToArray();

        return snapshot.Select(vm =>
        {
            // Platform.NetworkMode's own convention (see its remarks):
            // "user" means NAT for either engine; anything else means no
            // NIC at all, including for riscv-emu, which has no other
            // backend choice of its own.
            var isNat = string.Equals(vm.Platform.NetworkMode, "user", StringComparison.OrdinalIgnoreCase);
            var isQemu = vm.EngineId == "Qemu";
            var suffix = isNat && isQemu ? " (default)" : "";
            // v1.0 roadmap item 3 (#67): only ever populated for a QEMU
            // Environment actually under NAT - riscv-emu has no hostfwd
            // equivalent at all (see PortForward's own remarks), and
            // Mode == "none" has no NAT backend for a rule to attach to
            // even if Platform.PortForwards somehow still held one
            // (leftover from switching NetworkMode off without clearing
            // it - see VmProcessManager.BuildArguments, which already
            // ignores PortForwards the same way whenever NetworkMode
            // isn't "user").
            var portForwards = isNat && isQemu
                ? vm.Platform.PortForwards.Select(VmProcessManager.DescribePortForwardVerbose).ToList()
                : new List<string>();
            return new NetworkInfo(
                vm.Name,
                _engines.GetFor(vm).DisplayName,
                isNat ? "NAT" : "none",
                isNat ? NatGuestAddress + suffix : null,
                isNat ? NatGatewayAddress + suffix : null,
                portForwards);
        }).ToList();
    }

    /// <summary>Every Environment (by Name) whose Workload.DiskPath is
    /// this exact file - empty if none. Deliberately "used at all", not
    /// "used by a *running* one" - a disk attached to a stopped
    /// Environment could be started at any moment. Used both by
    /// RemoveDiskFromListAsync's own guard and by CreateDiskWindow's own
    /// "can this existing file ever be overwritten" check.</summary>
    public IReadOnlyList<string> GetEnvironmentsUsingDisk(string path)
    {
        var normalized = NormalizePath(path);
        EnvironmentConfig[] snap;
        lock (_configsLock) snap = _configs.ToArray();
        return snap.Where(c => string.Equals(NormalizePath(c.Workload.DiskPath ?? ""), normalized, StringComparison.OrdinalIgnoreCase))
                    .Select(c => c.Name).ToList();
    }

    /// <summary>Un-registers path from the disk registry - it never
    /// touches the actual file (PR #7 feedback: an earlier version of
    /// this deleted it, which is a far more dangerous default than this
    /// page actually needs - "Open folder" is there for anyone who
    /// genuinely wants to delete the file themselves). Synchronous under
    /// the hood (plain JSON read/write, no engine or qemu-img call
    /// involved) - Task-returning only because IVmService.
    /// RemoveDiskFromListAsync is, matching every other potentially-slow
    /// action callers already await.</summary>
    public Task<string> RemoveDiskFromListAsync(string path)
    {
        string? Blocked()
        {
            var usedBy = GetEnvironmentsUsingDisk(path);
            return usedBy.Count > 0 ? $"Cannot remove: still used by {string.Join(", ", usedBy)}." : null;
        }

        var blocked = Blocked();
        if (blocked != null) return Task.FromResult(blocked);

        // Re-checked immediately before the actual removal, not only
        // once up front - closes the window for a real race against
        // another Save/StartAsync that attaches this exact disk to some
        // Environment in between the caller's own "is this safe to
        // offer" read (GetDiskInventoryAsync, well before whatever the
        // UI shows) and this call actually running.
        blocked = Blocked();
        if (blocked != null) return Task.FromResult(blocked);

        _diskRegistry.Remove(path);
        var message = $"Removed {path} from the list (file left untouched).";
        RecordTask("Remove Disk", path, true, message);
        return Task.FromResult(message);
    }

    /// <summary>Registers path in the disk registry - "Add existing
    /// disk" (Storage page) calls this directly for a disk the user
    /// already has; CreateDiskWindow also calls it right after a
    /// successful create, so "every disk created via Create disk is
    /// recorded regardless of location" holds without Create disk and
    /// Add existing disk needing two different code paths to get there.
    /// Refuses (returns a message, registers nothing) for a path that
    /// does not actually exist - there is nothing real to track yet.</summary>
    public Task<string> RegisterDiskAsync(string path)
    {
        if (!File.Exists(path))
        {
            var missing = $"{path} does not exist.";
            RecordTask("Add Disk", path, false, missing);
            return Task.FromResult(missing);
        }
        _diskRegistry.Add(path);
        var message = $"Added {path} to the disk list.";
        RecordTask("Add Disk", path, true, message);
        return Task.FromResult(message);
    }

    public Task<IReadOnlyList<DiskSnapshotInfo>> ListSnapshotsAsync(EnvironmentConfig vm, AppSettings settings) =>
        _snapshots.ListSnapshotsAsync(vm, settings);

    public async Task<SnapshotOperationResult> CreateSnapshotAsync(EnvironmentConfig vm, AppSettings settings, string name)
    {
        var result = await _snapshots.CreateSnapshotAsync(vm, settings, name).ConfigureAwait(false);
        RecordTask("Create Snapshot", $"{vm.Name}: {name}", result.Success, result.Message);
        return result;
    }

    public async Task<SnapshotOperationResult> RestoreSnapshotAsync(EnvironmentConfig vm, AppSettings settings, string name)
    {
        var result = await _snapshots.RestoreSnapshotAsync(vm, settings, name).ConfigureAwait(false);
        RecordTask("Restore Snapshot", $"{vm.Name}: {name}", result.Success, result.Message);
        return result;
    }

    public async Task<SnapshotOperationResult> DeleteSnapshotAsync(EnvironmentConfig vm, AppSettings settings, string name)
    {
        var result = await _snapshots.DeleteSnapshotAsync(vm, settings, name).ConfigureAwait(false);
        RecordTask("Delete Snapshot", $"{vm.Name}: {name}", result.Success, result.Message);
        return result;
    }

    public void Dispose()
    {
        _statsTimer.Dispose();
        RecycleBin.OnFallback -= OnRecycleBinFallback;
    }
}
