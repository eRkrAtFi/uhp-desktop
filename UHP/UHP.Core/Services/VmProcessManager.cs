using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using UHP.Core.Models;

// fix/last-run-before-stopped's own regression test needs direct access to
// VmProcessManager/RiscvEmuProcessManager's internal TestDelayAfterFlip seam
// (see OnProcessExited's own remarks on it) - internal, not public, so
// nothing outside a deliberate test can ever set it.
[assembly: InternalsVisibleTo("UHP.SelfTest")]

namespace UHP.Core.Services;

public enum VmRunState { Stopped, Starting, Running, Stopping }

/// <summary>One VM this process has launched: the OS process plus the QMP
/// channel used to talk to it.</summary>
public class RunningVm
{
    public required Process Process { get; init; }
    public required int QmpPort { get; init; }
    public VmRunState State { get; set; } = VmRunState.Starting;

    /// <summary>True when this VM was started with Display == "console" -
    /// its guest serial console is reachable over ConsolePort (a local TCP
    /// chardev socket QEMU itself hosts), not the process's own stdio
    /// pipes any more. <see cref="VmProcessManager.SendInput"/> and the
    /// output pump loop are meaningful for it exactly when ConsoleClient
    /// is actually connected - see BuildArguments's own remarks for why
    /// this moved off stdio redirection entirely (a real, reproducible
    /// Windows-specific bug, not a style preference), and TryReattach for
    /// why a TCP socket - unlike a pipe, which belonged to the app
    /// instance that originally started this process and is gone once
    /// that instance restarts - can be reconnected by a LATER app
    /// instance too.</summary>
    public bool ConsoleMode { get; init; }

    /// <summary>The local TCP port QEMU's console chardev listens on, set
    /// whenever ConsoleMode is true (independent of whether anyone is
    /// connected right now - QEMU's own "server=on,wait=off" keeps
    /// listening regardless). Null otherwise.</summary>
    public int? ConsolePort { get; init; }

    /// <summary>The actual live connection to ConsolePort, or null before
    /// the first connect attempt or after it drops. Mutable (not init-only):
    /// TryReattach replaces this wholesale with a freshly connected client
    /// rather than ever reusing one from a previous app instance.</summary>
    public TcpClient? ConsoleClient { get; set; }

    /// <summary>The fire-and-forget PumpAsync loop reading ConsoleClient's
    /// own stream, if one was started - OnProcessExited awaits this
    /// (bounded) before disposing ConsoleClient, so a guest's own final
    /// console bytes (already sitting in the OS receive buffer the
    /// instant the process exits) get read and dispatched through
    /// OutputReceived first, instead of being silently discarded by an
    /// immediate Dispose racing against PumpAsync's own pending
    /// ReadAsync.</summary>
    public Task<long>? ConsolePumpTask { get; set; }

    /// <summary>Set by TryReattach only, to the background ReattachConsoleAsync
    /// task it kicked off without waiting for - see that method's own
    /// remarks. Null for a VM this instance started fresh (StartAsync has
    /// nothing comparable to wait for: it already confirms the console/QMP
    /// channel itself before ever returning). WaitForReattachConsoleAsync
    /// is the only reader.</summary>
    public Task? ReattachConsoleTask { get; set; }

    /// <summary>True once this RunningVm was reconnected via TryReattach
    /// rather than started fresh by this app instance - TryReattach
    /// starts its own fresh WatchForGuestShutdownAsync for it either way,
    /// since the original app instance's own watcher (if any) is long
    /// gone by the time a reattach happens.</summary>
    public bool WasReattached { get; set; }

    /// <summary>Set when this VM was started with Display == "vnc" - QEMU
    /// was given "-display none -vnc 127.0.0.1:&lt;port - 5900&gt;" instead of
    /// opening its own gtk/sdl window, so closing a window can never stop
    /// it (there isn't one): connect any VNC client to this port to see
    /// its screen, same decoupling Display == "console" already gives a
    /// text console, just for a graphical one and without an in-app
    /// viewer yet.</summary>
    public int? VncPort { get; init; }

    /// <summary>Set when this VM was started with Debug.GdbEnabled -
    /// the actual resolved port (Debug.GdbPort's own value, or a freshly
    /// picked free one if that was 0) a GDB client can attach to on
    /// 127.0.0.1. See VmProcessManager.GetGdbEndpoint.</summary>
    public int? GdbPort { get; init; }

    /// <summary>True when this VM's Firmware.UefiProfile is set (see
    /// VmProcessManager.HasUefiProfile) - SendInput uses this to switch
    /// from "forward everything" to an allowlist: only Up/Down/Left/Right
    /// (confirmed working) and a lone, unmodified Esc pass through
    /// unchanged; every other escape sequence (Delete, Home, End, Insert,
    /// PgUp/PgDn, F-keys, Alt+key - anything xterm.js encodes starting
    /// with ESC) is dropped outright, and Backspace (0x7F, as xterm.js
    /// sends it) is rewritten to 0x08 before forwarding. See
    /// VmProcessManager.AllowedUefiEscapeSequences and SendInput's own
    /// remarks for why an allowlist, not a blocklist of the ones we
    /// happen to know about: Insert (ESC[2~) was not on the original
    /// Delete/Home/End blocklist and reached the guest unfiltered,
    /// reproducing the exact same line-cancelling bug those three were
    /// added to fix in the first place. True list of sequences this
    /// project's own OVMF build's console terminal type (VT-UTF8) does
    /// not support at all: Delete (ESC[3~), Home (ESC[H / ESC[1~), End
    /// (ESC[F / ESC[4~), Insert (ESC[2~), and - by construction - every
    /// other escape sequence nobody has specifically verified works.
    /// Sending any of them does not just fail silently - the lone ESC byte
    /// that starts each one is itself treated as "cancel the current input
    /// line" by the UEFI Shell's own line editor, so the bytes after it
    /// land as literal typed text on a now-blank line, destroying
    /// whatever the user had already typed. Confirmed directly against
    /// an isolated raw-QEMU-socket test rig (bypassing xterm.js/WebView2
    /// entirely) in every scenario tried, both sent in one write and
    /// paced exactly like SendPacedAsync below (1 byte/4ms) - this is a
    /// firmware terminal-type limitation, not a timing artifact. Arrow
    /// keys were confirmed working correctly in the same tests and are
    /// deliberately left untouched here. Backspace is NOT - an earlier
    /// pass through this same test rig concluded "both 0x7F and 0x08
    /// work", which a later manual GUI test against the real app showed
    /// was wrong: OVMF's VT-UTF8 takes xterm.js's own 0x7F as a forward
    /// Delete, not Backspace - it erases nothing at the end of a line,
    /// and after moving left with an arrow key it erases the character
    /// AHEAD of the cursor instead of behind it. SendInput rewrites it to
    /// 0x08 for a UEFI-profiled VM specifically because of this.</summary>
    public bool IsUefiProfile { get; init; }

    /// <summary>Previous CPU-time sample, for turning Process.TotalProcessorTime
    /// (a monotonically increasing total) into a live percent - see
    /// VmProcessManager.GetResourceUsage.</summary>
    public TimeSpan LastCpuTime { get; set; }
    public DateTime LastSampleTime { get; set; } = DateTime.UtcNow;

    /// <summary>Serializes SendInput's own writes to this VM's stdin - see
    /// SendInput's own remarks for why this exists. Guarded by
    /// WriteChainLock, not accessed directly.</summary>
    public Task WriteChain = Task.CompletedTask;
    public readonly object WriteChainLock = new();

    /// <summary>Bounded tail of this run's own QEMU stderr, drained
    /// continuously by the pump loop StartAsync starts right after
    /// BreakawayProcessLauncher.Start returns (see StartAsync's own remarks
    /// on RedirectStandardError for why this must always be actively
    /// drained, never left to accumulate in the OS pipe buffer unread).
    /// Only ever consulted if this run fails to come up, so a returned
    /// StartResult.Message can say why QEMU exited instead of just the bare
    /// exit code.</summary>
    public BoundedTextBuffer Stderr { get; } = new();

    /// <summary>The fire-and-forget loop reading the stderr StreamReader
    /// BreakawayProcessLauncher.Start returned, into Stderr above - a
    /// Process obtained via Process.GetProcessById (which is what that
    /// launcher hands back, since it creates the child itself via raw
    /// CreateProcessW rather than Process.Start) has no working
    /// StandardError/BeginErrorReadLine of its own, so this replaces that
    /// mechanism rather than reusing it. Not awaited anywhere today -
    /// kept only so a future caller has it available, same as
    /// RiscvEmuProcessManager's own StderrPumpTask.</summary>
    public Task? StderrPumpTask { get; set; }
}

/// <summary>A fixed-capacity tail of the most recent lines appended -
/// older lines are dropped, never grows unbounded. Thread-safe: appended
/// from a stderr pump loop's own task, read from StartAsync's own async
/// continuation.</summary>
public sealed class BoundedTextBuffer
{
    private const int MaxLines = 50;
    private readonly object _lock = new();
    private readonly Queue<string> _lines = new();

    public void Append(string? line)
    {
        if (line == null) return;
        lock (_lock)
        {
            _lines.Enqueue(line);
            while (_lines.Count > MaxLines) _lines.Dequeue();
        }
    }

    public string Tail()
    {
        lock (_lock) return string.Join(Environment.NewLine, _lines);
    }
}

/// <summary>
/// Turns an <see cref="EnvironmentConfig"/> into a qemu-system-&lt;arch&gt;.exe
/// process and keeps track of every one this app instance started. QEMU is
/// the actual virtualization engine here; this class only ever builds its
/// command line, launches it, and talks to it over QMP (see
/// <see cref="QmpClient"/>) - it does not emulate anything itself.
/// </summary>
public class VmProcessManager : IEngine
{
    private readonly Dictionary<string, RunningVm> _running = new();

    /// <summary>Set in OnProcessExited, from the real Process object still
    /// available there (before it is disposed) - the one place an exit
    /// code already existed (see StartAsync's own "Started and already
    /// exited" check) but was previously only ever embedded in a message
    /// string instead of surfaced structurally. See GetLastExitCode.</summary>
    private readonly Dictionary<string, int> _lastExitCode = new();

    public event Action? StateChanged;

    // --- IEngine (vision/VISION.md roadmap item 1) - additive: every
    // member below is new surface for VmService to reach this engine
    // through without branching on EnvironmentConfig.EngineId itself.
    // Nothing already public above changes signature or behavior. ---

    public string Id => "Qemu";
    public string DisplayName => "QEMU";

    public EngineCapabilities Capabilities { get; } = new(
        SupportsMultipleDisplayModes: true,
        SupportsDisk: true,
        SupportsCdrom: true,
        SupportsKernelBoot: false,
        SupportsMachineType: true,
        SupportsFirmware: true,
        SupportsNetwork: true,
        SupportsSmp: true,
        SupportsGuestDetail: true,
        SupportsSpeedMetric: false,
        SupportsBareMetalElf: true,
        SupportsUefi: true,
        SupportsSnapshots: true);

    public bool CanHandle(EnvironmentConfig env) => env.EngineId == Id;

    public EnvironmentConfig CreateDraft() => new() { EngineId = Id };

    public IReadOnlyList<string> ListArchitectures(AppSettings settings) => QemuLocator.ListArchitectures(settings.QemuDir);

    /// <summary>EnvironmentCount is always 0 here - VmService fills that
    /// in itself afterward (see IEngine.GetInstallStatusAsync's own
    /// remarks), since only it has the loaded Environment list this
    /// engine itself never sees.</summary>
    public async Task<EngineStatusInfo> GetInstallStatusAsync(AppSettings settings)
    {
        var archs = QemuLocator.ListArchitectures(settings.QemuDir);
        if (archs.Count == 0)
            return new EngineStatusInfo(Id, DisplayName, settings.QemuDir, EngineStatus.NotFound, null, archs, 0);

        var version = await QemuLocator.GetVersionAsync(settings.QemuDir).ConfigureAwait(false);
        var status = version == null ? EngineStatus.Error : EngineStatus.Found;
        return new EngineStatusInfo(Id, DisplayName, settings.QemuDir, status, version, archs, 0);
    }

    /// <summary>Architectures QEMU ships with no default machine type at
    /// all (qemu-system-* simply refuses to start with none given) and
    /// the "virt" machine type is the usual choice for - what the old,
    /// per-window VmEditWindow's own ArchHints dictionary used to offer
    /// by hand before the schema-driven EnvironmentEditWindow replaced it
    /// (see Platform.MachineType's own FieldDependency below, which is
    /// what restores this behavior generically through the schema
    /// instead).</summary>
    private static readonly Dictionary<string, (string MachineType, string Hint)> ArchMachineTypeHints =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["aarch64"] = ("virt", "ARM64 has no default machine type - \"virt\" is QEMU's standard one. You'll also need a firmware image (e.g. an edk2 AAVMF \"QEMU_EFI.fd\" build) unless booting a kernel directly via Workload's own Kernel Image field."),
            ["arm"] = ("virt", "32-bit ARM has no default machine type - \"virt\" is QEMU's standard one."),
            ["riscv64"] = ("virt", "RISC-V has no default machine type - \"virt\" is QEMU's standard one. You'll also need OpenSBI firmware unless booting a kernel directly via Workload's own Kernel Image field."),
            ["riscv32"] = ("virt", "RISC-V has no default machine type - \"virt\" is QEMU's standard one."),
        };

    private static bool IsLinuxKernel(EnvironmentConfig e) => e.Workload.Kind == WorkloadKind.LinuxKernel;
    private static bool IsBareMetalElf(EnvironmentConfig e) => e.Workload.Kind == WorkloadKind.BareMetalElf;
    private static bool IsUefiApplication(EnvironmentConfig e) => e.Workload.Kind == WorkloadKind.UefiApplication;
    private static bool HasUefiProfile(EnvironmentConfig e) => !string.IsNullOrWhiteSpace(e.Firmware.UefiProfile);

    public IReadOnlyList<ConfigField> GetConfigSchema() => new List<ConfigField>
    {
        new() { Key = "Platform.Architecture", Label = "Architecture", Type = FieldType.Choice, Group = "Platform",
            Get = e => e.Platform.Architecture, Set = (e, v) => e.Platform.Architecture = (string)v!, Required = true },
        new() { Key = "Platform.MachineType", Label = "Machine type", Type = FieldType.Text, Group = "Platform",
            Get = e => e.Platform.MachineType, Set = (e, v) => e.Platform.MachineType = (string)v!,
            Hint = "QEMU's -M/-machine value, e.g. \"virt\". Empty lets QEMU pick its own default - several architectures (aarch64/arm/riscv*) have none and need this set explicitly.",
            // Checked IN ADDITION to DependsOn.IsRequired below (see
            // ConfigField.RequiredWhen's own remarks) - OVMF needs "q35"
            // specifically, independent of whatever Architecture alone
            // would otherwise suggest/require.
            RequiredWhen = HasUefiProfile,
            DependsOn = new FieldDependency
            {
                OnKey = "Platform.Architecture",
                SuggestedDefault = arch => ArchMachineTypeHints.TryGetValue(arch as string ?? "", out var h) ? h.MachineType : null,
                IsRequired = arch => ArchMachineTypeHints.ContainsKey(arch as string ?? ""),
                Hint = arch => ArchMachineTypeHints.TryGetValue(arch as string ?? "", out var h) ? h.Hint : null,
            } },
        new() { Key = "Platform.MemoryMB", Label = "Memory (MB)", Type = FieldType.Int, Group = "Platform",
            Get = e => e.Platform.MemoryMB, Set = (e, v) => e.Platform.MemoryMB = (int)v!, Required = true,
            Validate = v => (int)v! >= 16 ? null : "Memory must be a number of MB, at least 16." },
        new() { Key = "Platform.CpuCores", Label = "CPU cores", Type = FieldType.Int, Group = "Platform",
            Get = e => e.Platform.CpuCores, Set = (e, v) => e.Platform.CpuCores = (int)v!, Required = true,
            Validate = v => (int)v! >= 1 ? null : "CPU cores must be a positive whole number." },
        new() { Key = "Platform.Accelerator", Label = "Accelerator", Type = FieldType.Choice, Group = "Platform",
            Get = e => e.Platform.Accelerator, Set = (e, v) => e.Platform.Accelerator = (string)v!,
            Choices = new[] { "tcg", "whpx" },
            Hint = "tcg (software, always works) or whpx (hardware, needs Windows Hypervisor Platform)." },
        new() { Key = "Platform.NetworkMode", Label = "Network", Type = FieldType.Choice, Group = "Platform",
            Get = e => e.Platform.NetworkMode, Set = (e, v) => e.Platform.NetworkMode = (string)v!,
            Choices = new[] { "user", "none" } },
        new() { Key = "Firmware.FirmwarePath", Label = "Firmware / BIOS", Type = FieldType.FilePath, Group = "Firmware",
            Get = e => e.Firmware.FirmwarePath, Set = (e, v) => e.Firmware.FirmwarePath = (string)v!,
            FileFilter = "Firmware/BIOS images (*.fd;*.bin;*.rom;*.elf)|*.fd;*.bin;*.rom;*.elf|All files (*.*)|*.*",
            Hint = "Ignored whenever UEFI profile below is set - OVMF boots from UEFI code/vars below instead, not a plain -bios image." },
        new() { Key = "Firmware.UefiProfile", Label = "UEFI profile", Type = FieldType.Choice, Group = "Firmware",
            Get = e => e.Firmware.UefiProfile, Set = (e, v) => e.Firmware.UefiProfile = (string)v!,
            Choices = new[] { "", "OVMF", "OVMF-SecureBoot" },
            Hint = "\"\" = no UEFI (Firmware / BIOS above applies instead). OVMF needs Architecture = x86_64 and Machine type = q35 - starting refuses any other combination." },
        new() { Key = "Firmware.UefiCodePath", Label = "UEFI code (OVMF_CODE.fd)", Type = FieldType.FilePath, Group = "Firmware",
            Get = e => e.Firmware.UefiCodePath, Set = (e, v) => e.Firmware.UefiCodePath = (string)v!,
            FileFilter = "OVMF code (*.fd)|*.fd|All files (*.*)|*.*",
            Hint = "Mounted read-only. Only meaningful when UEFI profile is set.",
            RequiredWhen = HasUefiProfile },
        new() { Key = "Firmware.UefiVarsTemplatePath", Label = "UEFI vars template (OVMF_VARS.fd)", Type = FieldType.FilePath, Group = "Firmware",
            Get = e => e.Firmware.UefiVarsTemplatePath, Set = (e, v) => e.Firmware.UefiVarsTemplatePath = (string)v!,
            FileFilter = "OVMF vars (*.fd)|*.fd|All files (*.*)|*.*",
            Hint = "Copied once into this Environment's own NVRAM file the first time it starts, then left alone - use \"Reset UEFI variables\" to copy it again. Only meaningful when UEFI profile is set.",
            RequiredWhen = HasUefiProfile },
        new() { Key = "Workload.DiskPath", Label = "Disk image", Type = FieldType.FilePath, Group = "Workload",
            Get = e => e.Workload.DiskPath, Set = (e, v) => e.Workload.DiskPath = (string)v!,
            FileFilter = "Disk images (*.qcow2;*.img;*.raw;*.vmdk;*.vdi;*.vhdx)|*.qcow2;*.img;*.raw;*.vmdk;*.vdi;*.vhdx|All files (*.*)|*.*" },
        new() { Key = "Workload.CdromPath", Label = "CD-ROM / ISO", Type = FieldType.FilePath, Group = "Workload",
            Get = e => e.Workload.CdromPath, Set = (e, v) => e.Workload.CdromPath = (string)v!,
            FileFilter = "ISO images (*.iso)|*.iso|All files (*.*)|*.*" },
        new() { Key = "Workload.BootOrder", Label = "Boot order", Type = FieldType.Text, Group = "Workload",
            Get = e => e.Workload.BootOrder, Set = (e, v) => e.Workload.BootOrder = (string)v!,
            Hint = "c = disk first, d = CD-ROM first, n = network" },
        new() { Key = "Workload.KernelPath", Label = "Kernel Image", Type = FieldType.FilePath, Group = "Workload",
            Get = e => e.Workload.KernelPath, Set = (e, v) => e.Workload.KernelPath = (string)v!,
            FileFilter = "Linux kernel image (*.bin;*.elf;vmlinuz*;*.img)|*.bin;*.elf;vmlinuz*;*.img|All files (*.*)|*.*",
            Hint = "Boots this kernel directly via -kernel, bypassing firmware/bootloader. Leave empty to boot normally from Disk image/CD-ROM instead.",
            VisibleWhen = IsLinuxKernel },
        new() { Key = "Workload.InitrdPath", Label = "Initrd / initramfs", Type = FieldType.FilePath, Group = "Workload",
            Get = e => e.Workload.InitrdPath, Set = (e, v) => e.Workload.InitrdPath = (string)v!,
            FileFilter = "Initramfs (*.cpio.gz;*.cpio;*.img;*.gz)|*.cpio.gz;*.cpio;*.img;*.gz|All files (*.*)|*.*",
            VisibleWhen = IsLinuxKernel },
        new() { Key = "Workload.KernelCmdline", Label = "Kernel command line", Type = FieldType.Text, Group = "Workload",
            Get = e => e.Workload.KernelCmdline, Set = (e, v) => e.Workload.KernelCmdline = (string)v!,
            Hint = "Passed to the kernel via -append, e.g. \"console=ttyS0\". Only used when Kernel Image is set.",
            VisibleWhen = IsLinuxKernel },
        new() { Key = "Workload.ExtraArgs", Label = "Extra arguments", Type = FieldType.MultilineText, Group = "Workload",
            Get = e => e.Workload.ExtraArgs, Set = (e, v) => e.Workload.ExtraArgs = (string)v! },
        new() { Key = "Workload.ElfPath", Label = "Bare-metal ELF", Type = FieldType.FilePath, Group = "Workload",
            Get = e => e.Workload.ElfPath, Set = (e, v) => e.Workload.ElfPath = (string)v!,
            FileFilter = "ELF files (*.elf)|*.elf|All files (*.*)|*.*",
            Hint = "Runs this ELF directly, no kernel/firmware/bootloader at all (-bios none -kernel).",
            VisibleWhen = IsBareMetalElf, RequiredWhen = IsBareMetalElf },
        new() { Key = "Workload.EfiAppPath", Label = "UEFI application (.efi)", Type = FieldType.FilePath, Group = "Workload",
            Get = e => e.Workload.EfiAppPath, Set = (e, v) => e.Workload.EfiAppPath = (string)v!,
            FileFilter = "EFI applications (*.efi)|*.efi|All files (*.*)|*.*",
            Hint = "Exposed to OVMF as EFI/BOOT/BOOTX64.EFI on a small virtual FAT disk, so it auto-boots. Leave empty to land in the UEFI Shell instead - also a valid Environment.",
            VisibleWhen = IsUefiApplication },
        new() { Key = "Debug.Display", Label = "Display backend", Type = FieldType.Choice, Group = "Debug",
            Get = e => e.Debug.Display, Set = (e, v) => e.Debug.Display = (string)v!,
            Choices = new[] { "gtk", "sdl", "console", "vnc" } },
        new() { Key = "Debug.EnterSends", Label = "Enter sends", Type = FieldType.Choice, Group = "Debug",
            Get = e => e.Debug.EnterSends, Set = (e, v) => e.Debug.EnterSends = (string)v!,
            Choices = new[] { "CR", "LF", "CRLF" },
            Hint = "Only matters with Display set to \"console\". Change this only if Enter in the console does not submit a line - most guests need no change." },
        new() { Key = "Debug.ConvertLfToCrlf", Label = "Treat LF as CRLF", Type = FieldType.Bool, Group = "Debug",
            Get = e => e.Debug.ConvertLfToCrlf, Set = (e, v) => e.Debug.ConvertLfToCrlf = (bool)v!,
            Hint = "Only matters with Display set to \"console\". Turn this on if the guest's own console output staircases (each line starting further right than the last) - its UART has no real line discipline and only ever sends a bare line feed, never a carriage return." },
        new() { Key = "Debug.GdbEnabled", Label = "GDB stub", Type = FieldType.Bool, Group = "Debug",
            Get = e => e.Debug.GdbEnabled, Set = (e, v) => e.Debug.GdbEnabled = (bool)v!,
            Hint = "Serve a GDB Remote Serial Protocol stub on 127.0.0.1 (loopback only) - attach with lldb/gdb's own 'gdb-remote'/'target remote'." },
        new() { Key = "Debug.GdbPort", Label = "GDB port", Type = FieldType.Int, Group = "Debug",
            Get = e => e.Debug.GdbPort, Set = (e, v) => e.Debug.GdbPort = (int)v!,
            Hint = "0 picks any free port automatically - only set a specific one if something else needs to know it in advance." },
        new() { Key = "Debug.GdbWaitForDebugger", Label = "Wait for debugger", Type = FieldType.Bool, Group = "Debug",
            Get = e => e.Debug.GdbWaitForDebugger, Set = (e, v) => e.Debug.GdbWaitForDebugger = (bool)v!,
            Hint = "Stop before the first instruction (like QEMU's own -S) instead of running immediately once a debugger attaches - recommended for a short program, so a breakpoint can be set before it has already finished." },
    };

    public VmState GetVmState(string vmId) => GetState(vmId) switch
    {
        VmRunState.Starting => VmState.Starting,
        VmRunState.Running => VmState.Running,
        VmRunState.Stopping => VmState.Stopping,
        _ => VmState.Stopped,
    };

    public async Task<StartResult> StartAsync(EnvironmentConfig env, AppSettings settings) =>
        await StartAsync(env, settings.QemuDir).ConfigureAwait(false);

    public async Task<ShutdownResult> ShutdownAsync(EnvironmentConfig env, AppSettings settings) =>
        await StopGracefullyAsync(env, TimeSpan.FromSeconds(Math.Max(1, settings.ShutdownTimeoutSeconds))).ConfigureAwait(false);

    /// <summary>riscv-emu has no QMP-equivalent control channel to ask -
    /// this is the one engine-specific gap IEngine's own doc comment
    /// calls out by name; here, QEMU's own answer.</summary>
    public async Task<string?> GetGuestDetailAsync(EnvironmentConfig env)
    {
        if (GetState(env.Id) != VmRunState.Running) return null;
        return await QueryGuestStatusAsync(env).ConfigureAwait(false);
    }

    public (ConsoleAvailability kind, string? detail) GetConsoleAvailability(EnvironmentConfig env)
    {
        if (!IsRunning(env.Id)) return (ConsoleAvailability.NotRunning, null);
        if (env.Debug.Display == "vnc") return (ConsoleAvailability.Vnc, GetVncEndpoint(env.Id));
        if (env.Debug.Display == "console") return (ConsoleAvailability.Stream, null);
        return (ConsoleAvailability.ExternalWindow, null);
    }

    public VmHardwareDescription GetHardwareDescription(EnvironmentConfig env)
    {
        var disk = string.IsNullOrWhiteSpace(env.Workload.DiskPath) ? "None" : env.Workload.DiskPath;
        var network = env.Platform.NetworkMode == "user" ? "User-mode NAT" : "None";
        var console = env.Debug.Display switch
        {
            "console" => "Serial (text, in this app)",
            "vnc" => "VNC (headless)",
            _ => $"{env.Debug.Display} window (QEMU's own)",
        };
        return new VmHardwareDescription(
            EngineDisplayName: DisplayName,
            Architecture: env.Platform.Architecture,
            CpuDescription: $"{env.Platform.CpuCores} core{(env.Platform.CpuCores == 1 ? "" : "s")}",
            MemoryDescription: $"{env.Platform.MemoryMB} MB",
            DiskDescription: disk,
            NetworkDescription: network,
            ConsoleDescription: console,
            AcceleratorDescription: env.Platform.Accelerator,
            SupportsGuestDetail: true,
            SupportsSpeedMetric: false,
            // Gated on NetworkMode == "user", same as BuildArguments's
            // own hostfwd wiring and VmService.GetNetworkInventory's
            // identical gate - a stale rule left over from NetworkMode
            // being switched off is dead data QEMU never reads, and
            // must not still look "active" on the Summary tab either.
            PortForwardSummaries: env.Platform.NetworkMode == "user" ? env.Platform.PortForwards.Select(DescribePortForward).ToList() : new List<string>());
    }

    /// <summary>v1.0 roadmap item 3 (#67) - one PortForward rule,
    /// formatted for the Summary tab's own copy-to-clipboard row (e.g.
    /// "SSH: localhost:2222") - the 3 well-known guest ports Classic's
    /// own presets use get their familiar name; anything else (a
    /// Developer-editor rule with a different guest port, or udp) falls
    /// back to the protocol name alone.</summary>
    internal static string DescribePortForward(PortForward rule)
    {
        var isTcp = string.Equals(rule.Protocol, "tcp", StringComparison.OrdinalIgnoreCase);
        var label = (isTcp, rule.GuestPort) switch
        {
            (true, 22) => "SSH",
            (true, 80) => "HTTP",
            (true, 3389) => "RDP",
            _ => rule.Protocol.ToUpperInvariant(),
        };
        var hostAddress = string.IsNullOrWhiteSpace(rule.HostAddress) ? "127.0.0.1" : rule.HostAddress;
        var hostDisplay = hostAddress == "127.0.0.1" ? "localhost" : hostAddress;
        return $"{label}: {hostDisplay}:{rule.HostPort}";
    }

    /// <summary>Same rule as DescribePortForward above, formatted for
    /// the Networking page's own list instead (VmService.
    /// GetNetworkInventory) - e.g. "TCP 127.0.0.1:2222 \u2192 22". No
    /// SSH/HTTP/RDP label (the Networking page has no per-row "guest
    /// port 22" context line the way the Summary tab's card does, so
    /// the guest port is spelled out directly instead).</summary>
    internal static string DescribePortForwardVerbose(PortForward rule)
    {
        var hostAddress = string.IsNullOrWhiteSpace(rule.HostAddress) ? "127.0.0.1" : rule.HostAddress;
        return $"{rule.Protocol.ToUpperInvariant()} {hostAddress}:{rule.HostPort} \u2192 {rule.GuestPort}";
    }

    /// <summary>Raised on a background thread, not the UI thread - only
    /// fires for a VM started with Display == "console" (see
    /// <see cref="RunningVm.ConsoleMode"/>); a gtk/sdl VM has its own real
    /// window and nothing to pipe here.</summary>
    public event Action<string, byte[]>? OutputReceived;
    public event Action<string>? ProcessExited;
    public event Action<string>? BeforeStopped;
    public event Action<string, string>? StartProgress;

    public VmRunState GetState(string vmId) =>
        _running.TryGetValue(vmId, out var r) ? r.State : VmRunState.Stopped;

    public bool IsRunning(string vmId) => GetState(vmId) is VmRunState.Running or VmRunState.Starting or VmRunState.Stopping;

    /// <summary>Test-only hook (UHP.SelfTest has InternalsVisibleTo) -
    /// fires with the exact argument list about to be passed to
    /// Process.Start, for every real QEMU Start this instance makes.
    /// Always null in production; never read by anything but SelfTest's
    /// own "no test ever opens a visible QEMU window" safety net (phase 1
    /// PR 2 review feedback, 2026-12-29 - the wrongMachineType fixture
    /// regression this guards against directly: a fixture's own Display
    /// field being wrong is now caught no matter which fixture gets it
    /// wrong, not just the one already found and fixed by hand).</summary>
    internal static Action<List<string>>? OnRealArgsBuilt;

    public async Task<StartResult> StartAsync(EnvironmentConfig vm, string qemuDir)
    {
        if (IsRunning(vm.Id)) return new StartResult(StartOutcome.Started, "VM is already running.");

        // Hypothesis from a past flaky NVRAM/ForceStop scenario: ForceStop
        // only requests termination (Process.Kill, see its own remarks) and
        // returns immediately, well before the OS has actually finished
        // tearing the old process down - and _running.Remove for THIS vmId
        // only happens inside OnProcessExited, which this exact
        // VmProcessManager instance's own _running dictionary already
        // guards against via the IsRunning check above. The gap this closes
        // is cross-instance: RuntimeStateStore is a plain file (see its own
        // remarks), so a DIFFERENT VmProcessManager instance for the same
        // vm.Id (a second VmService, as UHP.SelfTest's own NVRAM-persistence
        // round trip genuinely creates one per restart) has no idea the
        // first instance's process might not have fully exited yet when it
        // reaches here - its own _running dictionary never had an entry for
        // it at all. Waiting on the real OS process (not just a dictionary)
        // is what actually prevents Power On from racing the old process's
        // still-held NVRAM pflash file lock. Bounded, not indefinite (same
        // 10s precedent as OnProcessExited's own console-pump-drain wait) -
        // if the old process is somehow still alive after that, proceeding
        // anyway and letting the normal Process.Start/QEMU-own-failure path
        // (with its own exit-code-plus-stderr-tail reporting, below) surface
        // whatever is actually wrong is better than Power On refusing to
        // even try.
        await WaitForPreviousProcessToExitAsync(vm.Id).ConfigureAwait(false);

        var binary = QemuLocator.SystemBinaryFor(qemuDir, vm.Platform.Architecture);
        if (binary == null)
            return new StartResult(StartOutcome.Failed, $"No qemu-system-{vm.Platform.Architecture}.exe found in {qemuDir}.");

        // Structural check only (range, duplicates) - the cross-
        // Environment/actually-occupied-port check (VmService.
        // CheckPortForwardsBeforeStart) runs one layer up, in
        // VmService.StartAsync, before this method is ever reached - see
        // its own remarks for why that needs to be VmService, not here.
        if (ValidatePortForwards(vm.Platform.PortForwards) is { } portForwardError)
            return new StartResult(StartOutcome.Failed, portForwardError);

        var (uefiError, uefiNvramPath, uefiFatBootDir) = PrepareUefiState(vm);
        if (uefiError != null) return new StartResult(StartOutcome.Failed, uefiError);

        var qmpPort = GetFreeTcpPort();
        var consoleMode = vm.Debug.Display == "console";
        // Resolved the same no-collision way as qmpPort above - see
        // BuildArguments's own remarks for why this is a TCP chardev
        // socket now, not "-serial stdio" tied to this process's own
        // stdio pipes.
        var consolePort = consoleMode ? GetFreeTcpPort() : (int?)null;
        // VNC display numbers are host-port-minus-5900 (QEMU's own
        // convention), not a port directly - picking a free TCP port first
        // and subtracting 5900 keeps this using the same no-collision
        // mechanism as qmpPort above instead of a second, different one.
        // GetFreeTcpPort's ephemeral-range ports (comfortably above 5900 on
        // Windows) keep that subtraction positive in practice.
        var vncPort = vm.Debug.Display == "vnc" ? GetFreeTcpPort() : (int?)null;
        // Debug.GdbPort == 0 means "pick any free port", same convention
        // as vncPort above - resolved once here, at Start time, never
        // written back into the saved Environment.
        var gdbPort = vm.Debug.GdbEnabled ? (vm.Debug.GdbPort != 0 ? vm.Debug.GdbPort : GetFreeTcpPort()) : (int?)null;
        var args = BuildArguments(vm, qmpPort, vncPort, gdbPort, consolePort, uefiNvramPath, uefiFatBootDir);
        OnRealArgsBuilt?.Invoke(args);

        // Captured into RunningVm.Stderr, below - drained continuously, never
        // left to sit in the OS pipe buffer unread. That continuous draining
        // is what makes this safe even after UHP itself closes: QEMU
        // surviving UHP closing (TryReattach's whole reason to exist, see
        // its own remarks) depends on a write to this pipe never blocking
        // QEMU's own thread once nothing is reading it any more - and on
        // Windows, a write to a pipe whose read end has actually been closed
        // (what happens to this one the instant UHP's own process exits, as
        // part of ordinary OS process teardown) fails fast (ERROR_NO_DATA)
        // rather than blocking, so a redirected-but-undrained pipe is a
        // correctness risk only while a reader could still exist but isn't
        // reading - i.e. exactly the window this draining removes.
        //
        // BreakawayProcessLauncher, not a plain ProcessStartInfo/Process.Start
        // - see its own remarks (#72) for why QEMU's own process needs
        // CREATE_BREAKAWAY_FROM_JOB to survive UHP.Desktop.exe being closed
        // by whatever ambient Job Object happens to contain it, and why that
        // requires the raw CreateProcessW P/Invoke underneath it instead.
        Process process;
        BreakawayProcessLauncher.StartedProcess started;
        try
        {
            started = BreakawayProcessLauncher.Start(binary, args, qemuDir);
            process = started.Process;
        }
        catch (Exception ex)
        {
            return new StartResult(StartOutcome.Failed, $"Failed to start QEMU: {ex.Message}");
        }
        if (!started.BreakawaySucceeded)
            EngineLogService.AppendLine(vm.Id, $"WARNING: {started.BreakawayDeniedReason}");

        var running = new RunningVm { Process = process, QmpPort = qmpPort, State = VmRunState.Starting, ConsoleMode = consoleMode, ConsolePort = consolePort, VncPort = vncPort, GdbPort = gdbPort, IsUefiProfile = HasUefiProfile(vm) };
        _running[vm.Id] = running;
        process.Exited += (_, _) => OnProcessExited(vm.Id);
        process.EnableRaisingEvents = true;
        running.StderrPumpTask = PumpStderrAsync(started.StandardError, running.Stderr);
        StartProgress?.Invoke(vm.Id, "Starting... waiting for QEMU");

        // fix/selftest-stability: this vmId's own GetState() just became
        // non-default (Stopped -> Starting) - notify now, not only once
        // Running (below) or Stopped (OnProcessExited) is reached. Without
        // this, a guest that runs to completion well inside this method's
        // own QMP/cont dance (the bare-metal-ELF "short-lived VM" case)
        // never had ANY StateChanged firing for this vmId before
        // OnProcessExited's own, which is also the first time
        // VmService.DetectUnexpectedStop ever saw this vmId at all - its
        // own _lastKnownState.TryGetValue defaults an unseen vmId to
        // Stopped, so that first (and only) observation looked like
        // "already stopped, nothing changed" and the "Ran to completion"
        // row was silently dropped - see vision/NEXT.md's own "stop during
        // Power On" entry for the full trace. RiscvEmuProcessManager.StartAsync
        // already fires StateChanged at the equivalent point (right after
        // its own _running[vm.Id] = running) - this mirrors that, closing
        // the one real gap between the two engines' own event wiring.
        StateChanged?.Invoke();

        // So a later app restart can tell this VM is still running instead
        // of reporting it Stopped just because this app's own in-memory
        // _running dictionary was lost - see ARCHITECTURE_AUDIT.md's
        // Critical Risk #1 and TryReattach below.
        RuntimeStateStore.Save(vm.Id, new RuntimeState
        {
            Pid = process.Id,
            ProcessName = process.ProcessName,
            StartedUtc = process.StartTime.ToUniversalTime(),
            QmpPort = qmpPort,
            VncPort = vncPort,
            GdbPort = gdbPort,
            ConsolePort = consolePort,
        });

        // The console chardev is "server=on,wait=off" (BuildArguments's
        // own remarks), which - per its own semantics - discards anything
        // the guest writes before a client is actually attached, rather
        // than buffering it. This client's own ConnectAsync returning
        // successfully (below) only proves the OS completed the TCP
        // handshake and queued the connection in QEMU's own listen
        // backlog - it does NOT prove QEMU's own event loop has gotten
        // around to calling accept() and wiring the new fd into its
        // chardev backend yet. Confirmed directly, on real CI, not just
        // guessed: logging timestamps here showed "cont" (below) being
        // sent only ~1-2ms after this client's own connect, every single
        // run - a margin a loaded CI runner's own scheduling could
        // plausibly not clear before "cont" resumed a guest fast enough
        // to write all its output and exit, with that output then
        // silently dropped (matched a real, otherwise-unexplained
        // failure: UHP.SelfTest's own 5-consecutive-runs bare-metal-ELF
        // check lost 1/5 runs' worth of live console output entirely,
        // with every C#-side pump/connect step reporting fast and clean -
        // nothing on this side was slow). The actual fix - confirming
        // via QMP's own query-chardev that QEMU's side has accepted the
        // connection before "cont" is ever sent - is below, right after
        // the QMP connection comes up. Timestamps kept (not just removed
        // once the fix landed) so a regression here would show up as
        // hard numbers again, not silence.
        var startupSw = Stopwatch.StartNew();

        if (consolePort.HasValue)
        {
            // QEMU needs a brief moment to open this listener too - same
            // retry budget as QMP below. Connects exactly once here, at
            // Start; TryReattach does the same thing again later for a VM
            // this app instance did not itself start.
            running.ConsoleClient = await ConnectConsoleSocketWithRetryAsync(consolePort.Value, process).ConfigureAwait(false);
            EngineLogService.AppendLine(vm.Id, $"VmProcessManager.StartAsync: console {(running.ConsoleClient != null ? "connected" : "failed to connect")} {startupSw.ElapsedMilliseconds} ms after Process.Start.");
            if (running.ConsoleClient != null)
                // Guest serial bytes - not necessarily valid UTF-8 - read
                // as a byte stream rather than through a text StreamReader,
                // same as RiscvEmuProcessManager's own pump. Task kept
                // (not fire-and-forget) - OnProcessExited awaits it, see
                // RunningVm.ConsolePumpTask's own remarks.
                running.ConsolePumpTask = PumpAsync(vm.Id, running.ConsoleClient.GetStream());
        }

        var vncSuffix = vncPort.HasValue ? $" VNC: 127.0.0.1:{vncPort} - connect with any VNC client; closing that client (or never opening one) does not stop the VM." : "";

        // Only meaningful once the VM is actually confirmed running, below -
        // not folded into vncSuffix, which DescribeStartFailure's own call
        // sites also use for a run that never got this far at all.
        var breakawaySuffix = started.BreakawaySucceeded ? "" :
            " WARNING: this VM will NOT survive UHP being closed (Job Object breakaway was denied - see this VM's own log).";

        // QEMU needs a brief moment to open its QMP listener after the
        // process starts; poll instead of guessing a fixed delay. The
        // guest's own vCPU cannot run yet (-S, above) - it is simply not
        // possible for this to lose a race against guest completion any
        // more, so a QMP connection that still never comes up within this
        // budget means QEMU itself is genuinely broken, not "fine but
        // slow": it must not be left sitting paused forever on a channel
        // nothing can ever use to resume or control it.
        var qmp = await ConnectQmpWithRetryAsync(qmpPort, process).ConfigureAwait(false);
        if (qmp == null)
            return DescribeStartFailure(process, running.Stderr, "QEMU's QMP control channel never came up, so the guest was never resumed", vncSuffix);

        // Confirm QEMU's own side has actually accepted the console
        // connection - not just this client's own ConnectAsync succeeding
        // above, which (see the remarks on startupSw) does not prove
        // QEMU's event loop has called accept() on it yet - before
        // resuming the guest. Same 30s retry budget as the connects above
        // (a QEMU that is actually fine just needs a moment; one that
        // never gets there within that budget is broken the same way a
        // QMP channel that never comes up is) - and, like both of those,
        // checks HasExited on every attempt rather than only discovering
        // a premature exit once the whole budget has been spent polling a
        // process that is no longer there. If it never confirms, this VM
        // must not be left paused forever on a console that cannot
        // actually deliver the guest's output - same failure handling as
        // the QMP-never-came-up case above.
        if (running.ConsoleClient != null)
        {
            var consoleAccepted = false;
            for (var attempt = 0; attempt < StartupRetryAttempts; attempt++)
            {
                if (process.HasExited) break;
                if (await qmp.IsChardevConnectedAsync("consolesock").ConfigureAwait(false)) { consoleAccepted = true; break; }
                await Task.Delay(StartupRetryDelayMs).ConfigureAwait(false);
            }
            EngineLogService.AppendLine(vm.Id, $"VmProcessManager.StartAsync: QEMU {(consoleAccepted ? "accepted" : "never accepted")} console {startupSw.ElapsedMilliseconds} ms after Process.Start.");
            if (!consoleAccepted)
            {
                await qmp.DisposeAsync().ConfigureAwait(false);
                return DescribeStartFailure(process, running.Stderr, "QEMU never accepted the console connection, so the guest was never resumed", vncSuffix);
            }
        }

        try
        {
            EngineLogService.AppendLine(vm.Id, $"VmProcessManager.StartAsync: sending cont {startupSw.ElapsedMilliseconds} ms after Process.Start.");
            await qmp.ContAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await qmp.DisposeAsync().ConfigureAwait(false);
            return DescribeStartFailure(process, running.Stderr, $"QMP connected but \"cont\" failed ({ex.Message})", vncSuffix);
        }
        await qmp.DisposeAsync().ConfigureAwait(false);

        // A guest that runs to completion in well under a second (the
        // bare-metal-ELF case this whole change exists for) can still
        // legitimately have already exited by the time cont's own round
        // trip returns - that is a real, successful run, not a failure to
        // report as "QMP did not come up" (which could no longer even be
        // true at this point: cont just succeeded). OnProcessExited (wired
        // above) owns _running/RuntimeStateStore/StateChanged either way;
        // this only decides what message to return.
        if (process.HasExited)
        {
            return new StartResult(StartOutcome.RanToCompletion, $"Started and already exited (exit code {process.ExitCode})." + vncSuffix + breakawaySuffix);
        }

        running.State = VmRunState.Running;
        StateChanged?.Invoke();
        _ = WatchForGuestShutdownAsync(vm.Id, qmpPort, process);
        return new StartResult(StartOutcome.Started, "Started." + vncSuffix + breakawaySuffix);
    }

    /// <summary>The "host:port" a running VM's VNC server is listening on,
    /// or null if it was not started with Display == "vnc" (or is not
    /// running at all). Lets the UI show this again on demand, not only
    /// in the one-shot Start message.</summary>
    public string? GetVncEndpoint(string vmId) =>
        _running.TryGetValue(vmId, out var running) && running.VncPort is { } port ? $"127.0.0.1:{port}" : null;

    /// <summary>The "host:port" a running Environment's GDB stub is
    /// listening on, or null if Debug.GdbEnabled was not set (or it is
    /// not running at all). Same role as GetVncEndpoint above.</summary>
    public string? GetGdbEndpoint(string vmId) =>
        _running.TryGetValue(vmId, out var running) && running.GdbPort is { } port ? $"127.0.0.1:{port}" : null;

    /// <summary>This running VM's own QMP port - internal, not part of
    /// IEngine: SnapshotService (issue #66) is the one caller outside
    /// this class that needs a live QMP connection of its own, for the
    /// same reason QueryGuestStatusAsync/StopGracefullyAsync already
    /// connect a fresh QmpClient per call rather than sharing one long-
    /// lived connection. Null while not running.</summary>
    internal int? GetQmpPort(string vmId) =>
        _running.TryGetValue(vmId, out var running) ? running.QmpPort : null;

    /// <summary>See IEngine.IsWaitingForDebugger's own remarks for why this
    /// is always false here - QEMU's own equivalent wait (Debug.
    /// GdbWaitForDebugger's "-S") already surfaces as "paused" through
    /// GetGuestDetailAsync's QMP query-status, so there is nothing this
    /// needs to add.</summary>
    public bool IsWaitingForDebugger(string vmId) => false;

    /// <summary>See IEngine.GetGdbStatusText's own remarks for why this is
    /// always null here - same reasoning as IsWaitingForDebugger above.</summary>
    public string? GetGdbStatusText(string vmId) => null;

    /// <summary>Graceful shutdown: asks the guest OS to power down over QMP,
    /// the same signal a real power button sends, then waits (bounded by
    /// <paramref name="timeout"/>) for the process to actually exit - same
    /// contract RiscvEmuProcessManager.ShutdownGracefullyAsync already has
    /// (including the parameter itself, generalized from AppSettings.
    /// ShutdownTimeoutSeconds the same way for both engines - see its own
    /// remarks), so StopButton_Click's existing "did not shut down - Force
    /// Stop?" dialog (gated on ShutdownResult.TimedOut) now fires for QEMU
    /// too.
    ///
    /// Fixes #95: a QEMU "virt" machine (riscv64/aarch64) running one of
    /// this project's own kernels has no ACPI support in the guest at all
    /// (device-tree boot, no CONFIG_PCI - see
    /// riscv-emu/buildroot/board/riscv-emu/linux-riscv-emu.config) - the
    /// power-down request is a guaranteed no-op for it, not a rare
    /// failure. Before this, the caller got a success-shaped message back
    /// almost instantly, the "Stopping" badge silently reverted to
    /// "Running" ~8s later with TimedOut hardcoded false the whole time,
    /// and the user had no indication anything had gone wrong at all. The
    /// first fix for this used a fixed, not-user-configurable 8s wait -
    /// too short for a real guest OS, whose own ACPI shutdown can
    /// genuinely take tens of seconds (Windows: possibly minutes), which
    /// risked offering Force Stop (data loss) to a guest still shutting
    /// down completely normally - this is what made the wait a real
    /// AppSettings-backed timeout instead.</summary>
    public async Task<ShutdownResult> StopGracefullyAsync(EnvironmentConfig vm, TimeSpan timeout)
    {
        if (!_running.TryGetValue(vm.Id, out var running)) return new ShutdownResult("VM is not running.", false);

        running.State = VmRunState.Stopping;
        StateChanged?.Invoke();

        try
        {
            await using var qmp = new QmpClient();
            await qmp.ConnectAsync(running.QmpPort).ConfigureAwait(false);
            await qmp.PowerdownAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            running.State = VmRunState.Running;
            StateChanged?.Invoke();
            return new ShutdownResult($"Could not reach QEMU's QMP channel ({ex.Message}). Use Force Stop instead.", false);
        }

        try
        {
            using var cts = new CancellationTokenSource(timeout);
            // OnProcessExited (wired to Process.Exited in StartAsync) still
            // fires normally and does the real state/_running cleanup; this
            // just waits for that to happen and reports success. Crucially,
            // that wiring is on the Process object itself, not tied to this
            // wait in any way - it keeps working for as long as the process
            // exists, regardless of whether THIS wait above times out, so a
            // guest that is later shut down some other way (a real power
            // button request taking longer than the user's configured
            // timeout, or the user typing a shutdown command into the
            // console themselves after declining Force Stop here) is still
            // correctly observed and still flips this VM to Stopped.
            await running.Process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return new ShutdownResult("Guest shut down.", false);
        }
        catch (OperationCanceledException)
        {
            // Still running - revert Stopping back to Running (not
            // Stopped: nothing died), guarded on `current == running` in
            // case this VM was somehow stopped and started again during
            // the wait (same guard RiscvEmuProcessManager.
            // ShutdownGracefullyAsync uses for the same reason).
            if (_running.TryGetValue(vm.Id, out var current) && current == running && current.State == VmRunState.Stopping)
            {
                current.State = VmRunState.Running;
                StateChanged?.Invoke();
            }
            return new ShutdownResult($"Guest did not shut down within {timeout.TotalSeconds:0}s of the ACPI power-down request.", true);
        }
    }

    /// <summary>The only multi-byte escape sequences a UEFI-profiled VM's
    /// SendInput forwards as-is - arrows, confirmed working against the
    /// real UEFI Shell line editor (see RunningVm.IsUefiProfile's own
    /// remarks). Everything else starting with ESC (Delete, Home, End,
    /// Insert, PgUp/PgDn, F-keys, Alt+key, ...) is dropped, not just the
    /// three that were on the original blocklist here (Delete/Home/End) -
    /// Insert (ESC[2~) reached the guest unfiltered under that approach
    /// and reproduced the same line-cancelling bug, because nobody had
    /// thought to add it specifically. An allowlist means a sequence has
    /// to be proven safe before it is let through, not proven dangerous
    /// before it is blocked. Checked as a whole-array match: SendInput is
    /// called once per keystroke with that keystroke's complete byte
    /// sequence, never a fragment of one.</summary>
    private static readonly byte[][] AllowedUefiEscapeSequences =
    [
        [0x1B, 0x5B, 0x41], // Up:    ESC [ A
        [0x1B, 0x5B, 0x42], // Down:  ESC [ B
        [0x1B, 0x5B, 0x43], // Right: ESC [ C
        [0x1B, 0x5B, 0x44], // Left:  ESC [ D
    ];

    /// <summary>Sends raw bytes to a console-mode VM's virtual serial port
    /// (QEMU's "-serial stdio" chardev). A no-op for a VM that was not
    /// started with Display == "console". Paced in small chunks rather
    /// than one bulk write - confirmed against a real guest that writing
    /// a whole typed line in one shot can silently drop bytes in the
    /// middle of it (a human typing the same line, one keystroke at a
    /// time, never hits this - it's specifically bursty writes that do).
    /// Fire-and-forget on a background task so a long paste can't freeze
    /// the UI thread for the whole pacing delay.
    ///
    /// Chained onto running.WriteChain, not fired independently - see
    /// RiscvEmuProcessManager.SendInput's own remarks for the exact bug
    /// this avoids (two overlapping, unordered writes to the same stream,
    /// now that Phase 5's xterm-based console calls this once per
    /// keystroke rather than once per whole typed line). This engine's
    /// own per-call byte pacing below made the overlap window for that
    /// race even wider than RiscvEmuProcessManager's single-write case,
    /// not narrower - a several-byte paced write already takes multiple
    /// times the pacing delay to finish, during which a fast typist's
    /// next keystroke was already calling SendInput again.</summary>
    public void SendInput(string vmId, byte[] data)
    {
        if (!_running.TryGetValue(vmId, out var running) || !running.ConsoleMode || running.Process.HasExited) return;
        // Null before the first connect attempt finishes, or after a
        // dropped connection with no later reconnect (TryReattach) yet -
        // a no-op in either case, the same as this always was for a VM
        // not actually in console mode at all.
        if (running.ConsoleClient is not { Connected: true } client) return;
        if (running.IsUefiProfile)
        {
            // A lone, unmodified Esc (length 1) is not one of the
            // multi-byte sequences this allowlist is about and always
            // passes through - only an ESC that STARTS a longer sequence
            // (arrows aside) is the actual problem; see
            // RunningVm.IsUefiProfile's own remarks.
            if (data.Length > 1 && data[0] == 0x1B && !AllowedUefiEscapeSequences.Any(seq => seq.AsSpan().SequenceEqual(data))) return;
            if (data.Length == 1 && data[0] == 0x7F) data = [0x08];
        }
        var stream = client.GetStream();
        lock (running.WriteChainLock)
        {
            running.WriteChain = running.WriteChain.ContinueWith(_ => SendPacedAsync(stream, data)).Unwrap();
        }
    }

    /// <summary>Real host-side CPU percent (0-100, already divided by core
    /// count so one fully-pegged core on an 8-core host reads ~12%, not
    /// ~100%) and working-set memory for the actual qemu-system-*.exe
    /// process - not anything the guest self-reports, and not the VM's
    /// configured RAM allocation. Returns null for a VM that is not
    /// currently running.</summary>
    public (double cpuPercent, long memoryBytes)? GetResourceUsage(string vmId)
    {
        if (!_running.TryGetValue(vmId, out var running) || running.Process.HasExited) return null;
        var sample = ResourceUsageSampler.Sample(running.Process, running.LastCpuTime, running.LastSampleTime);
        if (sample == null) return null;
        running.LastCpuTime = sample.Value.cpuTime;
        running.LastSampleTime = sample.Value.sampleTime;
        return (sample.Value.cpuPercent, sample.Value.memoryBytes);
    }

    /// <summary>How long the OS process has actually been alive - real data
    /// from Process.StartTime, correct even for a VM reattached after an
    /// app restart (the process itself kept running the whole time; only
    /// this app's own tracking of it was gone). Null while not running.</summary>
    public TimeSpan? GetUptime(string vmId)
    {
        if (!_running.TryGetValue(vmId, out var running)) return null;
        try { return running.Process.HasExited ? null : DateTime.Now - running.Process.StartTime; }
        catch { return null; }
    }

    /// <summary>This VM's actual OS process id, for a caller that needs to
    /// act on that exact process directly (e.g. UHP.SelfTest's
    /// selftest-unexpected-stop, which kills it from outside this class's
    /// own API entirely, to prove VmService notices an externally-killed
    /// process) - never GetProcessesByName or similar, which cannot tell
    /// this VM's process apart from any other instance of the same binary
    /// that happens to also be running. Null while not running.</summary>
    public int? GetProcessId(string vmId)
    {
        if (!_running.TryGetValue(vmId, out var running)) return null;
        try { return running.Process.HasExited ? null : running.Process.Id; }
        catch { return null; }
    }

    private static async Task SendPacedAsync(Stream stream, byte[] data)
    {
        const int chunkSize = 1;
        const int delayMs = 4;
        try
        {
            for (var i = 0; i < data.Length; i += chunkSize)
            {
                var n = Math.Min(chunkSize, data.Length - i);
                await stream.WriteAsync(data, i, n).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
                if (i + n < data.Length) await Task.Delay(delayMs).ConfigureAwait(false);
            }
        }
        catch
        {
            // Not actionable for the user mid-console-session; the process-
            // exited handler is the source of truth for whether it's gone.
        }
    }

    /// <summary>Returns the total byte count actually dispatched through
    /// OutputReceived.</summary>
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
                    EngineLogService.AppendLine(vmId, $"VmProcessManager.PumpAsync: console pump ended cleanly (ReadAsync returned {n}, EOF) after {totalBytes} byte(s) total.");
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
            // The stream going away just means the process exited (or,
            // for the console chardev socket, that the connection dropped -
            // SendInput/OutputReceived simply go quiet until/unless a
            // later TryReattach reconnects it) - not actionable for the
            // user, but logged in full (type + SocketErrorCode, not just
            // "it happened") rather than silently swallowed as before: see
            // vision/NEXT.md's own "QEMU bare-metal ELF repeat-run check
            // lost one full run's console output" entry - that run's own
            // pump took 50ms to resolve after process-exit where every
            // other run's took 0ms, and this exact catch block previously
            // had no way to say whether that 50ms ended in a clean EOF or
            // an exception, let alone which one. This is exactly the RST
            // case an earlier fix/qemu-console-logfile attempt tried to
            // recover from after the fact (reading a QEMU chardev logfile=
            // tap back once the process exited) - abandoned once that
            // recovery was confirmed to return actively corrupted data,
            // not just missing data (a QEMU-internal bug, not anything on
            // this app's own side - see BuildArguments' own "-no-shutdown"
            // remarks). The actual fix instead keeps QEMU's own process
            // alive long enough (WatchForGuestShutdownAsync) that this
            // RST never happens in the first place - whatever was still
            // unread in the OS receive buffer at this point is gone for
            // good from this socket either way, there is just nothing
            // left unread by the time it closes now.
            var socketError = (ex as SocketException)?.SocketErrorCode;
            EngineLogService.AppendLine(vmId, $"VmProcessManager.PumpAsync: console pump ended via exception after {totalBytes} byte(s) total - {ex.GetType().Name}: {ex.Message}" + (socketError != null ? $" (SocketErrorCode={socketError})" : "") + ".");
        }
        return totalBytes;
    }

    /// <summary>Immediately ends the QEMU process. Equivalent to pulling the
    /// power cord: no guest-side shutdown happens.</summary>
    public string ForceStop(EnvironmentConfig vm)
    {
        if (!_running.TryGetValue(vm.Id, out var running)) return "VM is not running.";
        try
        {
            if (!running.Process.HasExited) running.Process.Kill(entireProcessTree: true);
            return "Terminated.";
        }
        catch (Exception ex)
        {
            return $"Failed to terminate: {ex.Message}";
        }
    }

    /// <summary>Live status straight from QEMU over QMP, not merely "the
    /// process is alive" - distinguishes running/paused/shutdown states.
    /// "qmp-timeout" (distinct from the generic "unknown" every other
    /// failure here returns) is what VmService's own polling loop
    /// watches for to record a Recent Tasks entry the moment QMP goes
    /// from responsive to unresponsive - see its own DetectQmpTimeout.
    /// Never thrown out of here: a hung/crashed QMP channel must never
    /// stop live polling or leave the VM only reachable through Force
    /// Stop - which stays available regardless, since it only needs the
    /// OS process handle, not QMP at all.</summary>
    public async Task<string> QueryGuestStatusAsync(EnvironmentConfig vm)
    {
        if (!_running.TryGetValue(vm.Id, out var running)) return "stopped";
        try
        {
            await using var qmp = new QmpClient();
            await qmp.ConnectAsync(running.QmpPort).ConfigureAwait(false);
            return await qmp.QueryStatusAsync().ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return running.Process.HasExited ? "stopped" : "qmp-timeout";
        }
        catch
        {
            return running.Process.HasExited ? "stopped" : "unknown";
        }
    }

    private async void OnProcessExited(string vmId)
    {
        if (_running.TryGetValue(vmId, out var running))
        {
            // Read before StateChanged/ProcessExited fire - a subscriber
            // (VmService.DetectUnexpectedStop) reacting to either of those
            // needs GetLastExitCode to already reflect this run's result.
            _lastExitCode[vmId] = running.Process.ExitCode;

            // Let PumpAsync's own loop observe the natural EOF the
            // process exiting already causes (the OS closes every
            // handle a dying process held, including this socket) and
            // finish dispatching whatever it already had buffered,
            // BEFORE disposing ConsoleClient, flipping this VM's own
            // externally-visible state to Stopped, or firing
            // StateChanged/ProcessExited - a VmService subscriber on the
            // latter (last-run persistence) reads GetConsoleBuffer
            // synchronously right there. A guest that runs to completion
            // in well under a second (the bare-metal-ELF case
            // StartAsync's own "cont" race fix already exists for) can
            // write its very last console bytes a moment before the
            // process itself actually exits - those bytes sit in the OS
            // receive buffer until PumpAsync's own pending ReadAsync
            // picks them up. Disposing ConsoleClient immediately here
            // (what this used to do, unconditionally) raced that read
            // and discarded them outright - confirmed directly: a QEMU
            // bare-metal-ELF run's own persisted last-run Output came
            // back empty even though the guest's real UART output was
            // visible moments earlier, while still Running. Bounded, not
            // indefinite: the socket's only peer (QEMU) is already gone
            // by this point, so the pump should already be at or near
            // EOF - this timeout only guards against ever hanging a
            // VM's own stop if it somehow is not.
            //
            // Crucially, GetState/IsRunning (below) key off membership in
            // _running, not some separate flag - so removing vmId from
            // _running BEFORE this await (what this used to do) made the
            // VM look externally Stopped the instant the OS reported
            // process exit, well before ProcessExited actually fires at
            // the bottom of this method. A caller that polls GetState()
            // for Stopped and then immediately reads GetLastRunInfo
            // (UHP.SelfTest's own RunToCompletion helper does exactly
            // this) could win that race and read a last-run file that
            // VmService's own ProcessExited subscriber had not saved yet -
            // confirmed directly: PR #28's CI run that failed 4/5 logged
            // every pump wait at 0ms, proving the pump itself was never
            // the bottleneck.
            //
            // PR #28 moved _running.Remove/the State flip to after this
            // await, which closed the pump-vs-flip race - but NOT the
            // whole gap: VmService's actual last-run persistence
            // (LastRunStore.Save) lived inside its ProcessExited
            // subscriber, which still only fires AFTER the flip below,
            // a few lines further down. A poller does not go through
            // ProcessExited at all - it can observe Stopped the instant
            // the flip happens, before ProcessExited?.Invoke even starts,
            // let alone before VmService's own subscriber inside it has
            // finished writing the file. No await separates the flip from
            // ProcessExited?.Invoke, so this window is normally a handful
            // of instructions wide - rare, but real: this is what
            // actually caused fix/selftest-fake-checks's own CI failure
            // (4/5), confirmed by pulling that exact run's own diagnostic
            // log and finding every pump wait at 0ms there too, same as
            // PR #28's.
            //
            // fix/last-run-before-stopped's actual fix: BeforeStopped
            // (fired below, right after this pump await - NOT before it,
            // last-run persistence still needs the pump fully drained
            // first, same as ever) now fires BEFORE the flip a few lines
            // further down, and VmService's LastRunStore.Save subscribes
            // to THAT instead of ProcessExited - nothing awaited between
            // BeforeStopped and the flip either, so by the time anything
            // can observe Stopped, that save has already finished.
            // StateChanged/ProcessExited keep firing exactly where they
            // did before (after the flip) - MainWindow.RefreshConsoleTab
            // and ConsoleWindow.RefreshState both call IsRunning/GetState
            // from inside their own ProcessExited handlers and need it to
            // already say Stopped there, so that relative ordering could
            // not change.
            //
            // The bound itself is 10s, matching this codebase's own
            // existing precedent for "how long is acceptable to wait on
            // this VM's own QMP channel" - QmpClient.CommandTimeout, used
            // for ContAsync/QueryStatus on this exact console/QMP pairing -
            // rather than inventing a second, unrelated number (it was
            // originally an unmeasured 2s). The actual wait time is
            // logged every time (not just on a timeout) so a future CI
            // run would show hard numbers instead of another guess.
            if (running.ConsolePumpTask != null)
            {
                var sw = Stopwatch.StartNew();
                var winner = await Task.WhenAny(running.ConsolePumpTask, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
                sw.Stop();
                if (winner != running.ConsolePumpTask)
                {
                    EngineLogService.AppendLine(vmId, $"VmProcessManager.OnProcessExited: console pump did not finish within {sw.ElapsedMilliseconds} ms of the process exiting - proceeding anyway, last-run output may be incomplete.");
                }
                else
                {
                    EngineLogService.AppendLine(vmId, $"VmProcessManager.OnProcessExited: console pump finished {sw.ElapsedMilliseconds} ms after the process exited.");
                }
            }

            // SafeEventInvoke, not a plain ?.Invoke - this is the exact
            // invoke fix/atomic-file-write-race's own SafeEventInvoke was
            // built around (VmService's own LastRunStore.Save subscriber
            // lives here), and like StateChanged/ProcessExited below,
            // this whole method runs from Process.Exited (async void,
            // nothing awaiting it) - an uncaught exception here would
            // crash the entire app. Still fully blocking/synchronous
            // (SafeEventInvoke only adds a try/catch per subscriber, it
            // does not change that), so the ordering guarantee this
            // fix's entire point depends on - every subscriber here
            // finishes before the flip below ever runs - is unaffected.
            SafeEventInvoke.Invoke(BeforeStopped, vmId, nameof(BeforeStopped));
            running.State = VmRunState.Stopped;
            _running.Remove(vmId);
            try { running.ConsoleClient?.Dispose(); } catch (Exception) { }
        }
        RuntimeStateStore.Delete(vmId);
        // This whole method runs from Process.Exited (async void, nothing
        // awaiting it) - an exception escaping either invoke below would
        // crash the entire app, not just this VM's own stop. See
        // SafeEventInvoke's own remarks for the real failure this guards
        // against.
        SafeEventInvoke.Invoke(StateChanged, nameof(StateChanged));
        SafeEventInvoke.Invoke(ProcessExited, vmId, nameof(ProcessExited));
    }

    /// <summary>How often WatchForGuestShutdownAsync polls QMP's own
    /// query-status while a VM is running, looking for "shutdown" -
    /// frequent enough that a guest stopping is reflected promptly
    /// (imperceptible to a person watching the UI), without reconnecting
    /// or round-tripping QMP so often it could plausibly matter for a VM
    /// that stays up for hours.</summary>
    private const int ShutdownPollIntervalMs = 150;

    /// <summary>How long WatchForGuestShutdownAsync waits after first
    /// seeing "shutdown" before actually asking QEMU to quit - the
    /// guest's own vCPUs are already halted at that point (query-status
    /// says so), so no more console bytes can ever arrive after this;
    /// this is purely a safety margin for whatever QEMU already wrote
    /// into the OS socket send buffer to actually reach this app's own
    /// pump over loopback TCP, which is normally a matter of microseconds,
    /// not milliseconds.</summary>
    private const int ShutdownDrainGraceMs = 300;

    /// <summary>fix/qemu-console-logfile: the real fix for a fast-exiting
    /// guest losing its own last console bytes to an RST - see
    /// BuildArguments' own "-no-shutdown" remarks for why an earlier
    /// approach (reading a QEMU chardev logfile= tap back after the
    /// process exited) was abandoned instead of kept as a fallback: it
    /// recovered actively wrong (corrupted) data, not just missing data,
    /// confirmed directly to be a QEMU-internal chardev fan-out bug, not
    /// anything on this app's own side. With "-no-shutdown" in effect, a
    /// guest shutdown request only pauses the machine (QMP query-status
    /// reports "shutdown") rather than ending the process - this loop
    /// notices that, waits long enough for the console pump to finish
    /// draining the now-permanently-quiet socket, and only then actually
    /// quits QEMU itself (QuitViaQmpAsync), so OnProcessExited's own
    /// process.Exited handler still fires exactly as before, just later
    /// and with nothing left to lose by the time it does. A guest reboot
    /// (sifive_test's own RESET pattern, or any other) never reaches
    /// "shutdown" at all - confirmed directly, 2026-12-28, as a
    /// completely separate "RESET" QMP event - so this loop simply never
    /// fires for one and keeps polling. Stops on its own, without any
    /// explicit cancellation, once the process it was watching has
    /// actually exited (via this method's own quit call, Force Stop, or
    /// any other reason) - a later Start for the same vmId creates a new
    /// RunningVm with its own new watcher, never reusing this one.</summary>
    private async Task WatchForGuestShutdownAsync(string vmId, int qmpPort, Process process)
    {
        try
        {
            while (!process.HasExited)
            {
                await Task.Delay(ShutdownPollIntervalMs).ConfigureAwait(false);
                if (process.HasExited) return;

                // A fresh connection per poll, used once and disposed
                // immediately - the same pattern every other QMP caller in
                // this class already uses (QueryGuestStatusAsync,
                // QuitViaQmpAsync, StopGracefullyAsync, ...), not a
                // connection held open for this VM's entire session. Tried
                // the latter first; it made QuitViaQmpAsync itself hang
                // for a concurrently-running VM in UHP.SelfTest's own
                // NVRAM-persistence check (confirmed directly, 2026-12-28:
                // that VM's own QEMU process was still alive 10+ seconds
                // after a clean-quit request, something no code change on
                // the quitting side explains) - this QEMU build's own QMP
                // server evidently does not expect a second, long-lived
                // client connection to coexist cleanly with the
                // short-lived ones every other caller already relies on.
                string status;
                try
                {
                    await using var qmp = new QmpClient();
                    await qmp.ConnectAsync(qmpPort).ConfigureAwait(false);
                    status = await qmp.QueryStatusAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Transient (QEMU momentarily busy, or this exact poll
                    // lost a race against the process actually exiting a
                    // moment ago) - the loop condition re-checks HasExited
                    // on the very next iteration either way.
                    continue;
                }
                if (status != "shutdown") continue;

                await Task.Delay(ShutdownDrainGraceMs).ConfigureAwait(false);
                if (!process.HasExited) await QuitViaQmpAsync(vmId).ConfigureAwait(false);
                return;
            }
        }
        catch (Exception ex)
        {
            EngineLogService.AppendLine(vmId, $"VmProcessManager.WatchForGuestShutdownAsync: stopped watching - {ex.GetType().Name}: {ex.Message}.");
        }
    }

    /// <summary>The real OS exit code of this VM's last run, or null if it
    /// has never exited while this engine instance was tracking it (never
    /// started, or still running). See IEngine's own remarks.</summary>
    public int? GetLastExitCode(string vmId) => _lastExitCode.TryGetValue(vmId, out var code) ? code : null;

    /// <summary>If RuntimeStateStore still has a runtime-state file for
    /// vmId pointing at a real, currently-alive OS process (same PID/
    /// ProcessName/StartTime match TryReattach itself uses, below - see
    /// its own remarks on why ProcessName alone is not enough), waits up
    /// to 10s for that process to actually exit before returning, so a
    /// fresh Process.Start for the same vmId never races its own
    /// predecessor's still-held NVRAM pflash file lock - see StartAsync's
    /// own remarks on why this check is cross-instance, not just the
    /// IsRunning check against this instance's own _running dictionary.
    /// A stale file whose PID was recycled for something unrelated, or
    /// that matches no live process at all, is deleted immediately and
    /// this returns right away - nothing to wait for. Never throws, never
    /// fails StartAsync by itself: if the old process is somehow still
    /// alive after the full wait, this just returns, having logged how
    /// long it waited - see StartAsync's own remarks on why it proceeds
    /// anyway rather than failing Power On over this.</summary>
    private static async Task WaitForPreviousProcessToExitAsync(string vmId)
    {
        var state = RuntimeStateStore.Load(vmId);
        if (state == null) return;

        Process previous;
        try
        {
            previous = Process.GetProcessById(state.Pid);
            if (!string.Equals(previous.ProcessName, state.ProcessName, StringComparison.OrdinalIgnoreCase)
                || previous.StartTime.ToUniversalTime() != state.StartedUtc)
            {
                RuntimeStateStore.Delete(vmId);
                return;
            }
        }
        catch (ArgumentException)
        {
            RuntimeStateStore.Delete(vmId);
            return;
        }

        if (previous.HasExited) return;

        var sw = Stopwatch.StartNew();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && !previous.HasExited) await Task.Delay(100).ConfigureAwait(false);
        sw.Stop();
        EngineLogService.AppendLine(vmId, previous.HasExited
            ? $"VmProcessManager.StartAsync: previous process (PID {state.Pid}) exited after {sw.ElapsedMilliseconds} ms - proceeding."
            : $"VmProcessManager.StartAsync: previous process (PID {state.Pid}) still alive after {sw.ElapsedMilliseconds} ms - proceeding anyway, a file/port conflict may surface below.");
    }

    /// <summary>Called once per VM at app startup (see MainWindow.LoadVms):
    /// if a runtime-state file says this VM's process was still running the
    /// last time any instance of this app saw it, and a process with that
    /// PID and binary name is still actually alive, re-adopt it so this VM
    /// reports Running instead of (incorrectly) Stopped. Returns true if the
    /// VM is now tracked as running, whether that is because it was just
    /// reattached or because it was already tracked.
    ///
    /// A reattached VM has no stdio pipes - those belonged to the OS
    /// process that originally launched it, which this app instance is
    /// not. Its ConsoleMode is therefore always false here even if the VM's
    /// own Display setting is "console": SendInput becomes a no-op and no
    /// console output will appear until the VM is stopped and started
    /// again by this app. Stop/Force Stop/live QMP status all still work,
    /// since those only need the process handle and (for Qemu) the QMP
    /// port, both of which this reattaches correctly.</summary>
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
                // Windows recycled this PID for an unrelated process since
                // this VM's own process exited - it really is gone. A
                // ProcessName match alone is not enough: two VMs of the
                // same engine (or a developer's own unrelated manual run)
                // share that name, so the recycled PID could coincidentally
                // land on one of those instead - StartTime (read fresh from
                // the OS for this exact PID, not from the saved state)
                // either matches exactly or proves it is a different
                // process. See RuntimeState.StartedUtc's own remarks.
                RuntimeStateStore.Delete(vm.Id);
                return false;
            }
        }
        catch (ArgumentException)
        {
            // No process with that PID exists any more.
            RuntimeStateStore.Delete(vm.Id);
            return false;
        }

        // fix/qmp-reattach-ui-deadlock (2027-01-01): the console/QMP
        // confirmation below is real network I/O against a process this
        // app instance did not itself start - it used to happen
        // synchronously, right here, on whatever thread called
        // TryReattach. That thread is the UI thread (VmService.LoadAll
        // is called from MainWindow's own constructor, before the window
        // has ever been shown), and every await inside QmpClient/TcpClient
        // used to capture that thread's WPF DispatcherSynchronizationContext
        // by default - so once this VM's own QMP/console confirmation
        // call needed to resume a continuation, it needed the very UI
        // thread that was synchronously blocked waiting for it. A real,
        // reproducible permanent hang (MainWindow never shown at all, 0%
        // CPU, forever) confirmed directly via a crash dump's own managed
        // call stack - TryReattach blocked inside
        // IsChardevConnectedAsync(...).GetAwaiter().GetResult(), which has
        // no timeout at all (unlike the bounded .Wait(TimeSpan) calls
        // around it, which could not rescue this either: returning a
        // "timed out" bool still needs the same stuck continuation to run
        // to actually produce that bool). Reproduced identically on `main`
        // too (git blame: this exact code already existed there,
        // 2026-12-30 - not something #72's own breakaway work introduced;
        // breakaway only made "a VM process still alive when a LATER UHP
        // instance starts" common instead of a rare crash-recovery edge
        // case, so this reattach path is now exercised during completely
        // normal use for the first time).
        //
        // Fix: build and register `running` immediately, below, without
        // waiting on the console/QMP check at all - the window can show
        // this Environment as Running right away, exactly as confirmed
        // (PID alive, ProcessName/StartTime match) above. The console/QMP
        // confirmation itself moves into ReattachConsoleAsync, a genuinely
        // fire-and-forget background Task with its own bounded timeouts -
        // if QEMU never responds, this Environment stays Running (Stop/
        // Force Stop/live QMP status all still work regardless - they
        // never depended on this console check), just without a live
        // console, exactly as it already degraded for a synchronous
        // failure before this fix; a WARNING is now also logged to this
        // VM's own log either way, instead of that silently-degraded
        // state looking identical to "nothing ever went wrong."
        var running = new RunningVm
        {
            Process = process,
            QmpPort = state.QmpPort ?? 0,
            State = VmRunState.Running,
            ConsoleMode = state.ConsolePort.HasValue,
            ConsolePort = state.ConsolePort,
            ConsoleClient = null,
            WasReattached = true,
            VncPort = state.VncPort,
            GdbPort = state.GdbPort,
            IsUefiProfile = HasUefiProfile(vm),
            // A freshly-started process has accumulated ~0 CPU time, so
            // LastCpuTime's own Zero default is correct for it - but this
            // process has already been running for a while, so GetResourceUsage's
            // first delta must start from its *current* total, not zero,
            // or it reports its entire CPU history as having happened in
            // the instant since reattach (confirmed: produced a nonsense
            // 90000%+ reading in UHP.SelfTest before this fix).
            LastCpuTime = process.TotalProcessorTime,
        };
        _running[vm.Id] = running;
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => OnProcessExited(vm.Id);

        // Closes the narrow race where the process exited between
        // GetProcessById and EnableRaisingEvents - Exited would never fire
        // for it otherwise, leaving a dead entry in _running forever.
        if (process.HasExited)
        {
            OnProcessExited(vm.Id);
            return false;
        }

        StateChanged?.Invoke();
        // The original app instance's own WatchForGuestShutdownAsync (if
        // this process even had one - TryReattach also covers a process
        // this app never started at all) is long gone by the time a
        // reattach happens; this instance needs its own, same as a fresh
        // Start gets, or a guest shutdown after a reattach would leave
        // QEMU paused in "shutdown" forever with nobody left to quit it.
        _ = WatchForGuestShutdownAsync(vm.Id, running.QmpPort, process);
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

    /// <summary>How long ReattachConsoleAsync's own TCP connect (to QEMU's
    /// console chardev) and QMP connect are each allowed to take - this
    /// process has already been running for a while by the time anything
    /// reattaches to it, so its listeners are either there already or
    /// genuinely never coming back; there is nothing here worth waiting
    /// seconds over, the way a QEMU that JUST launched (StartAsync) still
    /// might open a listener a moment late.</summary>
    private static readonly TimeSpan ReattachConnectTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long ReattachConsoleAsync polls query-chardev for
    /// before giving up on ever confirming QEMU's own side has actually
    /// accepted the console connection (see its own remarks on why a
    /// client-side Connect succeeding alone does not prove that).</summary>
    private static readonly TimeSpan ReattachChardevConfirmTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Confirms (or gives up on) a reattached VM's own console,
    /// entirely off whatever thread called TryReattach - see TryReattach's
    /// own remarks (fix/qmp-reattach-ui-deadlock) for the real, reproduced
    /// UI-thread deadlock this replaces. Never throws; on any failure or
    /// timeout, `running` simply keeps ConsoleClient == null (this
    /// Environment stays Running, console unavailable - Stop/Force Stop/
    /// live QMP status are unaffected) and a WARNING is logged so that
    /// degraded state is visible instead of looking identical to a console
    /// that was simply never requested.</summary>
    private async Task ReattachConsoleAsync(string vmId, RunningVm running, RuntimeState state)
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
            // Force Stop/live QMP status all still work regardless; the
            // user can still restart the Environment to get a live
            // console. Logged below either way.
        }

        // #72 triage (2026-12-30, PR (d)): a client-side TCP Connect
        // succeeding (the check above) only proves the three-way
        // handshake finished - it does NOT prove QEMU's own event loop
        // has called accept() on it yet and wired the fd into this
        // chardev's actual read/write path. StartAsync's own equivalent
        // connect (a few lines up in this same file) already knows this
        // and polls query-chardev's own "connected" flag before ever
        // resuming the guest - not fatal if it never confirms, same
        // reasoning as the Connect itself failing.
        if (consoleClient != null && state.QmpPort is { } qmpPortForConsoleCheck)
        {
            var qmp = new QmpClient();
            try
            {
                await qmp.ConnectAsync(qmpPortForConsoleCheck).WaitAsync(ReattachConnectTimeout).ConfigureAwait(false);
                using var confirmCts = new CancellationTokenSource(ReattachChardevConfirmTimeout);
                while (!confirmCts.IsCancellationRequested)
                {
                    if (await qmp.IsChardevConnectedAsync("consolesock").ConfigureAwait(false)) break;
                    await Task.Delay(100, confirmCts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // Same reasoning as the console Connect's own catch above.
            }
            finally
            {
                try { await qmp.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            }
        }

        // `running` may already be stale by the time this finishes - the
        // process could have exited (OnProcessExited already tore it
        // down), or a fresh Start/ForceStop could have replaced this
        // vmId's own entry with a different RunningVm entirely. Only
        // touch it if it is still THE current one.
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
                "(QEMU's console/QMP channel did not respond within the reattach timeout) - " +
                "this Environment is shown as Running, but its console may not be live; " +
                "Stop then Power On again if you need a working console.");
        }
        StateChanged?.Invoke();
    }

    /// <summary>Shared retry budget for every "QEMU needs a brief moment
    /// after Process.Start" wait in StartAsync - QMP connect, console
    /// connect, and the console-accepted query-chardev poll all use this
    /// same 30s (StartupRetryAttempts x StartupRetryDelayMs), raised from
    /// an earlier, unmeasured 6s budget that proved too tight on a loaded
    /// CI runner/slower host. Success never waits out the rest of the
    /// budget - every loop using these returns the instant it succeeds.</summary>
    private const int StartupRetryAttempts = 150;
    private const int StartupRetryDelayMs = 200;

    /// <summary>Builds the StartResult for a startup wait that never
    /// succeeded (QMP never came up, console never accepted, "cont"
    /// itself failed) - if the process has already exited by this point,
    /// reports the real exit code plus the tail of its own captured
    /// stderr (see RunningVm.Stderr) instead of the generic "terminated"
    /// message, which would otherwise claim credit for killing a process
    /// that was already gone on its own. Kills the process only in the
    /// still-alive case - killing an already-exited Process object is a
    /// silent no-op anyway, but the branch makes the intent explicit.</summary>
    private static StartResult DescribeStartFailure(Process process, BoundedTextBuffer stderr, string reason, string vncSuffix)
    {
        if (process.HasExited)
        {
            var tail = stderr.Tail();
            if (DescribeHostfwdFailure(tail) is { } hostfwdMessage) return new StartResult(StartOutcome.Failed, hostfwdMessage + vncSuffix);
            var tailSuffix = string.IsNullOrWhiteSpace(tail) ? "" : $" QEMU stderr (tail): {tail}";
            return new StartResult(StartOutcome.Failed, $"Could not start: QEMU exited prematurely (exit code {process.ExitCode}).{tailSuffix}" + vncSuffix);
        }
        try { process.Kill(entireProcessTree: true); } catch { }
        return new StartResult(StartOutcome.Failed, $"Could not start: {reason} - the process has been terminated." + vncSuffix);
    }

    /// <summary>Replaces Process.ErrorDataReceived/BeginErrorReadLine for a
    /// process BreakawayProcessLauncher.Start created - see its own remarks
    /// for why a Process obtained via Process.GetProcessById (what that
    /// launcher hands back) cannot use those at all. Reproduces the same
    /// one-line-at-a-time, no-separator Append behavior ErrorDataReceived's
    /// own e.Data already had - not a behavior change, just a different
    /// mechanism to get there.</summary>
    private static async Task PumpStderrAsync(StreamReader reader, BoundedTextBuffer stderr)
    {
        string? line;
        while ((line = await reader.ReadLineAsync()) != null)
            stderr.Append(line);
    }

    /// <summary>Returns a connected, still-open QmpClient (the caller must
    /// dispose it once done, same as every other QMP call site in this
    /// class) rather than just a bool - StartAsync needs to send "cont" on
    /// this exact connection once it is up, not merely confirm one was
    /// briefly possible and then throw it away.</summary>
    private static async Task<QmpClient?> ConnectQmpWithRetryAsync(int port, Process process)
    {
        for (var attempt = 0; attempt < StartupRetryAttempts; attempt++)
        {
            if (process.HasExited) return null;
            var probe = new QmpClient();
            try
            {
                await probe.ConnectAsync(port).ConfigureAwait(false);
                return probe;
            }
            catch
            {
                await probe.DisposeAsync().ConfigureAwait(false);
                await Task.Delay(StartupRetryDelayMs).ConfigureAwait(false);
            }
        }
        return null;
    }

    /// <summary>Connects to QEMU's own console chardev socket - at Start
    /// (passing the just-launched process, so a QEMU that fails to come
    /// up at all is not retried for the full budget pointlessly) or at
    /// TryReattach (no process handle needed there: the caller already
    /// confirmed it is alive by PID). Same 30s budget as
    /// ConnectQmpWithRetryAsync, for the same reason (QEMU needs a
    /// brief moment to open each of its listeners after the process
    /// starts).</summary>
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

    /// <summary>The one place "does this Architecture/Machine type
    /// combination actually support OVMF" is decided - OVMF needs
    /// Architecture = x86_64 + Machine type = q35 exactly; its pflash-
    /// based boot does not work on QEMU's older "pc" chipset the way a
    /// plain -bios image does, and GetConfigSchema's own soft
    /// RequiredWhen hint has no mechanism for a hard cross-field error of
    /// its own. Called from here (Power On time) AND from
    /// ClassicEditorModel/DeveloperEditorModel.TryApplyTo (Save time) -
    /// phase 1 PR 2's own fix for a real gap found testing #50: Machine
    /// type "xyz" + an OVMF profile used to Save without any error at
    /// all, only to be refused once Power On actually ran this same
    /// check - the two paths could disagree because they used to be two
    /// separate, independently-written checks instead of one. Null means
    /// compatible, or uefiProfile itself is empty (nothing to check).</summary>
    internal static string? ValidateUefiCompatibility(string architecture, string machineType, string uefiProfile)
    {
        if (string.IsNullOrWhiteSpace(uefiProfile)) return null;
        if (!string.Equals(architecture, "x86_64", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(machineType, "q35", StringComparison.OrdinalIgnoreCase))
        {
            return $"UEFI profile \"{uefiProfile}\" needs Architecture = x86_64 and Machine type = q35 (currently \"{architecture}\" / \"{machineType}\").";
        }
        return null;
    }

    /// <summary>Structural validation only - port ranges and duplicate
    /// rules within this one list. Says nothing about whether a port is
    /// actually free or already claimed by a different Environment -
    /// see VmService.FindPortForwardWarnings (Save-time warning) and
    /// VmService.CheckPortForwardsBeforeStart (Power-On-time block) for
    /// that, which need the full set of Environments VmProcessManager
    /// itself has no access to. Called from here (Power On time, inside
    /// StartAsync) AND from ClassicEditorModel/DeveloperEditorModel.
    /// TryApplyTo (Save time) - same shared-validator precedent as
    /// ValidateUefiCompatibility above, for the same reason: two
    /// independently-written copies of "is this list well-formed" could
    /// disagree. Null means valid.</summary>
    internal static string? ValidatePortForwards(IReadOnlyList<PortForward> rules)
    {
        var seen = new HashSet<(string Protocol, string HostAddress, int HostPort)>();
        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            // Manual test feedback, 2026-12-31: a brand-new "+ Add rule"
            // row left with no ports typed in at all writes HostPort/
            // GuestPort as -1 (DeveloperEditor.BuildModelFromControls'
            // int.TryParse fallback) - this already correctly blocked
            // the save before this change (confirmed live: no silent
            // save, no Recent Tasks row), but "Host port -1 is out of
            // range" read like an internal detail rather than "you left
            // this blank." A row number is included once there is more
            // than one rule, so a multi-rule form points at the actual
            // offending row instead of just "a port forwarding rule" in
            // general.
            var rowLabel = rules.Count > 1 ? $"Rule {i + 1}: " : "";
            if (rule.HostPort < 1 || rule.HostPort > 65535)
                return rule.HostPort < 1
                    ? $"{rowLabel}enter a port on this PC (1-65535), or remove this rule."
                    : $"{rowLabel}port on this PC ({rule.HostPort}) is out of range (must be 1-65535).";
            if (rule.GuestPort < 1 || rule.GuestPort > 65535)
                return rule.GuestPort < 1
                    ? $"{rowLabel}enter a port in the VM (1-65535), or remove this rule."
                    : $"{rowLabel}port in the VM ({rule.GuestPort}) is out of range (must be 1-65535).";
            var hostAddress = string.IsNullOrWhiteSpace(rule.HostAddress) ? "127.0.0.1" : rule.HostAddress;
            var key = (rule.Protocol.ToLowerInvariant(), hostAddress, rule.HostPort);
            if (!seen.Add(key))
                return $"{rowLabel}duplicate rule: {rule.Protocol.ToUpperInvariant()} {hostAddress}:{rule.HostPort} is forwarded by more than one rule.";
        }
        return null;
    }

    /// <summary>QEMU's own hostfwd failure message is raw and unhelpful
    /// ("Could not set up host forwarding rule 'tcp:127.0.0.1:2222-:22'")
    /// - this is the one, narrow race VmService.CheckPortForwardsBeforeStart's
    /// own Power-On-time trial bind cannot close: the port could still be
    /// grabbed by something else in the gap between that check and QEMU's
    /// own bind. Null if the tail does not look like a hostfwd failure at
    /// all - DescribeStartFailure's own generic raw-stderr message still
    /// applies to every other kind of startup failure.</summary>
    internal static string? DescribeHostfwdFailure(string stderrTail)
    {
        if (string.IsNullOrWhiteSpace(stderrTail)) return null;
        if (stderrTail.IndexOf("host forwarding rule", StringComparison.OrdinalIgnoreCase) < 0 &&
            stderrTail.IndexOf("hostfwd", StringComparison.OrdinalIgnoreCase) < 0)
            return null;
        return "Could not start: QEMU failed to set up one of this Environment's port forwarding rules - the host port is likely already in use by another program that grabbed it after this app's own check. Close that program, or change the host port, then try again.";
    }

    /// <summary>The effective (Machine type, UEFI profile) pair for a
    /// Developer-editor draft's OR a saved Environment's own Override-vs-
    /// Automatic firmware state - the one place that distinction is
    /// decided, used by DeveloperEditorModel.WriteTo (writing),
    /// DeveloperEditorModel.TryApplyTo (validating, strictly before any
    /// write), and PrepareUefiState (Power On), so a fourth, hand-written
    /// copy of the same "Override on, or Automatic for a UEFI application
    /// workload" branching can never again quietly drift out of step with
    /// the other three (phase 1 PR 2's own second fix - the first fix's
    /// validation mirrored this branching by hand instead of sharing it,
    /// and missed the Automatic case entirely).
    ///
    /// Architecture is deliberately NOT part of this resolution and never
    /// silently changed by it - an Architecture that does not actually
    /// support the resulting UEFI profile is a ValidateUefiCompatibility
    /// error for the caller to surface, never something this function
    /// corrects on the caller's behalf.</summary>
    internal readonly record struct EffectiveFirmware(string MachineType, string UefiProfile);

    internal static EffectiveFirmware ResolveEffectiveFirmware(string machineType, bool manualOverride, string overrideUefiProfile, WorkloadKind kind)
    {
        var uefiProfile = manualOverride ? overrideUefiProfile : (kind == WorkloadKind.UefiApplication ? "OVMF" : "");
        var effectiveMachineType = !string.IsNullOrWhiteSpace(uefiProfile) && string.IsNullOrWhiteSpace(machineType) ? "q35" : machineType;
        return new EffectiveFirmware(effectiveMachineType, uefiProfile);
    }

    /// <summary>Everything the "Firmware / UEFI" template (roadmap item 4)
    /// needs that is not pure argument-building, beyond the Architecture/
    /// Machine type check above: provisions this Environment's own NVRAM
    /// file (copied once from Firmware.UefiVarsTemplatePath, then left
    /// alone on every later start), and stages the UEFI application
    /// workload's own virtual FAT disk (EFI/BOOT/BOOTX64.EFI) - refreshed
    /// on every start, so an updated Workload.EfiAppPath is always picked
    /// up. Returns (error, null, null) on any failure - BuildArguments is
    /// never reached in that case, since the error is StartAsync's own
    /// return value instead of a QEMU process ever launching.</summary>
    private static (string? Error, string? NvramPath, string? FatBootDir) PrepareUefiState(EnvironmentConfig vm)
    {
        // Resolved from the same Override-vs-Automatic state the editors
        // themselves saved (Firmware.ManualOverride, Workload.Kind), not
        // a blind trust of Firmware.UefiProfile's own persisted value -
        // the one place that resolution happens, shared with
        // DeveloperEditorModel.WriteTo/TryApplyTo. For any Environment
        // ever saved by the current editors this is a no-op (WriteTo
        // already wrote UefiProfile from this exact same resolution), but
        // it also means a saved file whose UefiProfile is stale/
        // inconsistent with its own ManualOverride+WorkloadKind (e.g. one
        // saved before the "clear Firmware fields on workload-kind
        // switch" fix shipped, never re-saved since) is now treated by
        // its own effective state, not by the stale field - see this
        // PR's own description for that one behavior-change case.
        var resolved = ResolveEffectiveFirmware(vm.Platform.MachineType, vm.Firmware.ManualOverride, vm.Firmware.UefiProfile, vm.Workload.Kind);
        if (string.IsNullOrWhiteSpace(resolved.UefiProfile)) return (null, null, null);

        if (ValidateUefiCompatibility(vm.Platform.Architecture, resolved.MachineType, resolved.UefiProfile) is { } compatError)
            return (compatError, null, null);

        if (string.IsNullOrWhiteSpace(vm.Firmware.UefiCodePath) || !File.Exists(vm.Firmware.UefiCodePath))
            return ($"UEFI code file not found: \"{vm.Firmware.UefiCodePath}\".", null, null);

        var nvramPath = Path.Combine(AppPaths.NvramDir, vm.Id + ".fd");
        if (!File.Exists(nvramPath))
        {
            if (string.IsNullOrWhiteSpace(vm.Firmware.UefiVarsTemplatePath) || !File.Exists(vm.Firmware.UefiVarsTemplatePath))
                return ($"UEFI vars template file not found: \"{vm.Firmware.UefiVarsTemplatePath}\".", null, null);
            try
            {
                Directory.CreateDirectory(AppPaths.NvramDir);
                File.Copy(vm.Firmware.UefiVarsTemplatePath, nvramPath, overwrite: false);
            }
            catch (Exception ex)
            {
                return ($"Could not create this Environment's own UEFI NVRAM file: {ex.Message}", null, null);
            }
        }

        string? fatBootDir = null;
        if (vm.Workload.Kind == WorkloadKind.UefiApplication)
        {
            var sourceEfi = FindSourceEfi(vm);
            if (sourceEfi != null)
            {
                try
                {
                    var bootDir = Path.Combine(AppPaths.UefiBootDir, vm.Id);
                    var efiBootDir = Path.Combine(bootDir, "EFI", "BOOT");
                    Directory.CreateDirectory(efiBootDir);
                    File.Copy(sourceEfi, Path.Combine(efiBootDir, "BOOTX64.EFI"), overwrite: true);
                    fatBootDir = bootDir;
                }
                catch (Exception ex)
                {
                    return ($"Could not stage the UEFI application's own boot folder: {ex.Message}", null, null);
                }
            }
            // Neither EfiAppPath nor a shell.efi next to UefiCodePath -
            // no FAT disk at all; OVMF's own "no bootable option" screen
            // is the result, still a valid (if less convenient)
            // Environment - see WorkloadKind.UefiApplication's own
            // remarks.
        }

        return (null, nvramPath, fatBootDir);
    }

    /// <summary>Workload.EfiAppPath itself, or - only when that is empty
    /// - a shell.efi conveniently sitting right next to UefiCodePath
    /// (true of the rust-osdev/ovmf-prebuilt layout this project's own
    /// scripts/fetch-ovmf.ps1 uses - see vision/NEXT.md) so "no
    /// workload" lands in an actual UEFI Shell rather than depending on
    /// any particular OVMF build's own internal menu (confirmed
    /// directly: the OVMF build fetch-ovmf.ps1 gets does not bake one
    /// in, only ships it as this separate file). Read-only (two
    /// File.Exists checks, no write) - shared by PrepareUefiState (which
    /// then copies whatever this returns) and PreviewUefiPaths below
    /// (which only needs to know whether a FAT boot disk would exist at
    /// all, never the actual bytes).</summary>
    private static string? FindSourceEfi(EnvironmentConfig vm) =>
        !string.IsNullOrWhiteSpace(vm.Workload.EfiAppPath) && File.Exists(vm.Workload.EfiAppPath)
            ? vm.Workload.EfiAppPath
            : FindShellEfiNextTo(vm.Firmware.UefiCodePath);

    /// <summary>Read-only counterpart to PrepareUefiState, for the
    /// Developer editor's own command preview (DeveloperEditor.xaml.cs
    /// UpdateCommandPreview, via PreviewArguments below) - computes the
    /// same NVRAM/FAT-boot-dir paths BuildArguments needs, without any
    /// of PrepareUefiState's own file writes (NVRAM copy, FAT staging).
    /// A live-updating preview runs on every keystroke and must never
    /// touch disk, and must keep rendering something even for a UEFI
    /// setup that is not actually valid yet (no UefiCodePath typed in at
    /// all, a template file that does not exist) - this never refuses,
    /// it just returns null where PrepareUefiState would have
    /// errored.</summary>
    internal static (string? NvramPath, string? FatBootDir) PreviewUefiPaths(EnvironmentConfig vm)
    {
        if (!HasUefiProfile(vm)) return (null, null);
        var nvramPath = Path.Combine(AppPaths.NvramDir, vm.Id + ".fd");
        var fatBootDir = vm.Workload.Kind == WorkloadKind.UefiApplication && FindSourceEfi(vm) != null
            ? Path.Combine(AppPaths.UefiBootDir, vm.Id)
            : null;
        return (nvramPath, fatBootDir);
    }

    /// <summary>The real argument list BuildArguments would produce for
    /// this Environment, for the Developer editor's own command preview
    /// - reuses the exact same pure argument-construction logic Power On
    /// actually runs, instead of a second, hand-written reconstruction
    /// of it living in the UI layer (phase 1 PR 2's own fix for
    /// vision/NEXT.md's command-preview open item - the two had already
    /// drifted apart once: the hand-written version never rendered
    /// "-vnc" at all). Ports are real placeholders, not real sockets -
    /// GetFreeTcpPort is never called here, so a preview never allocates
    /// an actual socket just to render; every port-shaped value this
    /// produces reads as "&lt;auto&gt;" once string-substituted below, the
    /// same literal text the old hand-written preview already
    /// showed.</summary>
    public static List<string> PreviewArguments(EnvironmentConfig vm)
    {
        // Deliberately distinctive (not 0 or 1) so it can never collide
        // with an unrelated small number (MemoryMB, CpuCores, ...)
        // elsewhere in the same argument list.
        const int placeholderPort = 54321;
        var (nvramPath, fatBootDir) = PreviewUefiPaths(vm);
        var consolePort = vm.Debug.Display == "console" ? placeholderPort : (int?)null;
        var vncPort = vm.Debug.Display == "vnc" ? placeholderPort : (int?)null;
        var gdbPort = vm.Debug.GdbEnabled ? placeholderPort : (int?)null;
        var args = BuildArguments(vm, placeholderPort, vncPort, gdbPort, consolePort, nvramPath, fatBootDir);

        // Three different textual shapes carry a port in this list:
        // "-qmp"/"-gdb"'s own "tcp:127.0.0.1:<port>[,...]", the console
        // chardev's "...,port=<port>,...", and "-vnc"'s own value, which
        // is display-number arithmetic (vncPort - 5900), not the port
        // number itself - replaced by flag position instead of text.
        for (var i = 0; i < args.Count; i++)
        {
            if (i > 0 && args[i - 1] == "-vnc") { args[i] = "127.0.0.1:<auto>"; continue; }
            args[i] = args[i]
                .Replace($"127.0.0.1:{placeholderPort}", "127.0.0.1:<auto>")
                .Replace($"port={placeholderPort}", "port=<auto>");
        }
        return args;
    }

    private static string? FindShellEfiNextTo(string uefiCodePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(uefiCodePath);
            if (dir == null) return null;
            var candidate = Path.Combine(dir, "shell.efi");
            return File.Exists(candidate) ? candidate : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Deletes this Environment's own UEFI NVRAM file and FAT
    /// boot staging folder, if either exists - called from VmService.Delete
    /// (this is internal UEFI state with no meaning once its own
    /// Environment is gone, unlike a disk, which deliberately survives -
    /// see AppPaths.NvramDir/UefiBootDir's own remarks). A static method,
    /// not an instance one: deleting an Environment never needs a running
    /// VmProcessManager instance's own _running dictionary, only these two
    /// paths.</summary>
    /// <summary>The "Firmware / UEFI" New Environment template's own
    /// defaults (roadmap item 4) - a plain static method, not inlined
    /// into MainWindow.xaml.cs's own NewButton_Click, specifically so
    /// UHP.SelfTest can exercise it directly: two real bugs
    /// (Display staying "gtk" instead of "console", confirmed directly
    /// by hand - and, separately, OvmfLocator never finding choco's own
    /// bundled OVMF at all, fixed there) slipped through exactly
    /// because nothing had ever created a draft Environment this way
    /// and checked the result before this method existed. OVMF needs
    /// q35/x86_64 specifically (see StartAsync's own compatibility
    /// check); Kind = UefiApplication switches on Workload.EfiAppPath's
    /// own VisibleWhen; Display = "console" because every bit of this
    /// template's own UI/SelfTest/manual-test coverage is built around
    /// seeing the Shell/hello.efi output in this app's own terminal, not
    /// a separate QEMU window. UefiCodePath/UefiVarsTemplatePath are
    /// only filled in when OvmfLocator actually finds a build next to
    /// settings.QemuDir - left empty otherwise, same as every other
    /// optional path field in this app, for the user to Browse to by
    /// hand.</summary>
    public static void ApplyUefiTemplateDefaults(EnvironmentConfig vm, AppSettings settings)
    {
        vm.Platform.Architecture = "x86_64";
        vm.Platform.MachineType = "q35";
        vm.Workload.Kind = WorkloadKind.UefiApplication;
        vm.Firmware.UefiProfile = "OVMF";
        vm.Debug.Display = "console";
        if (OvmfLocator.FindDefault(settings.QemuDir, vm.Firmware.UefiProfile) is { } found)
        {
            vm.Firmware.UefiCodePath = found.CodePath;
            vm.Firmware.UefiVarsTemplatePath = found.VarsPath;
        }
    }

    public static void DeleteUefiState(string vmId)
    {
        // Recycled, not deleted outright - see CLAUDE.md's own "Real
        // user data" section and RecycleBin's own remarks. The NVRAM
        // file in particular can carry real, non-trivially-regenerable
        // state (boot order, Secure Boot keys, ...); the FAT boot
        // staging folder is only ever a disposable copy of the user's
        // own EfiAppPath, but there is no reason to treat it
        // differently here.
        try { RecycleBin.Delete(Path.Combine(AppPaths.NvramDir, vmId + ".fd"), RecycleBinFallbackLocation.CentralizedAppData); }
        catch (Exception) { }
        try { RecycleBin.Delete(Path.Combine(AppPaths.UefiBootDir, vmId), RecycleBinFallbackLocation.CentralizedAppData); }
        catch (Exception) { }
    }

    /// <summary>Closes this Environment's own console connection (if any)
    /// without touching the Environment itself - QEMU's own chardev
    /// socket keeps listening regardless ("server=on,wait=off"), so a
    /// later TryReattach can simply reconnect. Used by
    /// UHP.SelfTest to accurately exercise that reconnect: a real
    /// app restart closes this same socket from the OS side the instant
    /// the old process's own handles go away, which nothing else would
    /// ever do inside one continuously-running SelfTest process. A no-op
    /// for a VM that is not running, or not in console mode.</summary>
    /// <summary>Quits the real qemu-system-*.exe process cleanly via its
    /// own QMP "quit" command, instead of SIGKILL (ForceStop) - lets the
    /// process (and whatever pflash/disk writes it still had buffered)
    /// exit through its own normal path rather than being killed
    /// outright. Used by UHP.SelfTest to compare NVRAM
    /// persistence across an abrupt kill vs. a clean exit specifically -
    /// not wired to any UI action today: ForceStop (SIGKILL) remains
    /// this app's own only real "stop it now" path for an Environment
    /// with no graceful OS-level shutdown of its own to ask for instead
    /// (see Workload.SupportsGracefulShutdown).</summary>
    public async Task<bool> QuitViaQmpAsync(string vmId)
    {
        if (!_running.TryGetValue(vmId, out var running)) return false;
        try
        {
            await using var qmp = new QmpClient();
            await qmp.ConnectAsync(running.QmpPort).ConfigureAwait(false);
            await qmp.QuitAsync().ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void DisconnectConsole(string vmId)
    {
        if (!_running.TryGetValue(vmId, out var running)) return;
        try { running.ConsoleClient?.Dispose(); } catch (Exception) { }
        running.ConsoleClient = null;
    }

    /// <summary>"Reset UEFI variables" (EnvironmentDetail) - deletes this
    /// Environment's own NVRAM file so the next Start copies a fresh one
    /// from Firmware.UefiVarsTemplatePath again. Refuses while running:
    /// a live QEMU process has that exact file open/mapped at that point,
    /// and deleting it out from under one would be at best a no-op
    /// (Windows keeps the open handle valid regardless) and at worst
    /// surprising - same reasoning as EnvironmentEditWindow's own
    /// Edit-while-running refusal.</summary>
    public string ResetUefiVariables(EnvironmentConfig vm)
    {
        if (IsRunning(vm.Id)) return "Stop the Environment before resetting its UEFI variables.";
        var nvramPath = Path.Combine(AppPaths.NvramDir, vm.Id + ".fd");
        try
        {
            // Recycled, not deleted outright - see CLAUDE.md's own
            // "Real user data" section.
            var outcome = RecycleBin.Delete(nvramPath, RecycleBinFallbackLocation.CentralizedAppData);
            if (outcome == RecycleOutcome.Failed)
                return "Could not reset UEFI variables: the Recycle Bin operation failed.";
            var suffix = outcome == RecycleOutcome.MovedToAppTrash
                ? " (the Recycle Bin was not usable - the old variables were moved to the app's own trash instead)"
                : "";
            return $"UEFI variables reset{suffix} - a fresh copy will be made from the vars template the next time this Environment starts.";
        }
        catch (Exception ex)
        {
            return $"Could not reset UEFI variables: {ex.Message}";
        }
    }

    /// <summary>The main disk's own stable QMP block-node name (issue
    /// #66) - without this, QEMU assigns one itself, which a snapshot
    /// operation's own "devices"/"vmstate" QMP arguments would otherwise
    /// have no reliable way to name. One QEMU process per VM, so reusing
    /// the same literal across every VM started is not a collision -
    /// each process has its own, separate block-node namespace.</summary>
    public const string MainDiskNodeName = "uhp-disk0";

    /// <summary>internal, not private, only so UHP.SelfTest's own golden-
    /// argv baseline (phase 1 PR 2, vision/NEXT.md's command-preview open
    /// item) can call the real argument logic directly with placeholder
    /// ports/paths - no other caller outside this class, same as before.</summary>
    internal static List<string> BuildArguments(EnvironmentConfig vm, int qmpPort, int? vncPort, int? gdbPort, int? consolePort, string? uefiNvramPath, string? uefiFatBootDir)
    {
        var args = new List<string>
        {
            "-name", vm.Name,
            "-m", vm.Platform.MemoryMB.ToString(),
            "-smp", vm.Platform.CpuCores.ToString(),
            "-accel", vm.Platform.Accelerator,
            "-qmp", $"tcp:127.0.0.1:{qmpPort},server,nowait",
            "-boot", $"order={vm.Workload.BootOrder}",
            // Every QEMU VM now starts paused at reset, resumed only once
            // this app's own QMP connection is confirmed up (StartAsync's
            // own cont call) - closes a real race where a very short-lived
            // guest (e.g. a trivial bare-metal ELF) could run to completion
            // and exit before the QMP retry loop ever connected at all,
            // confirmed directly: that guest exits at ~360ms, well inside
            // QMP's own several-second retry budget, yet QMP never once
            // connected in 10+ seconds of trying - not a slow QMP, a guest
            // that could never be seen running before it was already gone.
            "-S",
            // fix/qemu-console-logfile: the actual fix for an RST losing a
            // fast-exiting guest's own last console bytes (confirmed
            // directly, 2026-12-28: Winsock discards unread data on an
            // RST, which a fast guest's own process exit triggers the
            // instant QEMU closes the socket). Replaces an earlier
            // approach (a QEMU chardev "logfile=" tap read back after
            // exit) that turned out to recover actively WRONG data, not
            // just missing data - confirmed directly, same date, via a
            // standalone QEMU invocation with no UHP code involved at all
            // (no retry logic, no second writer): QEMU 11.1.0's own
            // chardev fan-out between a live socket and a logfile tap
            // corrupts (duplicates/transposes) bytes under this exact
            // fast-output pattern, and a guest-side UART-discipline fix
            // (polling LSR.THRE before every THR write, see examples/
            // baremetal-hello/hello.c's own wait_for_thre) did not help
            // either - QEMU's 16550 model reports THRE as available
            // effectively instantly, so the corruption is not a guest
            // transmit overrun. "-no-shutdown" instead stops QEMU from
            // ever exiting the process on its own at all: a guest
            // shutdown request (ACPI power-down, the sifive_test
            // finisher, semihosting exit, ...) now only pauses the
            // machine (QMP query-status reports "shutdown", confirmed
            // directly to carry the guest's own pass/fail exit code
            // through to the real process exit code once this app itself
            // asks QEMU to "quit" - see WatchForGuestShutdownAsync) -
            // the socket is never closed out from under a pump that has
            // not finished draining it yet, so there is no RST left to
            // recover from in the first place. A guest-initiated reboot
            // (the sifive_test RESET pattern, or any other) is a
            // completely separate QMP event ("RESET", not "SHUTDOWN")
            // and is unaffected - confirmed directly, same date.
            "-no-shutdown",
        };

        // Several architectures have no usable default machine type/firmware
        // (aarch64/arm/riscv* in particular need -M explicitly to boot
        // anything) - see Platform.MachineType/Firmware.FirmwarePath and
        // ARCHITECTURE_AUDIT.md's recommendation #3. Both are opt-in and
        // empty for every VM saved before these fields existed, so this
        // changes nothing for an x86_64 VM relying on QEMU's own default.
        if (!string.IsNullOrWhiteSpace(vm.Platform.MachineType))
        {
            args.Add("-M");
            args.Add(vm.Platform.MachineType);
        }
        if (uefiNvramPath != null)
        {
            // OVMF's own boot mechanism - two pflash drives, never -bios
            // at all. PrepareUefiState already refused to start the
            // process if UefiCodePath/the Architecture+MachineType
            // combination were not all in order, so these are known-good
            // by the time BuildArguments runs.
            args.Add("-drive"); args.Add($"if=pflash,format=raw,readonly=on,file={vm.Firmware.UefiCodePath}");
            args.Add("-drive"); args.Add($"if=pflash,format=raw,file={uefiNvramPath}");
        }
        else if (!string.IsNullOrWhiteSpace(vm.Workload.ElfPath))
        {
            // A bare-metal ELF has no firmware/bootloader at all -
            // Firmware.FirmwarePath has no meaning for this workload and
            // is ignored (never combined with Workload.ElfPath in the UI
            // either, but this is the actual enforcement point).
            args.Add("-bios");
            args.Add("none");
        }
        else if (!string.IsNullOrWhiteSpace(vm.Firmware.FirmwarePath))
        {
            args.Add("-bios");
            args.Add(vm.Firmware.FirmwarePath);
        }

        if (vm.Debug.Display == "console" && consolePort.HasValue)
        {
            // No gtk/sdl window at all - the guest's serial port (COM1)
            // is reachable over a local TCP chardev socket, which
            // ConsoleWindow then shows live (StartAsync connects right
            // after launching the process). Deliberately NOT "-serial
            // stdio" with this process's own stdio redirected, the way
            // this worked before: confirmed directly that on Windows, a
            // bare \r or \n written to that redirected pipe is silently
            // dropped before QEMU's own chardev ever sees it (every other
            // byte, including Backspace, goes through fine) - harmless
            // for a Linux guest's own tty (icrnl converts \r itself,
            // guest-side, regardless), but fatal for a UEFI Shell
            // Environment (roadmap item 4), which needs a bare CR to
            // submit a command and has no tty layer to do that
            // translation for it. The same bytes over this TCP socket
            // instead (confirmed directly, both plain and through this
            // app's own SendInput/SendPacedAsync) do not have this
            // problem - see UHP/ARCHITECTURE_AUDIT.md's own note.
            // A real bonus, not just a workaround: "server=on,wait=off"
            // keeps this socket listening regardless of who (if anyone)
            // is connected, so a VM reattached after this app restarts
            // can reconnect and show live output again too (TryReattach) -
            // something the old stdio pipe could never do, since that
            // pipe belonged to the app instance that is now gone.
            // "-monitor none" keeps QEMU's human monitor from also trying
            // to multiplex onto this same chardev; QMP (above) is this
            // app's only control channel either way.
            args.Add("-display"); args.Add("none");
            var chardev = $"socket,id=consolesock,host=127.0.0.1,port={consolePort},server=on,wait=off";
            args.Add("-chardev"); args.Add(chardev);
            args.Add("-serial"); args.Add("chardev:consolesock");
            args.Add("-monitor"); args.Add("none");
        }
        else if (vm.Debug.Display == "vnc" && vncPort.HasValue)
        {
            // No gtk/sdl window at all either - the guest's screen is only
            // reachable over VNC, on its own TCP port. Unlike gtk/sdl,
            // closing a VNC client can never stop this VM: there is no
            // window for QEMU to treat a close as a quit signal for in
            // the first place. See RunningVm.VncPort's own remarks.
            args.Add("-display"); args.Add("none");
            args.Add("-vnc"); args.Add($"127.0.0.1:{vncPort - 5900}");
        }
        else
        {
            args.Add("-display"); args.Add(vm.Debug.Display);
        }

        if (!string.IsNullOrWhiteSpace(vm.Workload.DiskPath))
        {
            args.Add("-drive");
            args.Add($"file={vm.Workload.DiskPath},format={GuessFormat(vm.Workload.DiskPath)},if=virtio,node-name={MainDiskNodeName}");
        }

        if (!string.IsNullOrWhiteSpace(vm.Workload.CdromPath))
        {
            args.Add("-cdrom");
            args.Add(vm.Workload.CdromPath);
        }

        if (uefiFatBootDir != null)
        {
            // QEMU's own virtual FAT block device - the directory's
            // contents (just EFI/BOOT/BOOTX64.EFI, see PrepareUefiState)
            // served live as a FAT filesystem, no actual disk image file
            // involved. if=virtio to match Workload.DiskPath's own
            // interface choice above, for the same reason: one interface
            // convention, not a different one just for this drive.
            args.Add("-drive");
            args.Add($"file=fat:rw:{uefiFatBootDir},format=raw,if=virtio");
        }

        // Boots this kernel directly, bypassing firmware/bootloader -
        // same -kernel/-initrd/-append trio riscv-emu's own --kernel/
        // --initrd/--append always use, now first-class Workload fields
        // for QEMU too instead of needing them hand-typed into
        // ExtraArgs (see EnvironmentMigration's own v1-to-v2 step for
        // an Environment that already had them there).
        if (!string.IsNullOrWhiteSpace(vm.Workload.ElfPath))
        {
            // No -initrd/-append: a bare-metal ELF has no kernel boot
            // protocol for either of those to be part of. QEMU's own ELF
            // loader respects the file's own e_entry regardless of our
            // own riscv-emu's --elf flag even existing - same loader,
            // same entry point, on both engines.
            args.Add("-kernel");
            args.Add(vm.Workload.ElfPath);
        }
        else if (!string.IsNullOrWhiteSpace(vm.Workload.KernelPath))
        {
            args.Add("-kernel");
            args.Add(vm.Workload.KernelPath);
            if (!string.IsNullOrWhiteSpace(vm.Workload.InitrdPath)) { args.Add("-initrd"); args.Add(vm.Workload.InitrdPath); }
            if (!string.IsNullOrWhiteSpace(vm.Workload.KernelCmdline)) { args.Add("-append"); args.Add(vm.Workload.KernelCmdline); }
        }

        if (gdbPort.HasValue)
        {
            // tcp::<port> binds every interface by default in real QEMU;
            // 127.0.0.1:<port> is loopback only - deliberately, same as
            // riscv-emu's own --gdb (a debug stub that can read/write
            // arbitrary guest memory has no business listening on
            // anything else).
            args.Add("-gdb");
            args.Add($"tcp:127.0.0.1:{gdbPort}");
            if (vm.Debug.GdbWaitForDebugger) args.Add("-S");
        }

        if (vm.Platform.NetworkMode == "user")
        {
            // v1.0 roadmap item 3 (#67): one ",hostfwd=<protocol>:
            // <hostaddress>:<hostport>-:<guestport>" clause per rule,
            // appended onto the same -netdev user argument QEMU already
            // gets - hostfwd is a netdev sub-option, not a separate flag.
            // ValidatePortForwards below is assumed already clean by the
            // time this runs (StartAsync/ClassicEditorModel/
            // DeveloperEditorModel.TryApplyTo all call it first) - this
            // is pure string-building, no validation of its own.
            var netdev = "user,id=net0";
            foreach (var rule in vm.Platform.PortForwards)
            {
                var hostAddress = string.IsNullOrWhiteSpace(rule.HostAddress) ? "127.0.0.1" : rule.HostAddress;
                netdev += $",hostfwd={rule.Protocol}:{hostAddress}:{rule.HostPort}-:{rule.GuestPort}";
            }
            args.Add("-netdev");
            args.Add(netdev);
            args.Add("-device");
            args.Add($"{NicModelFor(vm.Platform.MachineType)},netdev=net0");
        }
        else
        {
            args.Add("-nic");
            args.Add("none");
        }

        if (!string.IsNullOrWhiteSpace(vm.Workload.ExtraArgs))
            args.AddRange(ArgumentTokenizer.Split(vm.Workload.ExtraArgs));

        return args;
    }

    /// <summary>Which -device model to plug into the -netdev user,id=net0
    /// backend BuildArguments already builds, per Platform.MachineType
    /// (not Architecture - the same "virt" machine type is used by both
    /// riscv64 and aarch64 here, and neither has a PCI/PCIe-capable guest
    /// driver available to this project's own kernel builds: riscv-emu's
    /// own virtual hardware is MMIO-only, and linux-riscv-emu.config
    /// explicitly carries "# CONFIG_PCI is not set" for exactly that
    /// reason). e1000 (a PCI NIC) can never be probed there, leaving the
    /// guest with no eth0 at all (confirmed directly, 2026-12-31: real
    /// qemu-system-riscv64's own "-M virt" attaches no default NIC
    /// whatsoever when no -nic/-netdev/-device is given at all - this is
    /// not a case of some other default silently working instead).
    /// virtio-net-device is the MMIO-transport equivalent already wired
    /// to a free virtio-mmio-bus.N slot by the "-M virt" machine itself
    /// (confirmed directly via QMP's own "info qtree"). Every other
    /// machine type (q35/pc, or blank) keeps e1000, unchanged and already
    /// covered by this project's existing golden-argv tests - same
    /// OrdinalIgnoreCase convention ValidateUefiCompatibility already
    /// uses for this same field.</summary>
    internal static string NicModelFor(string machineType) =>
        string.Equals(machineType, "virt", StringComparison.OrdinalIgnoreCase) ? "virtio-net-device" : "e1000";

    private static string GuessFormat(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".qcow2" => "qcow2",
        ".vmdk" => "vmdk",
        ".vdi" => "vdi",
        ".vhdx" => "vhdx",
        _ => "raw",
    };
}
