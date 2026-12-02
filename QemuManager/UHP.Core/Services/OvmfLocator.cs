using System.IO;

namespace QemuManager.Services;

/// <summary>Suggests a default OVMF code/vars pair for the "Firmware /
/// UEFI" template (roadmap item 4) - "cesta ku code súboru (predvolene z
/// priečinka QEMU, ak existuje)" per the original request: probed once,
/// when that template is chosen (MainWindow.NewButton_Click), the same
/// one-time-suggestion-at-creation-time way IsBareMetal's own defaults
/// are set there, not a live ConfigField.DependsOn (AppSettings.QemuDir
/// is not a per-Environment field the schema could react to). QEMU's own
/// Windows builds do not bundle OVMF as of this writing - confirmed
/// directly (choco's qemu package's share\ folder has no OVMF_CODE.fd/
/// OVMF_VARS.fd at all, only per-NIC option ROMs with "efi" in the name) -
/// so this almost always comes back null in practice today; the
/// mechanism still exists for a QEMU install that does bundle one (some
/// Linux packages do), or once a future choco package update changes
/// that. See vision/NEXT.md and scripts/fetch-ovmf.ps1/.sh (CI/SelfTest's
/// own, separate way of obtaining a known-good OVMF build to test
/// against - not something this app ever downloads on the user's
/// behalf).</summary>
public static class OvmfLocator
{
    private static readonly (string Code, string Vars)[] SecureBootNames =
    {
        ("OVMF_CODE.secboot.fd", "OVMF_VARS.secboot.fd"),
    };

    private static readonly (string Code, string Vars)[] PlainNames =
    {
        ("OVMF_CODE.fd", "OVMF_VARS.fd"),
        ("code.fd", "vars.fd"), // rust-osdev/ovmf-prebuilt's own layout
    };

    /// <summary>Returns (codePath, varsPath) for the first matching pair
    /// found directly under qemuDir or qemuDir\share, or null if none of
    /// the known naming conventions matched anything there. "OVMF-SecureBoot"
    /// tries the *.secboot.fd names first, falling back to the plain ones
    /// (the exact file is user-provided via Browse anyway - this is a
    /// convenience guess, not a hard requirement either way).</summary>
    public static (string CodePath, string VarsPath)? FindDefault(string qemuDir, string uefiProfile)
    {
        var candidates = uefiProfile == "OVMF-SecureBoot"
            ? SecureBootNames.Length > 0 ? new[] { SecureBootNames[0], PlainNames[0], PlainNames[1] } : PlainNames
            : PlainNames;

        foreach (var (code, vars) in candidates)
        {
            foreach (var baseDir in new[] { qemuDir, Path.Combine(qemuDir, "share") })
            {
                var codePath = Path.Combine(baseDir, code);
                var varsPath = Path.Combine(baseDir, vars);
                if (File.Exists(codePath) && File.Exists(varsPath))
                    return (codePath, varsPath);
            }
        }
        return null;
    }
}
