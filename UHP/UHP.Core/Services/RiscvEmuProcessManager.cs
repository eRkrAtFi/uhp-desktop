using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using UHP.Core.Models;

namespace UHP.Core.Services;

public enum RiscvEmuRunState { Stopped, Running, Stopping }

/// <summary>One "riscv-emu: stats insns=... secs=... mips=... pc=..." sample
/// - see src/main.c's periodic report. Pc is kept as the raw hex text (a
/// 64-bit guest address has no other use here than display).</summary>
public readonly record struct RiscvEmuStats(ulong Instructions, double Seconds, double Mips, string Pc);

/// <summary>One riscv-emu.exe this process has launched.</summary>
public class RunningRiscvEmu
{
    public required Process Process { get; init; }
    public RiscvEmuRunState State { get; set; } = RiscvEmuRunState.Running;

    /// <summary>False only for a VM TryReattach picked back up by PID -
    /// see ConsoleAvailability.NoLiveConsole's own remarks for why a
    /// reattached process has no live stdio to read/write. True for every
    /// VM this engine instance actually started itself via Start.</summary>
    public bool HasLiveConsole { get; init; } = true;

    /// <summary>Set when this Environment was started with
    /// Debug.GdbEnabled - the actual resolved port (see
    /// VmProcessManager.RunningVm.GdbPort's own identical remarks).</summary>
    public int? GdbPort { get; init; }

    /// <summary>Previous CPU-time sample - see RiscvEmuProcessManager.GetResourceUsage.</summary>
    public TimeSpan LastCpuTime { get; set; }
    public DateTime LastSampleTime { get; set; } = DateTime.UtcNow;

    /// <summary>Serializes SendInput's own writes to this VM's stdin - see
    /// SendInput's own remarks for why this exists. Guarded by
    /// WriteChainLock, not accessed directly.</summary>
    public Task WriteChain = Task.CompletedTask;
    public readonly object WriteChainLock = new();

    /// <summary>The fire-and-forget PumpAsync/ReadStderrAsync loops reading
    /// this process's own stdout/stderr, if started - OnProcessExited
    /// awaits both (bounded) before firing StateChanged/ProcessExited, so
    /// a guest's own final console bytes (already sitting in the OS pipe
    /// buffer the instant the process exits) get read and dispatched
    /// through OutputReceived first - same reasoning as
    /// VmProcessManager.RunningVm.ConsolePumpTask's own remarks.</summary>
    public Task? StdoutPumpTask { get; set; }
    public Task? StderrPumpTask { get; set; }
}

/// <summary>
/// Turns an <see cref="EnvironmentConfig"/> with EngineId "RiscvEmu" into a
/// riscv-emu.exe process. Unlike real QEMU there is no QMP control channel
/// and no guest ACPI power button to ask for a graceful shutdown - the
/// guest's own console is the only channel, so a graceful stop here means
/// typing Workload.ShutdownCommand at it and waiting for the guest to act
/// on it (see ShutdownGracefullyAsync). ForceStop remains the only
/// *immediate* way to stop one, for when a graceful wait is not what is
/// wanted or has already timed out.
/// </summary>
public class RiscvEmuProcessManager : IEngine
{
    private readonly Dictionary<string, RunningRiscvEmu> _running = new();

    /// <summary>See VmProcessManager's own identical field for why this
    /// exists.</summary>
    private readonly Dictionary<string, int> _lastExitCode = new();

    public event Action? StateChanged;

    // --- IEngine (vision/VISION.md roadmap item 1) - additive, same
    // reasoning as VmProcessManager's own identical section: nothing
    // already public above changes signature or behavior. ---

    public string Id => "RiscvEmu";
    public string DisplayName => "riscv-emu";

    public EngineCapabilities Capabilities { get; } = new(
        SupportsMultipleDisplayModes: false,
        SupportsDisk: true,
        SupportsCdrom: false,
        SupportsKernelBoot: true,
        SupportsMachineType: false,
        SupportsFirmware: false,
        SupportsNetwork: true,
        SupportsSmp: false,
        SupportsGuestDetail: false,
        SupportsSpeedMetric: true,
        SupportsBareMetalElf: true,
        SupportsUefi: false);

    public bool CanHandle(EnvironmentConfig env) => env.EngineId == Id;

    /// <summary>Platform.MemoryMB's class default (2048) is sized for
    /// QEMU; riscv-emu gets its own, smaller sensible default here
    /// instead of silently inheriting that one.</summary>
    public EnvironmentConfig CreateDraft() => new() { EngineId = Id, Platform = new Platform { MemoryMB = 512 } };

    public IReadOnlyList<string> ListArchitectures(AppSettings settings) => new[] { "riscv64" };

    /// <summary>EnvironmentCount is always 0 here - VmService fills that
    /// in itself afterward (see IEngine.GetInstallStatusAsync's own
    /// remarks).</summary>
    public async Task<EngineStatusInfo> GetInstallStatusAsync(AppSettings settings)
    {
        var archs = ListArchitectures(settings);
        if (!RiscvEmuLocator.LooksLikeRiscvEmuDir(settings.RiscvEmuDir))
            return new EngineStatusInfo(Id, DisplayName, settings.RiscvEmuDir, EngineStatus.NotFound, null, archs, 0);

        var version = await RiscvEmuLocator.GetVersionAsync(settings.RiscvEmuDir);
        var status = version == null ? EngineStatus.Error : EngineStatus.Found;
        return new EngineStatusInfo(Id, DisplayName, settings.RiscvEmuDir, status, version, archs, 0);
    }

    private static bool IsLinuxKernel(EnvironmentConfig e) => e.Workload.Kind == WorkloadKind.LinuxKernel;
    private static bool IsBareMetalElf(EnvironmentConfig e) => e.Workload.Kind == WorkloadKind.BareMetalElf;

    public IReadOnlyList<ConfigField> GetConfigSchema() => new List<ConfigField>
    {
        new() { Key = "Workload.ElfPath", Label = "Bare-metal ELF", Type = FieldType.FilePath, Group = "Workload",
            Get = e => e.Workload.ElfPath, Set = (e, v) => e.Workload.ElfPath = (string)v!,
            FileFilter = "ELF files (*.elf)|*.elf|All files (*.*)|*.*",
            Hint = "Runs this ELF directly (--elf), no kernel/firmware at all.",
            VisibleWhen = IsBareMetalElf, RequiredWhen = IsBareMetalElf },
        new() { Key = "Workload.KernelPath", Label = "Kernel Image", Type = FieldType.FilePath, Group = "Workload",
            Get = e => e.Workload.KernelPath, Set = (e, v) => e.Workload.KernelPath = (string)v!,
            FileFilter = "Linux Image (Image;*.img;*.elf)|Image;*.img;*.elf|All files (*.*)|*.*",
            VisibleWhen = IsLinuxKernel, RequiredWhen = IsLinuxKernel },
        new() { Key = "Workload.InitrdPath", Label = "Initramfs", Type = FieldType.FilePath, Group = "Workload",
            Get = e => e.Workload.InitrdPath, Set = (e, v) => e.Workload.InitrdPath = (string)v!,
            FileFilter = "Initramfs (*.cpio.gz;*.cpio;*.img)|*.cpio.gz;*.cpio;*.img|All files (*.*)|*.*",
            VisibleWhen = IsLinuxKernel },
        new() { Key = "Workload.DiskPath", Label = "Disk image", Type = FieldType.FilePath, Group = "Workload",
            Get = e => e.Workload.DiskPath, Set = (e, v) => e.Workload.DiskPath = (string)v!,
            FileFilter = "Disk image (*.img;*.raw)|*.img;*.raw|All files (*.*)|*.*",
            // riscv-emu's own virtio-blk backend (src/main.c's --disk)
            // only ever reads a disk as flat raw bytes - no container
            // format of its own at all - so a qcow2 file here would not
            // fail cleanly, it would just read back as corrupt garbage
            // (qcow2's own header/metadata misinterpreted as guest
            // filesystem data). DiskImageService.LooksLikeQcow2's own
            // extension check mirrors VmProcessManager's own GuessFormat
            // (PR #7 feedback).
            Validate = v => !string.IsNullOrWhiteSpace((string?)v) && DiskImageService.LooksLikeQcow2((string)v!)
                ? "riscv-emu only supports raw disk images, not qcow2 - create one as raw (Storage page) or point this at an existing raw image."
                : null },
        new() { Key = "Platform.MemoryMB", Label = "Memory (MB)", Type = FieldType.Int, Group = "Platform",
            Get = e => e.Platform.MemoryMB, Set = (e, v) => e.Platform.MemoryMB = (int)v!, Required = true,
            Validate = v => (int)v! > 0 ? null : "Memory must be a positive number of MB." },
        new() { Key = "Platform.NetworkMode", Label = "Network", Type = FieldType.Bool, Group = "Platform",
            Get = e => e.Platform.NetworkMode == "user", Set = (e, v) => e.Platform.NetworkMode = (bool)v! ? "user" : "none",
            Hint = "Attach virtio-net (NATed through this host)." },
        new() { Key = "Workload.KernelCmdline", Label = "Kernel command line", Type = FieldType.Text, Group = "Workload",
            Get = e => e.Workload.KernelCmdline, Set = (e, v) => e.Workload.KernelCmdline = (string)v!,
            Hint = "Appended to the kernel command line (console=ttyS0 earlycon=sbi is always set).",
            VisibleWhen = IsLinuxKernel },
        new() { Key = "Workload.ShutdownCommand", Label = "Shutdown command", Type = FieldType.Text, Group = "Workload",
            Get = e => e.Workload.ShutdownCommand, Set = (e, v) => e.Workload.ShutdownCommand = (string)v!, Required = true,
            Hint = "Typed into the guest console when Shutdown is requested. Default (\"poweroff\") is verified against this project's own bundled Buildroot image - a guest with a different init system may need something else.",
            VisibleWhen = IsLinuxKernel },
        new() { Key = "Debug.EnterSends", Label = "Enter sends", Type = FieldType.Choice, Group = "Debug",
            Get = e => e.Debug.EnterSends, Set = (e, v) => e.Debug.EnterSends = (string)v!,
            Choices = new[] { "CR", "LF", "CRLF" },
            Hint = "Change this only if Enter in the console does not submit a line - most guests need no change." },
        new() { Key = "Debug.ConvertLfToCrlf", Label = "Treat LF as CRLF", Type = FieldType.Bool, Group = "Debug",
            Get = e => e.Debug.ConvertLfToCrlf, Set = (e, v) => e.Debug.ConvertLfToCrlf = (bool)v!,
            Hint = "Turn this on if the guest's own console output staircases (each line starting further right than the last) - its UART has no real line discipline and only ever sends a bare line feed, never a carriage return." },
        new() { Key = "Debug.GdbEnabled", Label = "GDB stub", Type = FieldType.Bool, Group = "Debug",
            Get = e => e.Debug.GdbEnabled, Set = (e, v) => e.Debug.GdbEnabled = (bool)v!,
            Hint = "Serve a GDB Remote Serial Protocol stub on 127.0.0.1 (loopback only, --gdb) - attach with lldb/gdb's own 'gdb-remote'/'target remote'." },
        new() { Key = "Debug.GdbPort", Label = "GDB port", Type = FieldType.Int, Group = "Debug",
            Get = e => e.Debug.GdbPort, Set = (e, v) => e.Debug.GdbPort = (int)v!,
            Hint = "0 picks any free port automatically - only set a specific one if something else needs to know it in advance." },
        new() { Key = "Debug.GdbWaitForDebugger", Label = "Wait for debugger", Type = FieldType.Bool, Group = "Debug",
            Get = e => e.Debug.GdbWaitForDebugger, Set = (e, v) => e.Debug.GdbWaitForDebugger = (bool)v!,
            Hint = "Stop before the first instruction (--gdb-wait) instead of running immediately once a debugger attaches - recommended for a short program, so a breakpoint can be set before it has already finished." },
    };

    public VmState GetVmState(string vmId) => GetState(vmId) switch
    {
        RiscvEmuRunState.Running => VmState.Running,
        RiscvEmuRunState.Stopping => VmState.Stopping,
        _ => VmState.Stopped,
    };

    public Task<StartResult> StartAsync(EnvironmentConfig vm, AppSettings settings)
    {
        // No comparable multi-second wait exists here (unlike QEMU's own
        // QMP/console/chardev retry loops) - fired once, immediately, only
        // so Recent Tasks' "Power On" row shows something other than the
        // generic "Running..." placeholder for the brief moment this takes.
        StartProgress?.Invoke(vm.Id, "Starting...");
        return Task.FromResult(Start(vm, settings.RiscvEmuDir));
    }

    public Task<ShutdownResult> ShutdownAsync(EnvironmentConfig vm, AppSettings settings) =>
        ShutdownGracefullyAsync(vm, TimeSpan.FromSeconds(Math.Max(1, settings.RiscvShutdownTimeoutSeconds)));

    /// <summary>No QMP-equivalent control channel exists for this engine -
    /// always null, regardless of run state.</summary>
    public Task<string?> GetGuestDetailAsync(EnvironmentConfig vm) => Task.FromResult<string?>(null);

    /// <summary>Stream while running and this engine instance actually
    /// started the process itself; NoLiveConsole while running but only
    /// ever reattached to it by PID (see RunningRiscvEmu.HasLiveConsole's
    /// own remarks) - riscv-emu's guest UART is the only display this
    /// engine has ever had, but a reattached process has no live stdio to
    /// show it over.</summary>
    public (ConsoleAvailability kind, string? detail) GetConsoleAvailability(EnvironmentConfig vm)
    {
        if (!IsRunning(vm.Id)) return (ConsoleAvailability.NotRunning, null);
        return _running.TryGetValue(vm.Id, out var running) && !running.HasLiveConsole
            ? (ConsoleAvailability.NoLiveConsole, "Live console is not available after reconnecting to a riscv-emu environment. Output and input resume on the next Power On.")
            : (ConsoleAvailability.Stream, null);
    }

    public VmHardwareDescription GetHardwareDescription(EnvironmentConfig vm)
    {
        var disk = string.IsNullOrWhiteSpace(vm.Workload.DiskPath) ? "None" : $"{vm.Workload.DiskPath} (virtio-blk)";
        var network = vm.Platform.NetworkMode == "user" ? "virtio-net (user-mode NAT)" : "None";
        return new VmHardwareDescription(
            EngineDisplayName: DisplayName,
            Architecture: "riscv64",
            CpuDescription: "1 hart (fixed - no SMP yet)",
            MemoryDescription: $"{vm.Platform.MemoryMB} MB",
            DiskDescription: disk,
            NetworkDescription: network,
            ConsoleDescription: "Serial (UART)",
            AcceleratorDescription: "Interpreter (this project's own CPU emulation)",
            SupportsGuestDetail: false,
            SupportsSpeedMetric: true);
    }

    /// <summary>Raised on this manager's own thread-pool read loop, not the
    /// UI thread - subscribers must marshal back via Dispatcher themselves.
    /// Guest UART bytes (riscv-emu.exe's stdout) plus riscv-emu's own
    /// genuine diagnostics from stderr (a failed --kernel/--disk path, an
    /// unimplemented instruction, ...) - see ReadStderrAsync for exactly
    /// what does and does not get forwarded from stderr. The routine
    /// per-200k-instruction progress/stats noise never reaches here, so
    /// this stays close to "what a person watching the VM needs to see,"
    /// not a raw stderr tee.</summary>
    public event Action<string, byte[]>? OutputReceived;
    /// <summary>Periodic instruction-count/MIPS samples, parsed from
    /// riscv-emu.exe's own "riscv-emu: stats ..." stderr lines (see
    /// src/main.c) - the separate, machine-readable channel a stats tile
    /// reads instead of screen-scraping the console.</summary>
    public event Action<string, RiscvEmuStats>? StatsReceived;
    public event Action<string>? ProcessExited;
    public event Action<string>? BeforeStopped;
    public event Action<string, string>? StartProgress;

    public RiscvEmuRunState GetState(string vmId) =>
        _running.TryGetValue(vmId, out var r) ? r.State : RiscvEmuRunState.Stopped;

    /// <summary>True for Running AND Stopping - the process is genuinely
    /// still alive during a graceful-shutdown wait (see
    /// ShutdownGracefullyAsync), same convention VmProcessManager's own
    /// IsRunning already uses for VmRunState.Stopping.</summary>
    public bool IsRunning(string vmId) => GetState(vmId) is RiscvEmuRunState.Running or RiscvEmuRunState.Stopping;

    public StartResult Start(EnvironmentConfig vm, string riscvEmuDir)
    {
        if (IsRunning(vm.Id)) return new StartResult(StartOutcome.Started, "Already running.");

        // Debug.GdbPort == 0 means "pick any free port", same convention
        // VmProcessManager's own vncPort/gdbPort resolution uses.
        var gdbPort = vm.Debug.GdbEnabled ? (vm.Debug.GdbPort != 0 ? vm.Debug.GdbPort : GetFreeTcpPort()) : (int?)null;

        RiscvEmuBoot.BuildResult build;
        try
        {
            build = RiscvEmuBoot.Build(vm, riscvEmuDir, gdbPort);
        }
        catch (Exception ex)
        {
            return new StartResult(StartOutcome.Failed, $"Could not build the boot command line: {ex.Message}");
        }

        var psi = new ProcessStartInfo
        {
            FileName = build.ExePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            WorkingDirectory = riscvEmuDir,
        };
        foreach (var a in build.Arguments) psi.ArgumentList.Add(a);

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start returned null.");
        }
        catch (Exception ex)
        {
            return new StartResult(StartOutcome.Failed, $"Failed to start riscv-emu: {ex.Message}");
        }

        var running = new RunningRiscvEmu { Process = process, State = RiscvEmuRunState.Running, GdbPort = gdbPort };
        _running[vm.Id] = running;
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => OnProcessExited(vm.Id);

        // So a later app restart can tell this VM is still running instead
        // of reporting it Stopped - see VmProcessManager.TryReattach, which
        // this mirrors (riscv-emu has no QMP port to remember).
        RuntimeStateStore.Save(vm.Id, new RuntimeState
        {
            Pid = process.Id,
            ProcessName = process.ProcessName,
            StartedUtc = process.StartTime.ToUniversalTime(),
            GdbPort = gdbPort,
        });

        // UART output (the guest console) goes to riscv-emu's own stdout,
        // read as raw bytes (not through a text StreamReader) so a text
        // reader's own decoding can't throw or substitute characters on
        // whatever non-UTF8 bytes a guest program happens to write. stderr
        // carries riscv-emu's own diagnostics and periodic stats, not any
        // guest output, and is read as text instead - see ReadStderrAsync.
        running.StdoutPumpTask = PumpAsync(vm.Id, process.StandardOutput.BaseStream);
        running.StderrPumpTask = ReadStderrAsync(vm.Id, process.StandardError);

        StateChanged?.Invoke();
        return new StartResult(StartOutcome.Started, gdbPort.HasValue
            ? $"Started. GDB: 127.0.0.1:{gdbPort} - attach with lldb/gdb's own 'gdb-remote'/'target remote'."
            : "Started.");
    }

    private static int GetFreeTcpPort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>The "host:port" a running Environment's GDB stub is
    /// listening on, or null if Debug.GdbEnabled was not set (or it is
    /// not running at all). Same role as VmProcessManager.GetGdbEndpoint.</summary>
    public string? GetGdbEndpoint(string vmId) =>
        _running.TryGetValue(vmId, out var running) && running.GdbPort is { } port ? $"127.0.0.1:{port}" : null;

    /// <summary>Set by ReadStderrAsync on "riscv-emu: waiting for a GDB/lldb
    /// connection..." and cleared on "riscv-emu: debugger connected", by
    /// ForceStop/ShutdownGracefullyAsync synchronously (see their own
    /// remarks), and by OnProcessExited's own identical clear as a safety
    /// net for any stop path that is not one of those two. Absent key
    /// means false, same convention as _lastExitCode.</summary>
    private readonly Dictionary<string, bool> _waitingForDebugger = new();

    /// <summary>Backs GetGdbStatusText - same lifecycle/clear sites as
    /// _waitingForDebugger immediately above (ShutdownGracefullyAsync,
    /// ForceStop, OnProcessExited), for the identical reason: a banner
    /// reading this through the State-gated GetGdbStatusText below must
    /// never show a stale status for a VM that is no longer really
    /// running.</summary>
    private readonly Dictionary<string, string> _gdbStatusText = new();

    /// <summary>False whenever this VM is not in RiscvEmuRunState.Running -
    /// derived from state, not just the dictionary above, so a caller can
    /// never observe a stale "true" for a VM that has already started
    /// stopping (Stopping) or is gone from _running entirely, even if
    /// _waitingForDebugger itself has not been updated yet for some other
    /// reason. Confirmed directly as a real gap (2026-12-19 CI failure):
    /// right after ForceStop returns, _running still had this VM with
    /// State == Running (ForceStop does not flip it - only the async
    /// OnProcessExited tail does, later), so a dictionary-only check could
    /// still read back the pre-stop "true" for a brief window a caller
    /// right after ForceStop/ShutdownGracefullyAsync must never see.</summary>
    public bool IsWaitingForDebugger(string vmId) =>
        _running.TryGetValue(vmId, out var running) && running.State == RiscvEmuRunState.Running &&
        _waitingForDebugger.TryGetValue(vmId, out var w) && w;

    /// <summary>See IEngine.GetGdbStatusText's own remarks. Same
    /// derive-from-State guard as IsWaitingForDebugger immediately above,
    /// for the identical reason.</summary>
    public string? GetGdbStatusText(string vmId) =>
        _running.TryGetValue(vmId, out var running) && running.State == RiscvEmuRunState.Running &&
        _gdbStatusText.TryGetValue(vmId, out var text) ? text : null;

    /// <summary>Sends raw bytes to the guest's console input (riscv-emu's
    /// UART now has a real receive side - see riscv-emu/README.md's
    /// "Console input" section). One plain write, not byte-paced like
    /// VmProcessManager's own SendInput (real QEMU's console still needs
    /// that - see fs_compare.sh's own findings). riscv-emu's own
    /// StdinRing used to silently drop bytes once it filled up faster
    /// than the guest drained it, which per-byte pacing from here papered
    /// over - fixed properly instead (the ring now waits for room rather
    /// than dropping, see emu.h/main.c's own comments), proven lossless
    /// for a single large (4096-byte), completely unpaced write by
    /// riscv-emu/boot/burst_test.sh, so this no longer needs to pace
    /// anything itself.
    ///
    /// Chained onto running.WriteChain rather than fired directly -
    /// Phase 5's xterm-based console calls this once per keystroke, not
    /// once per whole typed line the way the old Send-button UI did, so
    /// two of these can legitimately be in flight at once (one for each
    /// of two fast keystrokes). Firing both as independent, unawaited
    /// WriteAsync calls on the same StandardInput stream has no ordering
    /// guarantee between them - confirmed directly: a bare Enter (\r) in
    /// the console sat on an unsubmitted line while its own characters
    /// were all visibly present, because the \r's write had actually
    /// landed ahead of one of the preceding characters'. Chaining each
    /// write as a continuation of the previous one serializes them in
    /// the exact order SendInput was called, with no delay added for the
    /// overwhelmingly common case of one call completing well before the
    /// next arrives.</summary>
    public void SendInput(string vmId, byte[] data)
    {
        if (!_running.TryGetValue(vmId, out var running) || running.Process.HasExited) return;
        var stream = running.Process.StandardInput.BaseStream;
        lock (running.WriteChainLock)
        {
            running.WriteChain = running.WriteChain.ContinueWith(_ => SendAsync(stream, data)).Unwrap();
        }
    }

    private static async Task SendAsync(Stream stream, byte[] data)
    {
        try
        {
            await stream.WriteAsync(data, 0, data.Length);
            await stream.FlushAsync();
        }
        catch
        {
            // Not actionable for the user mid-console-session; the process-
            // exited handler is the source of truth for whether it's gone.
        }
    }

    /// <summary>Real host-side CPU percent (0-100, already divided by core
    /// count) and working-set memory for the riscv-emu.exe process itself -
    /// the interpreter's own usage, which is what actually costs the host
    /// something; the emulated guest's own notion of its resources (its
    /// fixed 256 MiB, one hart) is a separate, much less useful number.
    /// Returns null for a VM that is not currently running.</summary>
    public (double cpuPercent, long memoryBytes)? GetResourceUsage(string vmId)
    {
        if (!_running.TryGetValue(vmId, out var running) || running.Process.HasExited) return null;
        var sample = ResourceUsageSampler.Sample(running.Process, running.LastCpuTime, running.LastSampleTime);
        if (sample == null) return null;
        running.LastCpuTime = sample.Value.cpuTime;
        running.LastSampleTime = sample.Value.sampleTime;
        return (sample.Value.cpuPercent, sample.Value.memoryBytes);
    }

    /// <summary>See VmProcessManager.GetUptime - same reasoning, same
    /// Process.StartTime source.</summary>
    public TimeSpan? GetUptime(string vmId)
    {
        if (!_running.TryGetValue(vmId, out var running)) return null;
        try { return running.Process.HasExited ? null : DateTime.Now - running.Process.StartTime; }
        catch { return null; }
    }

    /// <summary>See VmProcessManager.GetProcessId - same reasoning.</summary>
    public int? GetProcessId(string vmId)
    {
        if (!_running.TryGetValue(vmId, out var running)) return null;
        try { return running.Process.HasExited ? null : running.Process.Id; }
        catch { return null; }
    }

    /// <summary>Types Workload.ShutdownCommand at the guest's own console
    /// and waits (up to <paramref name="timeout"/>) for the real
    /// riscv-emu.exe process to exit on its own in response - a real
    /// shutdown, not a kill. Does NOT force-stop anything itself, on
    /// success or on timeout: a VM that does not respond within the
    /// timeout is reported back as TimedOut=true and left exactly as it
    /// was (still Running) for the caller to decide what to do (the UI
    /// offers Force Stop as a separate, explicit action - see
    /// MainWindow.StopButton_Click). Auto-force-stopping here would risk
    /// corrupting a filesystem on an attached disk the guest had not
    /// actually finished unmounting - the entire reason this method, and
    /// not ForceStop, exists for a Shut Down click in the first place.
    ///
    /// State is Stopping for the duration of the wait (mirrors
    /// VmProcessManager.StopGracefullyAsync's own VmRunState.Stopping for
    /// QEMU) - IsRunning stays true throughout, so Force Stop (and
    /// anything else gated on "is this VM running") keeps working
    /// normally while this is in progress.</summary>
    public async Task<ShutdownResult> ShutdownGracefullyAsync(EnvironmentConfig vm, TimeSpan timeout)
    {
        if (!_running.TryGetValue(vm.Id, out var running) || running.Process.HasExited)
            return new ShutdownResult("Not running.", false);

        running.State = RiscvEmuRunState.Stopping;
        // Synchronous, not left to OnProcessExited's own later async
        // clear - see IsWaitingForDebugger's own remarks on why a caller
        // right after this call must never still read back "true" (the
        // State flip above already makes IsWaitingForDebugger false on
        // its own, since it is no longer Running, but clearing this too
        // keeps _waitingForDebugger itself from momentarily disagreeing
        // with reality for any other reader of the raw dictionary).
        _waitingForDebugger.Remove(vm.Id);
        _gdbStatusText.Remove(vm.Id);
        StateChanged?.Invoke();

        SendInput(vm.Id, Encoding.UTF8.GetBytes(vm.Workload.ShutdownCommand + "\n"));

        try
        {
            using var cts = new System.Threading.CancellationTokenSource(timeout);
            // OnProcessExited (wired to Process.Exited in Start()) still
            // fires normally and does the real state/_running cleanup;
            // this just waits for that to happen and reports success.
            await running.Process.WaitForExitAsync(cts.Token);
            return new ShutdownResult("Guest shut down.", false);
        }
        catch (OperationCanceledException)
        {
            // Still running - revert Stopping back to Running (not
            // Stopped: nothing died) rather than leaving a transient
            // label stuck forever. Guarded on `current == running` the
            // same way VmProcessManager.RevertStoppingIfStillRunningAsync
            // is, in case this VM was somehow stopped and started again
            // during the wait.
            if (_running.TryGetValue(vm.Id, out var current) && current == running && current.State == RiscvEmuRunState.Stopping)
            {
                current.State = RiscvEmuRunState.Running;
                StateChanged?.Invoke();
            }
            return new ShutdownResult($"Guest did not shut down within {timeout.TotalSeconds:0}s of \"{vm.Workload.ShutdownCommand}\".", true);
        }
    }

    /// <summary>Immediately kills the riscv-emu.exe process - no console
    /// command, no wait. For a graceful stop that gives the guest a real
    /// chance to shut down on its own first, see ShutdownGracefullyAsync;
    /// this is what that offers as a fallback once its own wait times
    /// out, and what it stays otherwise unless explicitly called.</summary>
    public string ForceStop(EnvironmentConfig vm)
    {
        if (!_running.TryGetValue(vm.Id, out var running)) return "Not running.";
        try
        {
            if (!running.Process.HasExited) running.Process.Kill(entireProcessTree: true);
            // Synchronous - see IsWaitingForDebugger's own remarks. Kill()
            // does not flip running.State itself (only the async
            // OnProcessExited tail does, later), so without this a caller
            // right after ForceStop returns could still read back "true".
            _waitingForDebugger.Remove(vm.Id);
            _gdbStatusText.Remove(vm.Id);
            return "Terminated.";
        }
        catch (Exception ex)
        {
            return $"Failed to terminate: {ex.Message}";
        }
    }

    private async void OnProcessExited(string vmId)
    {
        if (_running.TryGetValue(vmId, out var running))
        {
            // Read before StateChanged/ProcessExited fire - see
            // VmProcessManager.OnProcessExited's own identical remarks.
            _lastExitCode[vmId] = running.Process.ExitCode;

            // Let PumpAsync/ReadStderrAsync observe the natural EOF the
            // process exiting already causes and finish dispatching
            // whatever they already had buffered, BEFORE disposing
            // anything, flipping this VM's own externally-visible state
            // to Stopped, or firing StateChanged/ProcessExited. Same
            // reasoning, same bound and logging, as
            // VmProcessManager.OnProcessExited's own identical await -
            // see its remarks in full for the confirmed bug this guards
            // against, the further gap PR #28 alone left open (last-run
            // persistence living in a ProcessExited subscriber, which
            // still fires after _running.Remove/the State flip below - a
            // poller going through neither event could still win that
            // race), and fix/last-run-before-stopped's actual fix:
            // BeforeStopped, fired immediately below, strictly before
            // that flip, with VmService's LastRunStore.Save moved to
            // subscribe to it instead of ProcessExited.
            var pumpTasks = new List<Task>();
            if (running.StdoutPumpTask != null) pumpTasks.Add(running.StdoutPumpTask);
            if (running.StderrPumpTask != null) pumpTasks.Add(running.StderrPumpTask);
            if (pumpTasks.Count > 0)
            {
                var sw = Stopwatch.StartNew();
                var allPumps = Task.WhenAll(pumpTasks);
                var winner = await Task.WhenAny(allPumps, Task.Delay(TimeSpan.FromSeconds(10)));
                sw.Stop();
                if (winner == allPumps)
                    EngineLogService.AppendLine(vmId, $"RiscvEmuProcessManager.OnProcessExited: stdout/stderr pumps finished {sw.ElapsedMilliseconds} ms after the process exited.");
                else
                    EngineLogService.AppendLine(vmId, $"RiscvEmuProcessManager.OnProcessExited: stdout/stderr pumps did not finish within {sw.ElapsedMilliseconds} ms of the process exiting - proceeding anyway, last-run output may be incomplete.");
            }

            // See VmProcessManager.OnProcessExited's own identical remarks
            // on using SafeEventInvoke here too, not a plain ?.Invoke.
            SafeEventInvoke.Invoke(BeforeStopped, vmId, nameof(BeforeStopped));
            running.State = RiscvEmuRunState.Stopped;
            _running.Remove(vmId);
        }
        _waitingForDebugger.Remove(vmId);
        _gdbStatusText.Remove(vmId);
        RuntimeStateStore.Delete(vmId);
        // See VmProcessManager.OnProcessExited's own identical remarks on
        // SafeEventInvoke - same async-void-with-nothing-awaiting risk.
        SafeEventInvoke.Invoke(StateChanged, nameof(StateChanged));
        SafeEventInvoke.Invoke(ProcessExited, vmId, nameof(ProcessExited));
    }

    /// <summary>See IEngine.GetLastExitCode's own remarks.</summary>
    public int? GetLastExitCode(string vmId) => _lastExitCode.TryGetValue(vmId, out var code) ? code : null;

    /// <summary>Called once per VM at app startup (see MainWindow.LoadVms) -
    /// mirrors VmProcessManager.TryReattach for the riscv-emu engine, but
    /// unlike it, this one's console has no live output or input after
    /// reattaching: this engine talks to the guest over the child
    /// process's own stdio pipes (RedirectStandardInput/Output/Error in
    /// Start, above), not a TCP socket - those pipe handles belong to the
    /// app instance that originally called Process.Start, and there is no
    /// OS mechanism for an unrelated process to obtain them after the
    /// fact, however it refers to the exact same process by PID.
    /// VmProcessManager's own reattach does not have this problem (see its
    /// ConsolePort/RunningVm.ConsolePort remarks) - PR #11 moved QEMU's
    /// guest console onto a local TCP socket specifically so a second
    /// instance's TryReattach could open its own fresh client connection
    /// to the same port, confirmed working end-to-end (uefi-shell,
    /// reconnect after an app restart). Giving riscv-emu the same kind of
    /// socket-based console (e.g. `--serial tcp:127.0.0.1:port` instead of
    /// stdio) would close this gap the same way - tracked in
    /// vision/NEXT.md, not done here.</summary>
    public bool TryReattach(EnvironmentConfig vm)
    {
        if (IsRunning(vm.Id)) return true;

        var state = RuntimeStateStore.Load(vm.Id);
        if (state == null) return false;

        Process process;
        try
        {
            process = Process.GetProcessById(state.Pid);
            if (!string.Equals(process.ProcessName, state.ProcessName, StringComparison.OrdinalIgnoreCase)
                || process.StartTime.ToUniversalTime() != state.StartedUtc)
            {
                // See VmProcessManager.TryReattach's own remarks - a
                // ProcessName match alone cannot rule out a recycled PID
                // landing on an unrelated riscv-emu.exe (another VM,
                // another UHP instance, a developer's own manual run).
                RuntimeStateStore.Delete(vm.Id);
                return false;
            }
        }
        catch (ArgumentException)
        {
            RuntimeStateStore.Delete(vm.Id);
            return false;
        }

        // LastCpuTime must start from the process's *current* accumulated
        // total, not the Zero a freshly-started process correctly gets -
        // see VmProcessManager.TryReattach's own remarks (same bug,
        // confirmed first here via UHP.SelfTest's RiscvEmu
        // reattach test: a nonsense 90000%+ CPU reading).
        var running = new RunningRiscvEmu
        {
            Process = process,
            State = RiscvEmuRunState.Running,
            LastCpuTime = process.TotalProcessorTime,
            GdbPort = state.GdbPort,
            HasLiveConsole = false,
        };
        _running[vm.Id] = running;
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => OnProcessExited(vm.Id);

        if (process.HasExited)
        {
            OnProcessExited(vm.Id);
            return false;
        }

        StateChanged?.Invoke();
        return true;
    }

    private async Task PumpAsync(string vmId, Stream stream)
    {
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                var n = await stream.ReadAsync(buffer, 0, buffer.Length);
                if (n <= 0) break;
                var chunk = new byte[n];
                Buffer.BlockCopy(buffer, 0, chunk, 0, n);
                OutputReceived?.Invoke(vmId, chunk);
            }
        }
        catch
        {
            // The pipe going away just means the process exited; OnProcessExited
            // (wired to Process.Exited) is the source of truth for that, not this.
        }
    }

    /// <summary>stderr carries only riscv-emu's own text (never guest UART
    /// bytes - see Start's own remarks), so this reads it as text, not raw
    /// bytes. Several kinds of line come through here: the machine-
    /// readable "riscv-emu: stats ..." sample (src/main.c), which is
    /// parsed and raised as StatsReceived, not shown; the older, purely
    /// human-readable "riscv-emu: NNN insns, ... pc=..." progress line
    /// printed right next to it (same numbers, different format - see
    /// src/main.c's own comment on why both exist), which is redundant
    /// with the one above and is dropped; a short, fixed allowlist of
    /// known-safe, always-informational lines (IsKnownInformationalLine -
    /// "loaded ...", "generated dtb...", "attached disk...", "virtio-net
    /// attached"); and every GDB stub lifecycle line (IsGdbWaitLine/
    /// IsGdbConnectedLine/IsGdbRunningCanAttachLine/
    /// IsGdbAttachedWhileRunningLine/IsGdbDetachedLine/
    /// IsGdbEmptyConnectionLine) - all of these go to EngineLogService
    /// instead of OutputReceived, and the GDB ones also update
    /// _gdbStatusText (GetGdbStatusText), the UI's own banner above the
    /// Console tab (MainWindow.RefreshConsoleTab/ConsoleWindow.RefreshState),
    /// which exists for exactly the reason none of these lines are allowed
    /// to reach OutputReceived at all: this stream and the guest's own
    /// real UART (PumpAsync, stdout) are two independent, unsynchronized
    /// pumps feeding the same OutputReceived event with no ordering
    /// between them at all (see vision/NEXT.md's "UART interleaving"
    /// entry) - confirmed directly, three times now, splicing one of
    /// these exact lines mid-word into the guest's own output in the
    /// Console tab's own buffer (most recently 2026-12-28: the live-attach
    /// "running, can attach" line split the guest's own first word,
    /// "hello", into "h" + the diagnostic line + "ello", in the repo
    /// owner's own manual test of #52). A GDB wait/running/attached/
    /// detached state used to additionally stay visible in the Console
    /// tab on top of going to the log (unlike IsKnownInformationalLine's
    /// own lines) specifically so a silently-blocked guest was never a
    /// mystery - the banner now carries that same explanation instead,
    /// without the splicing risk of also writing it into the shared
    /// buffer. Everything else NOT on either allowlist - "unknown
    /// option", a bad --kernel/--disk path's bare perror() line, the
    /// instruction-limit-reached notice, and any future/unrecognized
    /// stderr text - keeps going to OutputReceived exactly as before.
    /// That last category is deliberately allowlist-based the other way
    /// around from the known-safe ones: anything NOT explicitly recognized
    /// as safe-to-hide stays visible by default, so a genuine error (or
    /// anything this file's own author never anticipated) can never
    /// silently disappear into the log only - a guest that never produces
    /// any of its own stdout (a kernel Image that fails to even start)
    /// still has its own real diagnostic text in the Console tab, same as
    /// before this change; only lines proven to always be either redundant
    /// with "the guest is now visibly running" or now covered by the GDB
    /// status banner move to the log alone.</summary>
    private async Task ReadStderrAsync(string vmId, StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                var stats = TryParseStats(line);
                if (stats is { } s) { StatsReceived?.Invoke(vmId, s); continue; }
                if (IsNoisyProgressLine(line)) continue;
                if (IsKnownInformationalLine(line)) { EngineLogService.AppendLine(vmId, line); continue; }
                if (IsGdbWaitLine(line))
                {
                    EngineLogService.AppendLine(vmId, line);
                    _waitingForDebugger[vmId] = true;
                    _gdbStatusText[vmId] = "Waiting for a GDB/lldb connection - the guest has not started running yet.";
                    continue;
                }
                if (IsGdbConnectedLine(line))
                {
                    EngineLogService.AppendLine(vmId, line);
                    _waitingForDebugger[vmId] = false;
                    _gdbStatusText[vmId] = "Debugger connected - guest execution is now controlled by the debugger.";
                    continue;
                }
                if (IsGdbRunningCanAttachLine(line))
                {
                    EngineLogService.AppendLine(vmId, line);
                    _gdbStatusText[vmId] = "The guest is running - a GDB/lldb client can attach at any time.";
                    continue;
                }
                if (IsGdbAttachedWhileRunningLine(line))
                {
                    EngineLogService.AppendLine(vmId, line);
                    _gdbStatusText[vmId] = "Debugger attached - guest execution is paused.";
                    continue;
                }
                if (IsGdbDetachedLine(line))
                {
                    EngineLogService.AppendLine(vmId, line);
                    _gdbStatusText[vmId] = "Debugger detached - the guest is running again, a GDB/lldb client can attach at any time.";
                    continue;
                }
                if (IsGdbEmptyConnectionLine(line)) { EngineLogService.AppendLine(vmId, line); continue; }
                OutputReceived?.Invoke(vmId, Encoding.UTF8.GetBytes(line + "\n"));
            }
        }
        catch
        {
            // Same reasoning as PumpAsync's own catch - OnProcessExited is
            // the source of truth for the process having gone away.
        }
    }

    private static bool IsNoisyProgressLine(string line) =>
        line.StartsWith("riscv-emu: ", StringComparison.Ordinal) && line.Contains(" insns, ", StringComparison.Ordinal);

    /// <summary>The exact, fixed set of riscv-emu stderr lines confirmed
    /// (by reading src/main.c, src/net.c, src/gdbstub.c directly) to be
    /// unconditional - never behind a debug/trace flag - and purely
    /// informational on a successful path, never an error: ELF/raw-binary
    /// segment loads, generated DTB, disk/network attach, and the gdbstub's
    /// own connect notices. Every other riscv-emu C source's own
    /// fprintf(stderr line not covered here is either an actual error path
    /// (bad file, unknown option, out of memory, ...) or gated behind
    /// RISCV_EMU_SBIDBG (never set by this app) - both correctly fall
    /// through to ReadStderrAsync's own default (OutputReceived) instead of
    /// matching here. Deliberately prefix-based, not an exact string match -
    /// several of these carry a variable path/address/size - but each
    /// prefix is specific enough that it cannot also match any of this
    /// file's own genuine error lines (checked directly against every
    /// fprintf(stderr call site in riscv-emu's own source).</summary>
    private static bool IsKnownInformationalLine(string line) =>
        line.StartsWith("riscv-emu: loaded ", StringComparison.Ordinal) ||
        line.StartsWith("riscv-emu: generated dtb at ", StringComparison.Ordinal) ||
        line.StartsWith("riscv-emu: attached disk ", StringComparison.Ordinal) ||
        line.StartsWith("riscv-emu: virtio-net attached", StringComparison.Ordinal);

    /// <summary>NOT part of IsKnownInformationalLine above - a GDB wait is
    /// an ongoing state that needs explaining (see IsKnownInformationalLine's
    /// own remarks on that distinction), not a one-off fact already
    /// redundant with "visibly Running". Originally (2026-12-19) this also
    /// stayed visible directly in the Console tab, on top of the log, so a
    /// silently-blocked guest was never a mystery; since 2026-12-28 that
    /// explanation lives in the GetGdbStatusText banner instead (see
    /// ReadStderrAsync's own remarks) - still goes to the log and still
    /// drives IEngine.IsWaitingForDebugger, just no longer written into the
    /// Console tab's own shared buffer.</summary>
    private static bool IsGdbWaitLine(string line) =>
        line.StartsWith("riscv-emu: waiting for a GDB/lldb connection", StringComparison.Ordinal);

    /// <summary>The GDB-wait line's own counterpart - clears
    /// IsWaitingForDebugger. See IsGdbWaitLine's own remarks on why this no
    /// longer also reaches the Console tab directly since 2026-12-28.</summary>
    private static bool IsGdbConnectedLine(string line) =>
        line == "riscv-emu: debugger connected";

    /// <summary>Printed once, right after the GDB listen socket comes up
    /// without --gdb-wait (UX-5b/#52's own live-attach mode) - the guest
    /// runs immediately and a debugger may attach at any later point. See
    /// ReadStderrAsync's own remarks for why this one is what first
    /// surfaced the UART-splicing bug that moved every GDB line here to
    /// the status banner instead of OutputReceived.</summary>
    private static bool IsGdbRunningCanAttachLine(string line) =>
        line.StartsWith("riscv-emu: running - a GDB/lldb client can attach on ", StringComparison.Ordinal);

    /// <summary>A debugger connected to an already-running guest (UX-5b's
    /// live-attach mode, as opposed to IsGdbConnectedLine's --gdb-wait
    /// case) - execution is paused for the duration of that GDB session.</summary>
    private static bool IsGdbAttachedWhileRunningLine(string line) =>
        line == "riscv-emu: debugger attached while running";

    /// <summary>A live-attach GDB session ended with `D` (detach) or the
    /// connection simply closing after real commands were exchanged - the
    /// guest resumes running and remains attachable again at any time.</summary>
    private static bool IsGdbDetachedLine(string line) =>
        line == "riscv-emu: debugger detached, resuming";

    /// <summary>A bare connect-then-close with no real RSP traffic (e.g. a
    /// readiness probe) - not a real attach/detach cycle, so this
    /// deliberately leaves _gdbStatusText as whatever it already was
    /// ("running, can attach") rather than overwriting it with anything.</summary>
    private static bool IsGdbEmptyConnectionLine(string line) =>
        line == "riscv-emu: connection closed with nothing sent (not a real attach), still running";

    private static RiscvEmuStats? TryParseStats(string line)
    {
        const string prefix = "riscv-emu: stats ";
        if (!line.StartsWith(prefix, StringComparison.Ordinal)) return null;

        ulong insns = 0; double secs = 0, mips = 0; string pc = "";
        foreach (var field in line.AsSpan(prefix.Length).ToString().Split(' '))
        {
            var eq = field.IndexOf('=');
            if (eq < 0) continue;
            var key = field[..eq];
            var value = field[(eq + 1)..];
            switch (key)
            {
                case "insns": ulong.TryParse(value, out insns); break;
                case "secs": double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out secs); break;
                case "mips": double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out mips); break;
                case "pc": pc = value; break;
            }
        }
        return new RiscvEmuStats(insns, secs, mips, pc);
    }
}
