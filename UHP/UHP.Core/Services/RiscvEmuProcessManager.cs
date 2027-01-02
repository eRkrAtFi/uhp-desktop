using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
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

    /// <summary>The local TCP port riscv-emu's own --console-port listens
    /// on - set for every VM this engine runs (unlike GdbPort below, this
    /// is not gated on a Debug setting). See consolesock.c's own doc
    /// comment and VmProcessManager.RunningVm.ConsolePort's identical
    /// role for QEMU.</summary>
    public required int ConsolePort { get; init; }

    /// <summary>The actual live connection to ConsolePort, or null before
    /// the first connect attempt finishes or after it drops - mirrors
    /// VmProcessManager.RunningVm.ConsoleClient exactly (same type, same
    /// reconnect-by-replacing-wholesale convention, see TryReattach).</summary>
    public TcpClient? ConsoleClient { get; set; }

    /// <summary>Set when this Environment was started with
    /// Debug.GdbEnabled - the actual resolved port (see
    /// VmProcessManager.RunningVm.GdbPort's own identical remarks).</summary>
    public int? GdbPort { get; init; }

    /// <summary>Bounded tail of this run's own riscv-emu stderr, drained
    /// continuously by ReadStderrAsync - mirrors VmProcessManager.RunningVm.Stderr
    /// (same BoundedTextBuffer type) exactly: stderr never reaches
    /// OutputReceived/the Console tab at all any more (see ReadStderrAsync's
    /// own remarks), so this is the one place a premature-exit StartResult
    /// can still surface riscv-emu's own real error text (e.g. perror's
    /// "No such file or directory" for a bad --kernel/--disk path) to
    /// Recent Tasks' own Failed message.</summary>
    public BoundedTextBuffer Stderr { get; } = new();

    /// <summary>Previous CPU-time sample - see RiscvEmuProcessManager.GetResourceUsage.</summary>
    public TimeSpan LastCpuTime { get; set; }
    public DateTime LastSampleTime { get; set; } = DateTime.UtcNow;

    /// <summary>Serializes SendInput's own writes to ConsoleClient - see
    /// SendInput's own remarks for why this exists. Guarded by
    /// WriteChainLock, not accessed directly.</summary>
    public Task WriteChain = Task.CompletedTask;
    public readonly object WriteChainLock = new();

    /// <summary>The fire-and-forget PumpAsync/ReadStderrAsync loops reading
    /// ConsoleClient's own stream / this process's own stderr, if started -
    /// OnProcessExited awaits both (bounded) before firing StateChanged/
    /// ProcessExited, so a guest's own final console bytes (already
    /// sitting in the OS receive buffer the instant the process exits)
    /// get read and dispatched through OutputReceived first - same
    /// reasoning as VmProcessManager.RunningVm.ConsolePumpTask's own
    /// remarks.</summary>
    public Task<long>? ConsolePumpTask { get; set; }
    public Task? StderrPumpTask { get; set; }

    /// <summary>Same role as VmProcessManager.RunningVm.ReattachConsoleTask -
    /// set by TryReattach only, to the background ReattachConsoleAsync
    /// task it kicked off without waiting for.</summary>
    public Task? ReattachConsoleTask { get; set; }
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
        SupportsUefi: false,
        SupportsSnapshots: false);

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

        var version = await RiscvEmuLocator.GetVersionAsync(settings.RiscvEmuDir).ConfigureAwait(false);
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
        // Fired once, immediately, so Recent Tasks' "Power On" row shows
        // something other than the generic "Running..." placeholder for
        // the console-connect wait Start now does (see its own remarks).
        StartProgress?.Invoke(vm.Id, "Starting...");
        return Start(vm, settings.RiscvEmuDir);
    }

    public Task<ShutdownResult> ShutdownAsync(EnvironmentConfig vm, AppSettings settings) =>
        ShutdownGracefullyAsync(vm, TimeSpan.FromSeconds(Math.Max(1, settings.ShutdownTimeoutSeconds)));

    /// <summary>No QMP-equivalent control channel exists for this engine -
    /// always null, regardless of run state.</summary>
    public Task<string?> GetGuestDetailAsync(EnvironmentConfig vm) => Task.FromResult<string?>(null);

    /// <summary>Always Stream while running - riscv-emu's guest UART is
    /// the only display this engine has ever had, and (since
    /// --console-port, #71/#72's PR (c)) it is now a reconnectable TCP
    /// socket rather than the process's own stdio pipes, so a VM
    /// TryReattach picked back up by PID gets a live console again too,
    /// same as QEMU's own console chardev always has (see
    /// VmProcessManager.GetConsoleAvailability's identical shape).</summary>
    public (ConsoleAvailability kind, string? detail) GetConsoleAvailability(EnvironmentConfig vm) =>
        IsRunning(vm.Id) ? (ConsoleAvailability.Stream, null) : (ConsoleAvailability.NotRunning, null);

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
            SupportsSpeedMetric: true,
            // v1.0 roadmap item 3 (#67): always empty - riscv-emu's own
            // NAT backend (src/net.c) has no hostfwd equivalent at all,
            // so Platform.PortForwards is never read here, deliberately
            // (see PortForward's own remarks). This is what hides the
            // Summary tab's own Port forwarding section entirely for a
            // riscv-emu Environment, never just "empty because none are
            // configured."
            PortForwardSummaries: Array.Empty<string>());
    }

    /// <summary>Raised on this manager's own thread-pool read loop, not the
    /// UI thread - subscribers must marshal back via Dispatcher themselves.
    /// Guest UART bytes only (from ConsolePumpTask's own --console-port
    /// socket) - mirrors VmProcessManager's identical split: stderr never
    /// reaches this event at all any more (see ReadStderrAsync's own
    /// remarks and RunningRiscvEmu.Stderr), so a bad --kernel/--disk path's
    /// own perror() line, or any other riscv-emu diagnostic, can never
    /// land in the Console tab's own buffer - only ever in the engine log,
    /// or, for a run that never actually started, in that Start's own
    /// StartResult.Message.</summary>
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

    public async Task<StartResult> Start(EnvironmentConfig vm, string riscvEmuDir)
    {
        if (IsRunning(vm.Id)) return new StartResult(StartOutcome.Started, "Already running.");

        // Every RiscvEmu VM gets a console port, unconditionally - unlike
        // gdbPort below (Debug.GdbEnabled-gated), this is not optional any
        // more (see consolesock.c's own doc comment and RiscvEmuBoot.Build's
        // own remarks on why).
        var consolePort = GetFreeTcpPort();
        // Debug.GdbPort == 0 means "pick any free port", same convention
        // VmProcessManager's own vncPort/gdbPort resolution uses.
        var gdbPort = vm.Debug.GdbEnabled ? (vm.Debug.GdbPort != 0 ? vm.Debug.GdbPort : GetFreeTcpPort()) : (int?)null;

        RiscvEmuBoot.BuildResult build;
        try
        {
            build = RiscvEmuBoot.Build(vm, riscvEmuDir, consolePort, gdbPort);
        }
        catch (Exception ex)
        {
            return new StartResult(StartOutcome.Failed, $"Could not build the boot command line: {ex.Message}");
        }

        // BreakawayProcessLauncher, not a plain ProcessStartInfo/Process.Start
        // - see its own remarks (#72) for why riscv-emu's own process needs
        // CREATE_BREAKAWAY_FROM_JOB to survive UHP.Desktop.exe being closed
        // by whatever ambient Job Object happens to contain it, and why that
        // requires the raw CreateProcessW P/Invoke underneath it instead.
        Process process;
        BreakawayProcessLauncher.StartedProcess started;
        try
        {
            started = BreakawayProcessLauncher.Start(build.ExePath, build.Arguments, riscvEmuDir);
            process = started.Process;
        }
        catch (Exception ex)
        {
            return new StartResult(StartOutcome.Failed, $"Failed to start riscv-emu: {ex.Message}");
        }
        if (!started.BreakawaySucceeded)
            EngineLogService.AppendLine(vm.Id, $"WARNING: {started.BreakawayDeniedReason}");
        var breakawaySuffix = started.BreakawaySucceeded ? "" :
            " WARNING: this VM will NOT survive UHP being closed (Job Object breakaway was denied - see this VM's own log).";

        var running = new RunningRiscvEmu { Process = process, State = RiscvEmuRunState.Running, ConsolePort = consolePort, GdbPort = gdbPort };
        _running[vm.Id] = running;
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => OnProcessExited(vm.Id);

        // Fired here, BEFORE the console-connect await below - not at the
        // very end of this method any more, now that there genuinely is
        // an await in between. See fix/selftest-stability (#41, merged
        // 2026-12-19, VmProcessManager.StartAsync's own identical
        // ordering/remarks): a guest that runs to completion during an
        // async gap between _running[vm.Id] = running and this call would
        // otherwise never get a "Running" StateChanged notification
        // before "Stopped" fires from OnProcessExited, silently losing
        // the Recent Tasks "Power On" row.
        StateChanged?.Invoke();

        // So a later app restart can tell this VM is still running instead
        // of reporting it Stopped - see VmProcessManager.TryReattach, which
        // this mirrors (riscv-emu has no QMP port to remember).
        RuntimeStateStore.Save(vm.Id, new RuntimeState
        {
            Pid = process.Id,
            ProcessName = process.ProcessName,
            StartedUtc = process.StartTime.ToUniversalTime(),
            GdbPort = gdbPort,
            ConsolePort = consolePort,
        });

        // stderr carries riscv-emu's own diagnostics and periodic stats,
        // never guest output - read as text, not raw bytes. See
        // ReadStderrAsync.
        running.StderrPumpTask = ReadStderrAsync(vm.Id, started.StandardError, running);

        // riscv-emu needs a brief moment to open its --console-port
        // listener after the process starts - same retry budget/reasoning
        // as VmProcessManager.ConnectConsoleSocketWithRetryAsync, which
        // this mirrors exactly.
        running.ConsoleClient = await ConnectConsoleSocketWithRetryAsync(consolePort, process).ConfigureAwait(false);
        EngineLogService.AppendLine(vm.Id, $"RiscvEmuProcessManager.Start: console {(running.ConsoleClient != null ? "connected" : "failed to connect")}.");
        if (running.ConsoleClient != null)
        {
            // Guest UART bytes - not necessarily valid UTF-8 - read as a
            // byte stream rather than through a text StreamReader, same
            // reasoning as VmProcessManager's own console pump.
            running.ConsolePumpTask = PumpAsync(vm.Id, running.ConsoleClient.GetStream());
        }
        else if (process.HasExited)
        {
            // consolesock_wait_for_client (src/consolesock.c, #72 triage
            // 2026-12-30: this exact gap is what the "hello.elf, byte-
            // exact" SelfTest scenario caught) now gives a first client a
            // brief, bounded chance to connect before the guest can
            // possibly run to completion and exit - so this branch should
            // be rare in practice, not the common case it would otherwise
            // be for any fast-exiting bare-metal ELF/UEFI workload. Still
            // handled defensively, same distinction
            // VmProcessManager.StartAsync's own RanToCompletion branch
            // draws: exit code 0 is a real, successful run this engine
            // simply never got to see any output from (not a failure to
            // report as one), anything else is a genuine Failed - with
            // its own real exit code plus stderr tail (a bad --kernel/
            // --disk path's perror() line is the common real case there),
            // the one place that error text still surfaces now that
            // ReadStderrAsync never forwards it to OutputReceived/the
            // Console tab at all (see its own remarks).
            if (process.ExitCode == 0)
            {
                return new StartResult(StartOutcome.RanToCompletion,
                    "Ran to completion (exit code 0) before the console connected - its own output could not be captured." + breakawaySuffix);
            }
            var tail = running.Stderr.Tail();
            var tailSuffix = string.IsNullOrWhiteSpace(tail) ? "" : $" riscv-emu stderr (tail): {tail}";
            return new StartResult(StartOutcome.Failed, $"Could not start: riscv-emu exited prematurely (exit code {process.ExitCode}).{tailSuffix}");
        }
        else
        {
            // Mirrors VmProcessManager.DescribeStartFailure exactly: still
            // running, but the console never connected at all within the
            // retry budget - genuinely broken, not "fine but slow."
            try { process.Kill(entireProcessTree: true); } catch { }
            return new StartResult(StartOutcome.Failed, "Could not start: riscv-emu's --console-port listener never accepted a connection - the process has been terminated.");
        }

        return new StartResult(StartOutcome.Started, (gdbPort.HasValue
            ? $"Started. GDB: 127.0.0.1:{gdbPort} - attach with lldb/gdb's own 'gdb-remote'/'target remote'."
            : "Started.") + breakawaySuffix);
    }

    /// <summary>Shared retry budget for the "riscv-emu needs a brief
    /// moment after Process.Start to open its --console-port listener"
    /// wait - same 30s (StartupRetryAttempts x StartupRetryDelayMs) as
    /// VmProcessManager's own identical constants, for the identical
    /// reason.</summary>
    private const int StartupRetryAttempts = 150;
    private const int StartupRetryDelayMs = 200;

    /// <summary>Connects to riscv-emu's own --console-port listener - at
    /// Start (passing the just-launched process, so a riscv-emu that
    /// fails to come up at all is not retried for the full budget
    /// pointlessly) or at TryReattach (no process handle needed there:
    /// the caller already confirmed it is alive by PID). Mirrors
    /// VmProcessManager.ConnectConsoleSocketWithRetryAsync exactly.</summary>
    private static async Task<TcpClient?> ConnectConsoleSocketWithRetryAsync(int port, Process? process)
    {
        for (var attempt = 0; attempt < StartupRetryAttempts; attempt++)
        {
            if (process?.HasExited == true) return null;
            try
            {
                var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
                return client;
            }
            catch
            {
                await Task.Delay(StartupRetryDelayMs).ConfigureAwait(false);
            }
        }
        return null;
    }

    private static int GetFreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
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

    /// <summary>Sends raw bytes to the guest's console input, over
    /// ConsoleClient (riscv-emu's --console-port - see consolesock.c's
    /// own doc comment for the receive side: consolesock_poll drains
    /// whatever arrives here into the same stdin_ring uart_read already
    /// reads from, stopping rather than dropping once that ring has no
    /// room, with the rest simply waiting in the OS socket receive buffer
    /// for a later poll - so, like the old stdio-pipe path this replaced,
    /// this needs no per-byte pacing of its own the way VmProcessManager's
    /// own SendInput still does for real QEMU's console (see its own
    /// remarks/fs_compare.sh's findings) - one plain write is enough.
    /// A no-op if ConsoleClient never connected or has since dropped (see
    /// GetConsoleAvailability/TryReattach) - not fatal, same as
    /// VmProcessManager's own SendInput's identical null-check.
    ///
    /// Chained onto running.WriteChain rather than fired directly -
    /// Phase 5's xterm-based console calls this once per keystroke, not
    /// once per whole typed line the way the old Send-button UI did, so
    /// two of these can legitimately be in flight at once (one for each
    /// of two fast keystrokes). Firing both as independent, unawaited
    /// WriteAsync calls on the same stream has no ordering guarantee
    /// between them - confirmed directly: a bare Enter (\r) in the
    /// console sat on an unsubmitted line while its own characters were
    /// all visibly present, because the \r's write had actually landed
    /// ahead of one of the preceding characters'. Chaining each write as
    /// a continuation of the previous one serializes them in the exact
    /// order SendInput was called, with no delay added for the
    /// overwhelmingly common case of one call completing well before the
    /// next arrives.</summary>
    public void SendInput(string vmId, byte[] data)
    {
        if (!_running.TryGetValue(vmId, out var running) || running.Process.HasExited) return;
        if (running.ConsoleClient is not { Connected: true } client) return;
        var stream = client.GetStream();
        lock (running.WriteChainLock)
        {
            running.WriteChain = running.WriteChain.ContinueWith(_ => SendAsync(stream, data)).Unwrap();
        }
    }

    private static async Task SendAsync(Stream stream, byte[] data)
    {
        try
        {
            await stream.WriteAsync(data, 0, data.Length).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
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
            await running.Process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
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
            if (running.ConsolePumpTask != null) pumpTasks.Add(running.ConsolePumpTask);
            if (running.StderrPumpTask != null) pumpTasks.Add(running.StderrPumpTask);
            if (pumpTasks.Count > 0)
            {
                var sw = Stopwatch.StartNew();
                var allPumps = Task.WhenAll(pumpTasks);
                var winner = await Task.WhenAny(allPumps, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
                sw.Stop();
                if (winner == allPumps)
                    EngineLogService.AppendLine(vmId, $"RiscvEmuProcessManager.OnProcessExited: console/stderr pumps finished {sw.ElapsedMilliseconds} ms after the process exited.");
                else
                    EngineLogService.AppendLine(vmId, $"RiscvEmuProcessManager.OnProcessExited: console/stderr pumps did not finish within {sw.ElapsedMilliseconds} ms of the process exiting - proceeding anyway, last-run output may be incomplete.");
            }

            // See VmProcessManager.OnProcessExited's own identical remarks
            // on using SafeEventInvoke here too, not a plain ?.Invoke.
            SafeEventInvoke.Invoke(BeforeStopped, vmId, nameof(BeforeStopped));
            running.State = RiscvEmuRunState.Stopped;
            _running.Remove(vmId);
            try { running.ConsoleClient?.Dispose(); } catch (Exception) { }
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
    /// mirrors VmProcessManager.TryReattach, including its console
    /// reconnect: riscv-emu's --console-port listener (#71/#72's PR (c))
    /// is a plain TCP socket, kept listening regardless of who - or
    /// whether anyone - is connected, exactly like QEMU's own console
    /// chardev, so a LATER app instance can open its own fresh client
    /// connection to the same port the same way. Before this, this
    /// engine talked to the guest over the original process's own stdio
    /// pipes, which belonged to the app instance that originally called
    /// Process.Start and could never be recovered after the fact -
    /// ConsoleAvailability.NoLiveConsole (removed) used to report that
    /// gap; there is nothing left for it to report now.</summary>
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

        // fix/qmp-reattach-ui-deadlock (2027-01-01): see
        // VmProcessManager.TryReattach's own remarks for the real,
        // reproduced UI-thread hang this avoids - this engine has no QMP
        // at all, so the specific unbounded GetAwaiter().GetResult() that
        // caused that hang never existed here, but the console TCP
        // Connect below is still a synchronous network wait that used to
        // block whatever thread called TryReattach (the UI thread, during
        // MainWindow's own constructor) for up to its own 2s timeout on
        // every single reattach - moved off that thread for the same
        // reason, not because this exact engine was ever seen to hang.
        var running = new RunningRiscvEmu
        {
            Process = process,
            State = RiscvEmuRunState.Running,
            LastCpuTime = process.TotalProcessorTime,
            GdbPort = state.GdbPort,
            ConsolePort = state.ConsolePort ?? 0,
            ConsoleClient = null,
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
        running.ReattachConsoleTask = ReattachConsoleAsync(vm.Id, running, state);
        return true;
    }

    /// <summary>See IEngine.WaitForReattachConsoleAsync's own remarks.</summary>
    public async Task WaitForReattachConsoleAsync(string vmId, TimeSpan timeout)
    {
        if (!_running.TryGetValue(vmId, out var running) || running.ReattachConsoleTask is not { } task) return;
        try { await task.WaitAsync(timeout).ConfigureAwait(false); }
        catch (TimeoutException) { }
    }

    /// <summary>Same timeout VmProcessManager.ReattachConsoleAsync uses for
    /// its own console Connect - see its own remarks.</summary>
    private static readonly TimeSpan ReattachConnectTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Confirms (or gives up on) a reattached VM's own console,
    /// entirely off whatever thread called TryReattach - see
    /// VmProcessManager.ReattachConsoleAsync's own remarks (this engine
    /// has no QMP chardev-accept step to confirm, only the plain TCP
    /// Connect below). Never throws; on any failure or timeout, `running`
    /// simply keeps ConsoleClient == null (this Environment stays
    /// Running, console unavailable - Stop/Force Stop/live status are
    /// unaffected) and a WARNING is logged so that degraded state is
    /// visible instead of looking identical to a console that was simply
    /// never requested. state.ConsolePort is only ever null for a VM
    /// whose RuntimeState was written before this feature existed and is
    /// still running across the upgrade - degrades to no live console for
    /// that one in-flight run, not a crash.</summary>
    private async Task ReattachConsoleAsync(string vmId, RunningRiscvEmu running, RuntimeState state)
    {
        if (state.ConsolePort is not { } consolePort) return;

        TcpClient? consoleClient = null;
        try
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, consolePort).WaitAsync(ReattachConnectTimeout).ConfigureAwait(false);
            if (client.Connected) consoleClient = client; else client.Dispose();
        }
        catch (Exception)
        {
            // No console output after reattach is not fatal - Stop/
            // Force Stop/live status all still work regardless; the
            // user can still restart the Environment to get a live
            // console. Logged below either way.
        }

        if (!_running.TryGetValue(vmId, out var current) || !ReferenceEquals(current, running))
        {
            consoleClient?.Dispose();
            return;
        }

        if (consoleClient != null)
        {
            running.ConsoleClient = consoleClient;
            running.ConsolePumpTask = PumpAsync(vmId, consoleClient.GetStream());
        }
        else
        {
            EngineLogService.AppendLine(vmId,
                "WARNING: could not confirm this VM's own console after reattaching to it " +
                "(riscv-emu's console socket did not accept a connection within the reattach " +
                "timeout) - this Environment is shown as Running, but its console may not be " +
                "live; Stop then Power On again if you need a working console.");
        }
        StateChanged?.Invoke();
    }

    /// <summary>Returns the total byte count actually dispatched through
    /// OutputReceived - mirrors VmProcessManager.PumpAsync exactly (same
    /// signature, same logging), now that this reads ConsoleClient's own
    /// socket stream rather than a stdio pipe.</summary>
    private async Task<long> PumpAsync(string vmId, Stream stream)
    {
        var buffer = new byte[4096];
        long totalBytes = 0;
        try
        {
            while (true)
            {
                var n = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                if (n <= 0)
                {
                    EngineLogService.AppendLine(vmId, $"RiscvEmuProcessManager.PumpAsync: console pump ended cleanly (ReadAsync returned {n}, EOF) after {totalBytes} byte(s) total.");
                    break;
                }
                totalBytes += n;
                var chunk = new byte[n];
                Buffer.BlockCopy(buffer, 0, chunk, 0, n);
                OutputReceived?.Invoke(vmId, chunk);
            }
        }
        catch (Exception ex)
        {
            // The socket going away just means the process exited (or the
            // connection dropped) - OnProcessExited (wired to
            // Process.Exited) is the source of truth for the former; a
            // later TryReattach picks the latter back up. Logged (unlike
            // the old stdio-pipe version's silent catch) since a dropped
            // socket is no longer always-benign the way EOF-from-exit is -
            // see VmProcessManager.PumpAsync's own identical reasoning.
            EngineLogService.AppendLine(vmId, $"RiscvEmuProcessManager.PumpAsync: console pump ended after {totalBytes} byte(s) total ({ex.GetType().Name}: {ex.Message}).");
        }
        return totalBytes;
    }

    /// <summary>stderr carries only riscv-emu's own text (never guest UART
    /// bytes - those come exclusively through ConsolePumpTask's own
    /// --console-port socket, see Start's own remarks), so this reads it
    /// as text, not raw bytes. Mirrors VmProcessManager's own stderr
    /// handling exactly (#50): stderr NEVER reaches OutputReceived/the
    /// Console tab, full stop - it was the source of a real, repeated bug
    /// otherwise (confirmed directly, three times, most recently
    /// 2026-12-28: a GDB lifecycle line spliced mid-word into the guest's
    /// own output, "hello" becoming "h" + the diagnostic line + "ello",
    /// because PumpAsync's console pump and this stderr pump are two
    /// independent, unsynchronized writers into the same event with no
    /// ordering between them at all - see vision/NEXT.md's "UART
    /// interleaving" entry). Every line instead goes to one of: the
    /// machine-readable "riscv-emu: stats ..." sample (src/main.c),
    /// parsed and raised as StatsReceived, not logged at all; the older,
    /// purely human-readable "riscv-emu: NNN insns, ... pc=..." progress
    /// line printed right next to it (same numbers, redundant - dropped
    /// entirely, logged nowhere); a GDB stub lifecycle line (IsGdbWaitLine/
    /// IsGdbConnectedLine/IsGdbRunningCanAttachLine/
    /// IsGdbAttachedWhileRunningLine/IsGdbDetachedLine/
    /// IsGdbEmptyConnectionLine), which also updates _gdbStatusText
    /// (GetGdbStatusText) - the UI's own banner above the Console tab
    /// (MainWindow.RefreshConsoleTab/ConsoleWindow.RefreshState) - so a
    /// GDB-blocked guest is still explained without ever writing into the
    /// shared console buffer; or, for everything else (an "unknown
    /// option", a bad --kernel/--disk path's own perror() line, the
    /// instruction-limit-reached notice, --console-port's own listener-
    /// ready/client-connected/disconnected notices, and any future/
    /// unrecognized stderr text alike - there is no longer any allowlist
    /// distinguishing these from one another, since none of them can ever
    /// reach OutputReceived any more regardless), both EngineLogService
    /// (always-available history) and running.Stderr (the bounded tail
    /// Start's own premature-exit StartResult reads - see its remarks) -
    /// this is the one remaining place a bad path's real OS error text
    /// (e.g. "No such file or directory") still surfaces to the user, via
    /// Recent Tasks' own Failed message, not the Console tab.</summary>
    private async Task ReadStderrAsync(string vmId, StreamReader reader, RunningRiscvEmu running)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                var stats = TryParseStats(line);
                if (stats is { } s) { StatsReceived?.Invoke(vmId, s); continue; }
                if (IsNoisyProgressLine(line)) continue;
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
                running.Stderr.Append(line);
                EngineLogService.AppendLine(vmId, line);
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

    /// <summary>A GDB wait is an ongoing state that needs explaining, not a
    /// one-off fact. Originally (2026-12-19) this also stayed visible
    /// directly in the Console tab, on top of the log, so a silently-
    /// blocked guest was never a mystery; since 2026-12-28 that
    /// explanation lives in the GetGdbStatusText banner instead (see
    /// ReadStderrAsync's own remarks) - still goes to the log and still
    /// drives IEngine.IsWaitingForDebugger, just no longer written into the
    /// Console tab's own shared buffer (now true of every stderr line,
    /// not just this one - see ReadStderrAsync's own remarks).</summary>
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
