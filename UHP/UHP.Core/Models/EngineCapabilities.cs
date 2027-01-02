namespace UHP.Core.Models;

/// <summary>What an engine can actually do - vision/VISION.md's roadmap
/// item 1 ("capabilities"). Distinct from VmHardwareDescription's own
/// SupportsGuestDetail/SupportsSpeedMetric (display-ready facts about one
/// particular running Environment) - this is static, per-engine, and
/// read by EnvironmentEditWindow/NewEnvironmentTypeWindow to decide which
/// templates and config-schema groups make sense for a given engine,
/// before any Environment exists yet to ask GetHardwareDescription about.</summary>
public record EngineCapabilities(
    /// <summary>Multiple display backends to choose from (QEMU: gtk/sdl/
    /// console/vnc) vs. a single, fixed console (riscv-emu).</summary>
    bool SupportsMultipleDisplayModes,
    bool SupportsDisk,
    bool SupportsCdrom,
    bool SupportsKernelBoot,
    bool SupportsMachineType,
    bool SupportsFirmware,
    bool SupportsNetwork,
    /// <summary>More than one CPU core - riscv-emu is fixed at one hart.</summary>
    bool SupportsSmp,
    bool SupportsGuestDetail,
    bool SupportsSpeedMetric,
    /// <summary>A bare ELF workload with no kernel/firmware (the
    /// "Bare-metal / Embedded" template) and a GDB stub to attach a
    /// debugger to it - roadmap item 3. True for both engines today.</summary>
    bool SupportsBareMetalElf,
    /// <summary>UEFI firmware (OVMF, with its own per-Environment NVRAM)
    /// and a .efi application workload - the "Firmware / UEFI" template,
    /// roadmap item 4. QEMU only: riscv-emu has no UEFI firmware of its
    /// own and no x86_64 support to run one on regardless.</summary>
    bool SupportsUefi,
    /// <summary>qcow2 internal snapshots (issue #66) - QEMU only: this is
    /// QMP's own job-based snapshot-save/-load/-delete (live) plus
    /// qemu-img's own "snapshot" subcommand (stopped), neither of which
    /// riscv-emu has an equivalent of at all (its own disk support is
    /// always a flat raw image, with no internal-snapshot format). This
    /// is engine-level only, the same as every other capability here - a
    /// raw-backed QEMU disk is a separate, per-Environment runtime check
    /// (Services.DiskImageService.LooksLikeQcow2), not baked in here.</summary>
    bool SupportsSnapshots);
