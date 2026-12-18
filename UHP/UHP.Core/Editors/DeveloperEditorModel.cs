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
    public int GdbPort;
    public bool GdbEnabled;
    public bool GdbWaitForDebugger;

    public bool IsQemu => EngineId != "RiscvEmu";

    public static DeveloperEditorModel FromConfig(EnvironmentConfig env)
    {
        var hasManualFirmware = !string.IsNullOrWhiteSpace(env.Firmware.FirmwarePath)
            || !string.IsNullOrWhiteSpace(env.Firmware.UefiProfile)
            || !string.IsNullOrWhiteSpace(env.Firmware.UefiCodePath)
            || !string.IsNullOrWhiteSpace(env.Firmware.UefiVarsTemplatePath);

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
            FirmwareOverrideEnabled = hasManualFirmware,
            FirmwarePath = env.Firmware.FirmwarePath,
            UefiProfile = env.Firmware.UefiProfile,
            UefiCodePath = env.Firmware.UefiCodePath,
            UefiVarsTemplatePath = env.Firmware.UefiVarsTemplatePath,
            Display = env.Debug.Display,
            GdbPort = env.Debug.GdbPort,
            GdbEnabled = env.Debug.GdbEnabled,
            GdbWaitForDebugger = env.Debug.GdbWaitForDebugger,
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

        env.Name = name;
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
            if (FirmwareOverrideEnabled)
            {
                env.Firmware.FirmwarePath = FirmwarePath.Trim();
                env.Firmware.UefiProfile = UefiProfile;
                env.Firmware.UefiCodePath = UefiCodePath.Trim();
                env.Firmware.UefiVarsTemplatePath = UefiVarsTemplatePath.Trim();
                if (!string.IsNullOrWhiteSpace(env.Firmware.UefiProfile))
                {
                    env.Platform.Architecture = "x86_64";
                    if (string.IsNullOrWhiteSpace(env.Platform.MachineType)) env.Platform.MachineType = "q35";
                }
            }
            else if (kind == WorkloadKind.UefiApplication)
            {
                env.Firmware.UefiProfile = "OVMF";
                env.Platform.Architecture = "x86_64";
                if (string.IsNullOrWhiteSpace(env.Platform.MachineType)) env.Platform.MachineType = "q35";
                if (OvmfLocator.FindDefault(qemuDir, "OVMF") is { } found)
                {
                    env.Firmware.UefiCodePath = found.CodePath;
                    env.Firmware.UefiVarsTemplatePath = found.VarsPath;
                }
            }
            // Else (Bare-metal ELF or Linux kernel, Override never
            // enabled): Firmware fields are left exactly as they already
            // were - never force-cleared, per DeveloperEditor's own class
            // remarks.
        }

        env.Debug.Display = isQemu ? Display : "console";
        env.Debug.GdbEnabled = GdbEnabled;
        env.Debug.GdbWaitForDebugger = GdbWaitForDebugger;
        env.Debug.GdbPort = GdbPort;

        errorField = default;
        errorMessage = "";
        return true;
    }
}
