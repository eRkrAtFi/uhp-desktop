namespace QemuManager.Models;

/// <summary>Boot firmware - see vision/VISION.md's own data-model table
/// ("Firmware | Boot firmware and its state (flash image, NVRAM,
/// variables)"). UEFI/NVRAM state (UefiProfile and below) is roadmap item
/// 4 (UEFI development on x86_64); FirmwarePath predates it and still
/// covers every other firmware image this app passes via a plain -bios
/// (edk2 AAVMF for aarch64, OpenSBI for riscv64) - OVMF's own pflash-based
/// boot does not work that way (see VmProcessManager.StartAsync's own
/// UEFI compatibility check), hence a separate set of fields rather than
/// reusing FirmwarePath for it.</summary>
public class Firmware
{
    /// <summary>Passed as QEMU's -bios, e.g. an edk2 AAVMF build for
    /// aarch64 or an OpenSBI build for riscv64. Empty means none is passed -
    /// fine for x86_64 (QEMU's own SeaBIOS/OVMF default) or for booting a
    /// kernel directly (see Workload.KernelPath), but several machine
    /// types have no firmware of their own and need one to boot anything
    /// from disk/CD-ROM. Not used by riscv-emu (its own firmware stub,
    /// boot/firmware.bin, is fixed and not user-configurable). Ignored
    /// whenever UefiProfile below is set.</summary>
    public string FirmwarePath { get; set; } = "";

    /// <summary>"" (no UEFI - FirmwarePath above applies instead, or
    /// nothing), "OVMF", or "OVMF-SecureBoot" - the "Firmware / UEFI"
    /// template, roadmap item 4. Needs Platform.Architecture == "x86_64"
    /// and Platform.MachineType == "q35" (VmProcessManager.StartAsync
    /// refuses to start otherwise - OVMF's pflash-based boot does not
    /// work on QEMU's older "pc" chipset the way a plain -bios image
    /// does). Purely a label distinguishing intent/the default file name
    /// VmProcessManager looks for next to UefiCodePath - QEMU itself
    /// does not care which of the two this says; what matters is which
    /// actual files UefiCodePath/UefiVarsTemplatePath point at.</summary>
    public string UefiProfile { get; set; } = "";

    /// <summary>Path to the OVMF CODE file (e.g. "OVMF_CODE.fd" or,
    /// matching the rust-osdev/ovmf-prebuilt layout this project's own
    /// scripts/fetch-ovmf.ps1 uses, "code.fd"), mounted read-only as
    /// QEMU's first pflash drive. QEMU's own Windows builds do not bundle
    /// one (confirmed directly - see vision/NEXT.md), so this is usually
    /// typed in by hand, pointing at a separately-obtained OVMF build.
    /// Only meaningful when UefiProfile is set.</summary>
    public string UefiCodePath { get; set; } = "";

    /// <summary>Path to an OVMF VARS template file (e.g. "OVMF_VARS.fd"
    /// or "vars.fd"), copied once into this Environment's own NVRAM file
    /// (AppPaths.NvramDir, named by the Environment's own Id) the first
    /// time it starts, then left alone - never read directly by QEMU
    /// itself after that first copy. See VmProcessManager.ResetUefiVariables
    /// to force a fresh copy. Only meaningful when UefiProfile is set.</summary>
    public string UefiVarsTemplatePath { get; set; } = "";
}
