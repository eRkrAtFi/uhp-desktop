using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace QemuManager.Services;

/// <summary>Suggests a default OVMF code/vars pair for the "Firmware /
/// UEFI" template (roadmap item 4) - "cesta ku code súboru (predvolene z
/// priečinka QEMU, ak existuje)" per the original request: probed once,
/// when that template is chosen (MainWindow.NewButton_Click, via
/// VmProcessManager.ApplyUefiTemplateDefaults), the same one-time-
/// suggestion-at-creation-time way IsBareMetal's own defaults are set
/// there, not a live ConfigField.DependsOn (AppSettings.QemuDir is not a
/// per-Environment field the schema could react to).
///
/// Reads QEMU's own firmware descriptor JSON (`share\firmware\*.json`,
/// QEMU's documented "firmware.json" schema - the exact files
/// `-machine ... -bios ...`'s own auto-selection already reads) instead
/// of guessing a filename convention - confirmed directly that choco's
/// own qemu package DOES bundle OVMF (an earlier guess at the filename,
/// "OVMF_CODE.fd"/"OVMF_VARS.fd", was simply wrong - the real files are
/// "edk2-x86_64-code.fd"/"edk2-i386-vars.fd", found and reported by
/// hand). Reading the JSON's own "mapping" instead of hardcoding either
/// name survives the next rename too, if QEMU ever does one again.</summary>
public static class OvmfLocator
{
    /// <summary>Returns (codePath, varsPath) for the first firmware
    /// descriptor under qemuDir\share\firmware that declares a UEFI
    /// interface for x86_64, with (uefiProfile == "OVMF-SecureBoot") or
    /// without ("OVMF") the "secure-boot" feature - or null if no such
    /// descriptor exists, or the files it points at are not actually
    /// present (an older/stripped-down QEMU package). Falls back to the
    /// exact filenames QEMU's own current descriptors use today, in
    /// case share\firmware itself is ever missing entirely.</summary>
    public static (string CodePath, string VarsPath)? FindDefault(string qemuDir, string uefiProfile)
    {
        var fromDescriptors = FindFromFirmwareDescriptors(qemuDir, uefiProfile);
        if (fromDescriptors != null) return fromDescriptors;

        var wantSecureBoot = uefiProfile == "OVMF-SecureBoot";
        var codeName = wantSecureBoot ? "edk2-x86_64-secure-code.fd" : "edk2-x86_64-code.fd";
        var shareDir = Path.Combine(qemuDir, "share");
        var codePath = Path.Combine(shareDir, codeName);
        var varsPath = Path.Combine(shareDir, "edk2-i386-vars.fd");
        return File.Exists(codePath) && File.Exists(varsPath) ? (codePath, varsPath) : null;
    }

    private static (string CodePath, string VarsPath)? FindFromFirmwareDescriptors(string qemuDir, string uefiProfile)
    {
        var firmwareDir = Path.Combine(qemuDir, "share", "firmware");
        if (!Directory.Exists(firmwareDir)) return null;

        var wantSecureBoot = uefiProfile == "OVMF-SecureBoot";
        var shareDir = Path.Combine(qemuDir, "share");

        foreach (var jsonPath in Directory.EnumerateFiles(firmwareDir, "*.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
                var root = doc.RootElement;

                if (!root.TryGetProperty("interface-types", out var interfaceTypes) ||
                    !interfaceTypes.EnumerateArray().Any(t => t.GetString() == "uefi"))
                    continue;

                if (!root.TryGetProperty("targets", out var targets) ||
                    !targets.EnumerateArray().Any(t => t.TryGetProperty("architecture", out var a) && a.GetString() == "x86_64"))
                    continue;

                var hasSecureBoot = root.TryGetProperty("features", out var features) &&
                    features.EnumerateArray().Any(f => f.GetString() == "secure-boot");
                if (hasSecureBoot != wantSecureBoot) continue;

                if (!root.TryGetProperty("mapping", out var mapping)) continue;
                var codeFileName = mapping.TryGetProperty("executable", out var exe) && exe.TryGetProperty("filename", out var cf) ? cf.GetString() : null;
                var varsFileName = mapping.TryGetProperty("nvram-template", out var nvram) && nvram.TryGetProperty("filename", out var vf) ? vf.GetString() : null;
                if (codeFileName == null || varsFileName == null) continue;

                // The JSON's own "filename" is the path QEMU itself
                // would use at runtime on the platform it was built for
                // (e.g. "/usr/local/share//edk2-x86_64-code.fd") - only
                // its basename is meaningful here; resolved against
                // qemuDir's own share\ folder, where choco's package
                // actually puts these files on Windows.
                var codePath = Path.Combine(shareDir, Path.GetFileName(codeFileName));
                var varsPath = Path.Combine(shareDir, Path.GetFileName(varsFileName));
                if (File.Exists(codePath) && File.Exists(varsPath))
                    return (codePath, varsPath);
            }
            catch (Exception)
            {
                // Malformed/unexpected descriptor - try the next file
                // rather than failing the whole lookup over one bad one.
            }
        }
        return null;
    }
}
