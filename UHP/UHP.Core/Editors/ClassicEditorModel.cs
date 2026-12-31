using System.Collections.Generic;
using System.Linq;
using UHP.Core.Models;
using UHP.Core.Services;

namespace UHP.Core.Editors;

/// <summary>Which field a ClassicEditorModel.TryApplyTo failure belongs
/// to - lets a WPF caller route the message to the matching inline
/// error TextBlock (ClassicEditor.xaml's own NameErrorText/
/// MemoryErrorText/CpuErrorText/GeneralErrorText) without this class
/// knowing anything about WPF.</summary>
public enum ClassicEditorField
{
    Name,
    Memory,
    Cpu,
    PortForwards,
    General,
}

/// <summary>The "Operating system" editor's (ClassicEditor.xaml.cs, UX-2
/// PR 4 item 2) own load/validate/save mapping between EnvironmentConfig
/// and the curated field subset that editor shows, pulled out into a
/// class with no WPF dependency at all (UHP.SelfTest deliberately only
/// references UHP.Core - see its own .csproj remarks - so it needs this
/// to exist here to exercise the real mapping logic, not a second copy
/// of it). ClassicEditor itself now just reads/writes this model's
/// properties instead of EnvironmentConfig directly; its own controls
/// hold no logic beyond that.</summary>
public sealed class ClassicEditorModel
{
    public string Name = "";
    public string Description = "";
    public string IsoPath = "";
    public string DiskPath = "";

    /// <summary>True = "Use existing disk" radio; false = "Create a new
    /// disk" radio. FromConfig infers this from whether DiskPath is
    /// already set - matches ClassicEditor's own constructor logic
    /// exactly (a loaded Environment with a disk already attached always
    /// opens on "existing", never "new").</summary>
    public bool UseExistingDisk;

    public int MemoryMB;
    public int CpuCores;
    public string MachineType = "";
    public string BootOrder = "";
    public string ExtraArgs = "";
    public string Accelerator = "";
    public string Display = "";
    public bool NetworkEnabled;

    /// <summary>True = UEFI radio; false = BIOS (legacy SeaBIOS) radio.</summary>
    public bool UseUefi;

    /// <summary>v1.0 roadmap item 3 (#67) - the 3 fixed presets the
    /// Classic editor offers (SSH/HTTP/RDP), per the agreed design: TCP
    /// only, guest port and protocol fixed per preset, only the host
    /// port is editable, host address is always 127.0.0.1 (no advanced
    /// override here - that is Developer-editor-only). Guest ports are
    /// each preset's own well-known port, not user-chosen.</summary>
    public const int SshGuestPort = 22;
    public const int HttpGuestPort = 80;
    public const int RdpGuestPort = 3389;

    public bool SshForwardEnabled;
    public int SshHostPort = 2222;
    public bool HttpForwardEnabled;
    public int HttpHostPort = 8080;
    public bool RdpForwardEnabled;
    public int RdpHostPort = 13389;

    public static ClassicEditorModel FromConfig(EnvironmentConfig env)
    {
        PortForward? FindByGuestPort(int guestPort) =>
            env.Platform.PortForwards.FirstOrDefault(r => r.Protocol == "tcp" && r.GuestPort == guestPort);

        var ssh = FindByGuestPort(SshGuestPort);
        var http = FindByGuestPort(HttpGuestPort);
        var rdp = FindByGuestPort(RdpGuestPort);
        var model = new ClassicEditorModel
        {
            SshForwardEnabled = ssh != null,
            SshHostPort = ssh?.HostPort ?? 2222,
            HttpForwardEnabled = http != null,
            HttpHostPort = http?.HostPort ?? 8080,
            RdpForwardEnabled = rdp != null,
            RdpHostPort = rdp?.HostPort ?? 13389,
        };
        model.CopyFieldsFromConfig(env);
        return model;
    }

    private void CopyFieldsFromConfig(EnvironmentConfig env)
    {
        Name = env.Name;
        Description = env.Description;
        IsoPath = env.Workload.CdromPath;
        DiskPath = env.Workload.DiskPath;
        UseExistingDisk = !string.IsNullOrWhiteSpace(env.Workload.DiskPath);
        MemoryMB = env.Platform.MemoryMB;
        CpuCores = env.Platform.CpuCores;
        MachineType = env.Platform.MachineType;
        BootOrder = env.Workload.BootOrder;
        ExtraArgs = env.Workload.ExtraArgs;
        Accelerator = env.Platform.Accelerator;
        Display = env.Debug.Display;
        NetworkEnabled = env.Platform.NetworkMode != "none";
        UseUefi = !string.IsNullOrWhiteSpace(env.Firmware.UefiProfile);
    }

    /// <summary>Validates, then writes every field this editor shows
    /// back into <paramref name="env"/> - mirrors ClassicEditor.TryApply's
    /// own write order exactly, including the OVMF-requires-x86_64/q35
    /// rule and the auto-locate-or-leave-empty UEFI code/vars behavior
    /// (same as VmProcessManager.ApplyUefiTemplateDefaults). Returns
    /// false, with the failing field and message, on the first
    /// validation error - nothing is written to <paramref name="env"/>
    /// in that case.</summary>
    public bool TryApplyTo(EnvironmentConfig env, IVmService vmService, string qemuDir, out ClassicEditorField errorField, out string errorMessage)
    {
        var name = Name.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            errorField = ClassicEditorField.Name;
            errorMessage = "Name is required.";
            return false;
        }
        if (vmService.IsNameTaken(name, env.Id))
        {
            errorField = ClassicEditorField.Name;
            errorMessage = $"An Environment named \"{name}\" already exists - choose a different name.";
            return false;
        }

        if (MemoryMB < 16)
        {
            errorField = ClassicEditorField.Memory;
            errorMessage = "Memory must be a number of MB, at least 16.";
            return false;
        }

        if (CpuCores < 1)
        {
            errorField = ClassicEditorField.Cpu;
            errorMessage = "CPU cores must be a positive whole number.";
            return false;
        }

        // No disk/ISO required to Save (repo owner's decision, 2026-12-18:
        // Name/Description alone should be saveable) - an Environment
        // with neither set still Saves; Power On is where a genuinely
        // unbootable configuration gets refused, with QEMU's own clear
        // "no bootable device" message, not a silent block here before
        // the user has even had a chance to attach media.
        var diskPath = DiskPath.Trim();

        // Phase 1 PR 2: computed and validated before anything below
        // writes to env - env is the same live Config reference every
        // other tab binds to (VmListItem.Config), not a disposable copy,
        // so a rejected Save must never leave it half-changed.
        var machineType = MachineType.Trim();
        var architecture = env.Platform.Architecture;
        var uefiProfile = "";
        if (UseUefi)
        {
            architecture = "x86_64";
            if (string.IsNullOrWhiteSpace(machineType)) machineType = "q35";
            uefiProfile = "OVMF";

            // Architecture is always forced to x86_64 and a blank Machine
            // type defaults to "q35" just above, but the "Show advanced"
            // Machine type override is still free text - typing anything
            // else there (e.g. "xyz") used to Save without error, only to
            // be refused once Power On actually ran VmProcessManager.
            // StartAsync's own Architecture/Machine type check (manual
            // test feedback on #50). Same shared check, called here too,
            // so the two paths can never again disagree.
            if (VmProcessManager.ValidateUefiCompatibility(architecture, machineType, uefiProfile) is { } uefiCompatError)
            {
                errorField = ClassicEditorField.General;
                errorMessage = $"{uefiCompatError} Clear the Machine type override, or set it to q35.";
                return false;
            }
        }

        var portForwards = new List<PortForward>();
        if (SshForwardEnabled) portForwards.Add(new PortForward { Protocol = "tcp", HostAddress = "127.0.0.1", HostPort = SshHostPort, GuestPort = SshGuestPort });
        if (HttpForwardEnabled) portForwards.Add(new PortForward { Protocol = "tcp", HostAddress = "127.0.0.1", HostPort = HttpHostPort, GuestPort = HttpGuestPort });
        if (RdpForwardEnabled) portForwards.Add(new PortForward { Protocol = "tcp", HostAddress = "127.0.0.1", HostPort = RdpHostPort, GuestPort = RdpGuestPort });
        if (VmProcessManager.ValidatePortForwards(portForwards) is { } portForwardError)
        {
            errorField = ClassicEditorField.PortForwards;
            errorMessage = portForwardError;
            return false;
        }

        env.Name = name;
        env.Description = Description.Trim();
        env.Workload.CdromPath = IsoPath.Trim();
        env.Workload.DiskPath = diskPath;
        env.Platform.MemoryMB = MemoryMB;
        env.Platform.CpuCores = CpuCores;
        env.Platform.NetworkMode = NetworkEnabled ? "user" : "none";
        env.Platform.MachineType = machineType;
        env.Platform.Accelerator = Accelerator;
        env.Platform.Architecture = architecture;
        env.Debug.Display = Display;
        env.Workload.BootOrder = BootOrder.Trim();
        env.Workload.ExtraArgs = ExtraArgs.Trim();
        env.Firmware.UefiProfile = uefiProfile;
        env.Platform.PortForwards = portForwards;

        if (UseUefi && OvmfLocator.FindDefault(qemuDir, "OVMF") is { } found)
        {
            env.Firmware.UefiCodePath = found.CodePath;
            env.Firmware.UefiVarsTemplatePath = found.VarsPath;
        }

        errorField = default;
        errorMessage = "";
        return true;
    }
}
