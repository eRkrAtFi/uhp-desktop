using System;
using System.Collections.Generic;
using System.Linq;
using UHP.Core.Models;
using UHP.Core.Services;

namespace UHP.Core.Editors;

/// <summary>Which field a DeveloperEditorModel.TryApplyTo failure
/// belongs to - see ClassicEditorField's own remarks for why this
/// exists instead of a bare message.</summary>
public enum DeveloperEditorField
{
    Name,
    Memory,
    Cpu,
    Elf,
    Kernel,
    ShutdownCommand,
    Disk,
    UefiCode,
    UefiVars,
    Architecture,
    PortForwards,
    General,
}

/// <summary>The "Kernel/bootloader"/"Bare-metal" editor's
/// (DeveloperEditor.xaml.cs, UX-2 PR 4 item 3) own load/validate/save
/// mapping, pulled out into a class with no WPF dependency - see
/// ClassicEditorModel's own remarks for why (UHP.SelfTest needs this to
/// exercise the real mapping, not a second copy of it). Switching
/// EngineId never clears a field the new engine does not use (plan's
/// own explicit requirement, see DeveloperEditor's own class remarks) -
/// TryApplyTo only ever writes the QEMU-specific fields when EngineId
/// is "Qemu", exactly like DeveloperEditor.TryApply did, so a field
/// belonging to whichever engine is not currently selected is left
/// exactly as EnvironmentConfig already had it.</summary>
public sealed class DeveloperEditorModel
{
    public string Name = "";
    public string Description = "";

    /// <summary>"Qemu" or "RiscvEmu" - matches IEngine.Id, not the
    /// EngineCombo's own display text ("riscv-emu").</summary>
    public string EngineId = "Qemu";

    public string Architecture = "";
    public string MachineType = "";
    public int MemoryMB;
    public int CpuCores;
    public string Accelerator = "";

    public WorkloadKind WorkloadKind;

    public string ElfPath = "";
    public string EfiAppPath = "";
    public string KernelPath = "";
    public string InitrdPath = "";
    public string KernelCmdline = "";
    public string ShutdownCommand = "";
    public string DiskPath = "";
    public string CdromPath = "";
    public string BootOrder = "";
    public string ExtraArgs = "";

    /// <summary>True = the Firmware "Override" panel is open (a
    /// previous session, or a loaded pre-existing Environment, made a
    /// deliberate manual Firmware choice - see FromConfig's own
    /// hasManualFirmware check). False = Firmware is fully automatic,
    /// per WorkloadKind - see TryApplyTo's own "Automatic" branch.</summary>
    public bool FirmwareOverrideEnabled;

    public string FirmwarePath = "";
    public string UefiProfile = "";
    public string UefiCodePath = "";
    public string UefiVarsTemplatePath = "";

    public string Display = "";
    public bool ConvertLfToCrlf;
    public int GdbPort;
    public bool GdbEnabled;
    public bool GdbWaitForDebugger;

    /// <summary>v1.0 roadmap item 3 (#67), QEMU only (riscv-emu has no
    /// hostfwd equivalent - see PortForward's own remarks). Written to
    /// env.Platform.PortForwards only when IsQemu (see WriteTo) -
    /// switching Engine to riscv-emu never clears this, same "preserve
    /// in case the user switches back" rule every other QEMU-only field
    /// here already follows (see UnusedFieldsFor).</summary>
    public List<PortForward> PortForwards = new();

    public bool IsQemu => EngineId != "RiscvEmu";

    /// <summary>Which architecture ArchitectureCombo should show after
    /// switching to <paramref name="engineId"/>, given each engine's own
    /// last-used architecture - the actual fix for a live bug (manual
    /// test feedback, 2026-12-19): QEMU -&gt; riscv-emu -&gt; QEMU left
    /// Architecture on "riscv64". QEMU also ships qemu-system-riscv64.exe,
    /// so riscv64 is a perfectly valid QEMU architecture too - "whatever
    /// the combo already shows" kept it instead of restoring the
    /// original x86_64, and the resulting config (qemu-system-riscv64
    /// with an x86 OVMF/q35 machine type) was not even a combination
    /// QEMU can run. A tiny static, WPF-free function so UHP.SelfTest
    /// can exercise the exact decision DeveloperEditor's own
    /// EngineCombo_SelectionChanged makes, not a UI-only copy of
    /// it.
    ///
    /// <paramref name="lastQemuArchitecture"/> is null when Qemu has never
    /// actually been visited for real in this editing session (a
    /// riscv-emu-only draft, like the "Bare-metal / embedded" wizard card
    /// produces, never had one) - in that case, rather than always
    /// falling back to the hardcoded x86_64 placeholder, the architecture
    /// just left behind (<paramref name="leavingArchitecture"/>) is kept
    /// if this Qemu install actually ships a binary for it
    /// (<paramref name="qemuArchitectures"/> - e.g. riscv-emu's own
    /// riscv64 carries over to qemu-system-riscv64.exe). Manual test
    /// feedback, 2026-12-29: without this, the "Bare-metal / embedded"
    /// card's own riscv-emu draft switched to Qemu always landed on
    /// x86_64 with Machine type blank, never the riscv64 it was already
    /// running - not even an invalid combination, just a silently
    /// discarded one.</summary>
    public static string ArchitectureForEngine(string engineId, string? lastQemuArchitecture, string lastRiscvArchitecture,
        string? leavingArchitecture = null, System.Collections.Generic.IReadOnlyList<string>? qemuArchitectures = null)
    {
        if (engineId == "RiscvEmu") return lastRiscvArchitecture;
        if (!string.IsNullOrWhiteSpace(lastQemuArchitecture)) return lastQemuArchitecture;
        if (leavingArchitecture != null && qemuArchitectures != null &&
            qemuArchitectures.Contains(leavingArchitecture, StringComparer.OrdinalIgnoreCase))
            return leavingArchitecture;
        return "x86_64";
    }

    public static DeveloperEditorModel FromConfig(EnvironmentConfig env)
    {
        return new DeveloperEditorModel
        {
            Name = env.Name,
            Description = env.Description,
            EngineId = env.EngineId,
            Architecture = env.Platform.Architecture,
            MachineType = env.Platform.MachineType,
            MemoryMB = env.Platform.MemoryMB,
            CpuCores = env.Platform.CpuCores,
            Accelerator = env.Platform.Accelerator,
            WorkloadKind = env.Workload.Kind,
            ElfPath = env.Workload.ElfPath,
            EfiAppPath = env.Workload.EfiAppPath,
            KernelPath = env.Workload.KernelPath,
            InitrdPath = env.Workload.InitrdPath,
            KernelCmdline = env.Workload.KernelCmdline,
            ShutdownCommand = string.IsNullOrWhiteSpace(env.Workload.ShutdownCommand) ? "poweroff" : env.Workload.ShutdownCommand,
            DiskPath = env.Workload.DiskPath,
            CdromPath = env.Workload.CdromPath,
            BootOrder = env.Workload.BootOrder,
            ExtraArgs = env.Workload.ExtraArgs,
            FirmwareOverrideEnabled = env.Firmware.ManualOverride,
            FirmwarePath = env.Firmware.FirmwarePath,
            UefiProfile = env.Firmware.UefiProfile,
            UefiCodePath = env.Firmware.UefiCodePath,
            UefiVarsTemplatePath = env.Firmware.UefiVarsTemplatePath,
            Display = env.Debug.Display,
            ConvertLfToCrlf = env.Debug.ConvertLfToCrlf,
            GdbPort = env.Debug.GdbPort,
            GdbEnabled = env.Debug.GdbEnabled,
            GdbWaitForDebugger = env.Debug.GdbWaitForDebugger,
            PortForwards = env.Platform.PortForwards.Select(r => new PortForward { Protocol = r.Protocol, HostAddress = r.HostAddress, HostPort = r.HostPort, GuestPort = r.GuestPort }).ToList(),
        };
    }

    /// <summary>Which already-set field labels the just-chosen
    /// <paramref name="newEngineId"/> would not use - DeveloperEditor's
    /// own EngineCombo_SelectionChanged warning banner, read off this
    /// model instead of WPF controls so it stays in lockstep with
    /// TryApplyTo's own idea of which fields are QEMU-only.</summary>
    public System.Collections.Generic.List<string> UnusedFieldsFor(string newEngineId)
    {
        var lost = new System.Collections.Generic.List<string>();
        if (newEngineId != "RiscvEmu") return lost;
        if (!string.IsNullOrWhiteSpace(MachineType)) lost.Add("Machine type");
        if (Accelerator == "whpx") lost.Add("Accelerator (whpx)");
        if (!string.IsNullOrWhiteSpace(FirmwarePath) || !string.IsNullOrWhiteSpace(UefiProfile)) lost.Add("Firmware");
        if (!string.IsNullOrWhiteSpace(CdromPath)) lost.Add("CD-ROM / ISO");
        if (!string.IsNullOrWhiteSpace(ExtraArgs)) lost.Add("Extra arguments");
        if (PortForwards.Count > 0) lost.Add("Port forwarding");
        return lost;
    }

    /// <summary>Validates, then writes every field this editor shows
    /// back into <paramref name="env"/> - mirrors DeveloperEditor.TryApply's
    /// own write order and gating exactly, including never clearing a
    /// field the current engine does not use. Returns false, with the
    /// failing field and message, on the first validation error -
    /// nothing is written to <paramref name="env"/> in that case.</summary>
    public bool TryApplyTo(EnvironmentConfig env, IVmService vmService, string qemuDir, out DeveloperEditorField errorField, out string errorMessage)
    {
        var name = Name.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            errorField = DeveloperEditorField.Name;
            errorMessage = "Name is required.";
            return false;
        }
        if (vmService.IsNameTaken(name, env.Id))
        {
            errorField = DeveloperEditorField.Name;
            errorMessage = $"An Environment named \"{name}\" already exists - choose a different name.";
            return false;
        }

        var isQemu = IsQemu;
        var kind = WorkloadKind;

        if (MemoryMB < (isQemu ? 16 : 1))
        {
            errorField = DeveloperEditorField.Memory;
            errorMessage = isQemu ? "Memory must be a number of MB, at least 16." : "Memory must be a positive number of MB.";
            return false;
        }

        if (isQemu && CpuCores < 1)
        {
            errorField = DeveloperEditorField.Cpu;
            errorMessage = "CPU cores must be a positive whole number.";
            return false;
        }

        // Manual test feedback, 2026-12-19: switching Engine QEMU ->
        // riscv-emu -> QEMU could leave Architecture on "riscv64" (see
        // ArchitectureForEngine's own remarks on why) with MachineType
        // still "q35" - q35/pc are x86_64-only machine types regardless
        // of firmware. Caught here too, at Save, rather than only once
        // Power On fails.
        if (isQemu)
        {
            var machineTrim = MachineType.Trim();
            var machineLower = machineTrim.ToLowerInvariant();
            var isX86OnlyMachine = machineLower == "q35" || machineLower == "pc";
            if (isX86OnlyMachine && !string.Equals(Architecture, "x86_64", StringComparison.OrdinalIgnoreCase))
            {
                errorField = DeveloperEditorField.Architecture;
                errorMessage = $"Machine type \"{machineTrim}\" only exists for x86_64 - pick x86_64, or clear Machine type.";
                return false;
            }

            // Phase 1 PR 2 (step 3): VmProcessManager.ResolveEffectiveFirmware
            // is the one place "Override on, or Automatic for a UEFI
            // application workload" gets resolved into an effective
            // Machine type/UEFI profile pair - the same call WriteTo
            // below makes to decide what to actually write, so validating
            // here can never again drift out of step with it the way a
            // hand-written mirror of its branching did (manual test
            // feedback: an Automatic UEFI application Saved with Machine
            // type "xyz" with no error at all, the #50 bug reached
            // through a firmware path the very first fix in this PR,
            // which only checked FirmwareOverrideEnabled/UefiProfile
            // directly, did not cover).
            //
            // Architecture is passed through exactly as the user set it -
            // ResolveEffectiveFirmware never touches it, and neither does
            // WriteTo any more (see its own remarks): an incompatible
            // Architecture is this validation's job to reject, not
            // something silently corrected on the way to being saved.
            var resolvedFirmware = VmProcessManager.ResolveEffectiveFirmware(machineTrim, FirmwareOverrideEnabled, UefiProfile, kind);
            if (VmProcessManager.ValidateUefiCompatibility(Architecture, resolvedFirmware.MachineType, resolvedFirmware.UefiProfile) is { } uefiCompatError)
            {
                errorField = DeveloperEditorField.Architecture;
                errorMessage = FirmwareOverrideEnabled
                    ? $"{uefiCompatError} Pick x86_64 and Machine type q35, or turn off the UEFI firmware override."
                    : $"{uefiCompatError} Pick x86_64 and Machine type q35 - a UEFI application always needs this combination.";
                return false;
            }

            if (VmProcessManager.ValidatePortForwards(PortForwards) is { } portForwardError)
            {
                errorField = DeveloperEditorField.PortForwards;
                errorMessage = portForwardError;
                return false;
            }
        }

        if (kind == WorkloadKind.BareMetalElf && string.IsNullOrWhiteSpace(ElfPath))
        {
            errorField = DeveloperEditorField.Elf;
            errorMessage = "Bare-metal ELF is required for this workload type.";
            return false;
        }

        if (kind == WorkloadKind.LinuxKernel && !isQemu && string.IsNullOrWhiteSpace(KernelPath))
        {
            errorField = DeveloperEditorField.Kernel;
            errorMessage = "Kernel Image is required for riscv-emu.";
            return false;
        }

        if (kind == WorkloadKind.LinuxKernel && !isQemu && string.IsNullOrWhiteSpace(ShutdownCommand))
        {
            errorField = DeveloperEditorField.ShutdownCommand;
            errorMessage = "Shutdown command is required.";
            return false;
        }

        var diskPath = DiskPath.Trim();
        if (!isQemu && !string.IsNullOrWhiteSpace(diskPath))
        {
            var riscvDiskField = vmService.GetConfigSchema("RiscvEmu").First(f => f.Key == "Workload.DiskPath");
            var diskError = riscvDiskField.Validate?.Invoke(diskPath);
            if (diskError != null)
            {
                errorField = DeveloperEditorField.Disk;
                errorMessage = diskError;
                return false;
            }
        }

        if (isQemu && FirmwareOverrideEnabled && !string.IsNullOrWhiteSpace(UefiProfile))
        {
            if (string.IsNullOrWhiteSpace(UefiCodePath))
            {
                errorField = DeveloperEditorField.UefiCode;
                errorMessage = "UEFI code is required when a UEFI profile is set.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(UefiVarsTemplatePath))
            {
                errorField = DeveloperEditorField.UefiVars;
                errorMessage = "UEFI vars template is required when a UEFI profile is set.";
                return false;
            }
        }

        WriteTo(env, qemuDir, diskPath);

        errorField = default;
        errorMessage = "";
        return true;
    }

    /// <summary>The actual field-writing half of TryApplyTo, pulled out
    /// so the Developer editor's own command preview
    /// (DeveloperEditor.xaml.cs UpdateCommandPreview, via ToPreviewConfig
    /// below) can get the exact same EnvironmentConfig a successful Save
    /// would produce - without this method ever being called a second
    /// time, hand-written, against the live UI controls instead (the
    /// drift risk that left the old command preview silently out of
    /// step with VmProcessManager.BuildArguments' own real logic, phase
    /// 1 PR 2's own vision/NEXT.md open item). Callable unconditionally
    /// once a caller has decided writing is safe - TryApplyTo only after
    /// every validation above passes, ToPreviewConfig always (a live-
    /// updating preview keeps rendering something for a draft that is
    /// not valid yet, the same way the old hand-written preview
    /// did).</summary>
    private void WriteTo(EnvironmentConfig env, string qemuDir, string diskPath)
    {
        var isQemu = IsQemu;
        var kind = WorkloadKind;

        env.Name = Name.Trim();
        env.Description = Description.Trim();
        env.EngineId = isQemu ? "Qemu" : "RiscvEmu";
        env.Workload.Kind = kind;
        env.Platform.Architecture = Architecture;
        env.Platform.MemoryMB = MemoryMB;
        if (isQemu)
        {
            env.Platform.CpuCores = CpuCores;
            env.Platform.MachineType = MachineType.Trim();
            env.Platform.Accelerator = Accelerator;
            env.Workload.CdromPath = CdromPath.Trim();
            env.Workload.BootOrder = BootOrder.Trim();
            env.Workload.ExtraArgs = ExtraArgs.Trim();
            env.Platform.PortForwards = PortForwards.Select(r => new PortForward { Protocol = r.Protocol, HostAddress = r.HostAddress, HostPort = r.HostPort, GuestPort = r.GuestPort }).ToList();
        }

        env.Workload.ElfPath = kind == WorkloadKind.BareMetalElf ? ElfPath.Trim() : env.Workload.ElfPath;
        if (kind == WorkloadKind.UefiApplication && isQemu) env.Workload.EfiAppPath = EfiAppPath.Trim();
        if (kind == WorkloadKind.LinuxKernel)
        {
            env.Workload.KernelPath = KernelPath.Trim();
            env.Workload.InitrdPath = InitrdPath.Trim();
            env.Workload.KernelCmdline = KernelCmdline.Trim();
            if (!isQemu) env.Workload.ShutdownCommand = ShutdownCommand.Trim();
        }
        env.Workload.DiskPath = diskPath;

        if (isQemu)
        {
            env.Firmware.ManualOverride = FirmwareOverrideEnabled;

            // Phase 1 PR 2 (step 3): the same ResolveEffectiveFirmware
            // call TryApplyTo's own validation already made above (before
            // ever reaching WriteTo) - sharing it here is what guarantees
            // the two can never drift into disagreement again. Note what
            // this does NOT do any more: it never touches
            // env.Platform.Architecture. Before this PR, both branches
            // below silently forced Architecture to "x86_64" whenever a
            // UEFI profile ended up set - harmless once validation above
            // already rejects every Architecture that would have needed
            // that forcing, but still a silent correction rather than a
            // validation error, and the one thing ToPreviewConfig (which
            // skips validation entirely, by design) could reach WriteTo
            // with ever since. Architecture is now always exactly what
            // the draft/env already had - env.Platform.Architecture is
            // set once, unconditionally, from the raw Architecture field
            // above, and nothing in this method writes it a second time.
            var resolvedFirmware = VmProcessManager.ResolveEffectiveFirmware(MachineType.Trim(), FirmwareOverrideEnabled, UefiProfile, kind);
            env.Platform.MachineType = resolvedFirmware.MachineType;
            env.Firmware.UefiProfile = resolvedFirmware.UefiProfile;

            if (FirmwareOverrideEnabled)
            {
                env.Firmware.FirmwarePath = FirmwarePath.Trim();
                env.Firmware.UefiCodePath = UefiCodePath.Trim();
                env.Firmware.UefiVarsTemplatePath = UefiVarsTemplatePath.Trim();
            }
            else if (kind == WorkloadKind.UefiApplication)
            {
                env.Firmware.FirmwarePath = "";
                if (OvmfLocator.FindDefault(qemuDir, "OVMF") is { } found)
                {
                    env.Firmware.UefiCodePath = found.CodePath;
                    env.Firmware.UefiVarsTemplatePath = found.VarsPath;
                }
            }
            else
            {
                // Automatic for Bare-metal ELF/Linux kernel, Override
                // off: no firmware override at all (bare-metal gets
                // -bios none straight from WorkloadKind, Linux kernel
                // just boots the default SeaBIOS) - manual test
                // feedback, 2026-12-19: the previous "leave Firmware
                // fields exactly as they already were" rule only ever
                // made sense for an EngineId switch (preserving a QEMU-
                // only field while riscv-emu is selected, in case the
                // user switches back), not for a workload-kind switch
                // within QEMU - applied here too, it let a UEFI
                // application's own auto-derived OVMF linger forever
                // once the workload type changed to something else,
                // with Command preview still showing pflash/edk2 lines
                // for a kind that no longer has any UEFI firmware at
                // all. Clearing here is what makes Firmware actually
                // follow kind automatically, the same way it already
                // did going the other way (into UEFI application,
                // just above). ResolveEffectiveFirmware already returned
                // UefiProfile="" for this branch (written above); only
                // the remaining Firmware fields need clearing here.
                env.Firmware.FirmwarePath = "";
                env.Firmware.UefiCodePath = "";
                env.Firmware.UefiVarsTemplatePath = "";
            }
        }

        env.Debug.Display = isQemu ? Display : "console";
        env.Debug.ConvertLfToCrlf = ConvertLfToCrlf;
        env.Debug.GdbEnabled = GdbEnabled;
        env.Debug.GdbWaitForDebugger = GdbWaitForDebugger;
        env.Debug.GdbPort = GdbPort;
    }

    /// <summary>A throwaway EnvironmentConfig reflecting exactly what is
    /// currently typed into the Developer editor - built via the same
    /// WriteTo that a real Save uses, skipping TryApplyTo's own
    /// validation entirely (a live-updating preview must keep rendering
    /// something sensible for a draft that is not valid yet: a blank
    /// path, Memory not yet a number, ...). Used only for
    /// VmProcessManager.PreviewArguments - never saved, never shown to
    /// vmService. <paramref name="qemuDir"/> matters here too - the
    /// "Automatic" UEFI application branch inside WriteTo re-derives
    /// UefiCodePath/UefiVarsTemplatePath from it via OvmfLocator, the
    /// same as a real Save would.</summary>
    public EnvironmentConfig ToPreviewConfig(string qemuDir)
    {
        var env = new EnvironmentConfig();
        WriteTo(env, qemuDir, diskPath: DiskPath.Trim());
        return env;
    }
}
