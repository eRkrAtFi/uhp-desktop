using System;
using System.Collections.Generic;
using UHP.Core.Models;

namespace UHP.Core.Services;

/// <summary>
/// Builds the riscv-emu.exe command line for one boot attempt. riscv-emu
/// itself now does the work this class used to do by hand - reading the
/// kernel Image header's text_offset, placing the initramfs and an
/// internally-generated DTB past it with margin, and setting pc/a0/a1/t3
/// the way boot/firmware.S expects (see src/main.c's setup_kernel_boot and
/// src/dtb.c) - so this is a thin argument-list builder now, the same role
/// boot/boot.sh plays for a terminal user, not a C# port of that logic.
/// </summary>
public static class RiscvEmuBoot
{
    public class BuildResult
    {
        public required string ExePath { get; init; }
        public required List<string> Arguments { get; init; }
    }

    /// <summary>consolePort is the already-resolved, freshly picked free
    /// port the guest UART's --console-port listens on - unlike gdbPort,
    /// every RiscvEmu VM gets one, not just a Debug.GdbEnabled-gated
    /// subset (see RiscvEmuProcessManager.Start/consolesock.c's own
    /// remarks on why this engine's console moved off stdio entirely).
    /// gdbPort is the already-resolved port (Debug.GdbPort's own value, or
    /// a freshly picked free one if that was 0) - null when
    /// Debug.GdbEnabled is not set. Resolving "any free port" is a host
    /// concern (TcpListener), not something this pure argument-list
    /// builder does itself - see RiscvEmuProcessManager.Start.</summary>
    public static BuildResult Build(EnvironmentConfig vm, string riscvEmuDir, int consolePort, int? gdbPort = null)
    {
        if (!RiscvEmuLocator.LooksLikeRiscvEmuDir(riscvEmuDir))
            throw new InvalidOperationException($"riscv-emu.exe or its boot/firmware.bin was not found in '{riscvEmuDir}'.");

        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(vm.Workload.ElfPath))
        {
            // No --firmware/--kernel/--initrd/--append at all: a
            // bare-metal ELF starts directly at its own e_entry in
            // M-mode, no kernel boot protocol involved (see --elf in
            // riscv-emu's own src/main.c).
            args.Add("--elf");
            args.Add(vm.Workload.ElfPath);
        }
        else if (!string.IsNullOrWhiteSpace(vm.Workload.KernelPath))
        {
            args.Add("--firmware"); args.Add(RiscvEmuLocator.FirmwarePath(riscvEmuDir));
            args.Add("--kernel"); args.Add(vm.Workload.KernelPath);
            if (!string.IsNullOrWhiteSpace(vm.Workload.InitrdPath)) { args.Add("--initrd"); args.Add(vm.Workload.InitrdPath); }
            if (!string.IsNullOrWhiteSpace(vm.Workload.KernelCmdline)) { args.Add("--append"); args.Add(vm.Workload.KernelCmdline.Trim()); }
        }
        else
        {
            // Workload.KernelPath is only RequiredWhen Kind == LinuxKernel
            // (see RiscvEmuProcessManager's own schema - a BareMetalElf
            // Workload needs ElfPath instead) - that is an editor-only
            // guard (EnvironmentEditWindow.OkButton_Click), not enforced
            // here before this fix. A VM saved before that field existed,
            // or built programmatically, could reach here with both
            // blank and would have gone on to actually launch riscv-emu
            // with a literal empty `--kernel ""` argument instead of
            // failing cleanly.
            throw new InvalidOperationException("Needs either a Bare-metal ELF or a Kernel Image - neither is set.");
        }
        if (!string.IsNullOrWhiteSpace(vm.Workload.DiskPath)) { args.Add("--disk"); args.Add(vm.Workload.DiskPath); }
        if (vm.Platform.NetworkMode == "user") args.Add("--net");
        // See consolesock.c's own doc comment: a persistent, reconnectable
        // TCP console, replacing this engine's old stdio-pipe UART. No
        // config field for this (unlike --gdb's Debug.GdbEnabled) - every
        // RiscvEmu VM gets one, always.
        args.Add("--console-port"); args.Add(consolePort.ToString());
        // #72 triage (2026-12-30): riscv-emu's own default wait for a first
        // client (2000ms, consolesock.c) is not always enough even for a
        // well-behaved caller - confirmed directly on a loaded CI runner.
        // UHP always connects right after launching this process
        // (ConnectConsoleSocketWithRetryAsync, already running by the time
        // this returns) and has its own independent, generous retry/give-up
        // budget (StartupRetryAttempts x StartupRetryDelayMs, 30s) with an
        // explicit process.Kill() if that's ever exhausted - so there is no
        // risk of an orphaned process waiting forever with nobody ever
        // going to connect; 0 here just removes riscv-emu's own, separate,
        // shorter timeout from the picture entirely.
        args.Add("--console-wait-ms"); args.Add("0");
        if (vm.Platform.MemoryMB > 0) { args.Add("--mem"); args.Add(((ulong)vm.Platform.MemoryMB * 1024UL * 1024UL).ToString()); }
        if (gdbPort.HasValue)
        {
            args.Add("--gdb"); args.Add(gdbPort.Value.ToString());
            if (vm.Debug.GdbWaitForDebugger) args.Add("--gdb-wait");
        }
        // Run until the guest halts itself or the user stops it, not until
        // an arbitrary instruction cap - unlike a `make compare` test run,
        // there is no self-terminating guest program to expect here.
        args.Add("--max"); args.Add(ulong.MaxValue.ToString());

        return new BuildResult { ExePath = RiscvEmuLocator.ExePath(riscvEmuDir), Arguments = args };
    }
}
