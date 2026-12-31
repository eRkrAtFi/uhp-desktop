using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace UHP.Core.Services;

/// <summary>App-wide settings, independent of any one VM. Persisted as a single
/// JSON file so the user only has to point at their QEMU install once -
/// unless a bundled copy sits right next to the .exe already (see
/// DefaultQemuDir/DefaultRiscvEmuDir), in which case there is nothing to
/// point at all: see "Fully portable (QEMU bundled)" in README.md.</summary>
public class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>Directory containing qemu-system-*.exe and qemu-img.exe.</summary>
    public string QemuDir { get; set; } = DefaultQemuDir();

    /// <summary>Directory containing riscv-emu.exe and its boot\firmware.bin -
    /// i.e. the riscv-emu project's own root folder.</summary>
    public string RiscvEmuDir { get; set; } = DefaultRiscvEmuDir();

    /// <summary>How long VmService.ShutdownAsync waits, after asking a VM
    /// to shut down (QEMU's own ACPI power-down over QMP, or riscv-emu's
    /// own Workload.ShutdownCommand typed at its console), for the guest
    /// to actually power itself off before giving up and reporting a
    /// timeout - see VmService.ShutdownAsync's own remarks for why this
    /// never auto-escalates to Force Stop on its own, for either engine.
    /// Generalized from the old riscv-emu-only RiscvShutdownTimeoutSeconds
    /// (see its own remarks below) once #95's fix gave QEMU the same
    /// timeout-and-report contract: a real guest OS's own ACPI shutdown
    /// can genuinely take tens of seconds, and Windows guests in
    /// particular can take minutes - the original #95 fix's own hardcoded
    /// 8s was far too short for that, and risked offering Force Stop (data
    /// loss) to a guest that was still shutting down normally. 60s is
    /// still generous for a guest that is genuinely going to shut down
    /// (the Buildroot-built image this project ships with does, in well
    /// under that), while staying a bounded wait rather than an indefinite
    /// one for a guest that is not going to respond at all; a real OS
    /// guest needing longer is exactly why this is user-configurable
    /// (SettingsWindow) rather than a fixed constant.</summary>
    public int ShutdownTimeoutSeconds { get; set; } = 60;

    /// <summary>Legacy name for ShutdownTimeoutSeconds above, from before
    /// it covered QEMU too - kept ONLY so a settings.json saved by an
    /// older build (where this was the only such field, riscv-emu-only)
    /// preserves whatever value the user had already set there instead of
    /// silently reverting to the new field's own default. Nullable, with
    /// no default of its own: a file this old always wrote some value
    /// here (Save() always serializes every property), so a non-null
    /// value here means "this came from an old file, migrate it" - see
    /// Load()'s own migration step, which clears this back to null right
    /// after copying it into ShutdownTimeoutSeconds, so Save() never
    /// writes a real value back out under this name again.</summary>
    public int? RiscvShutdownTimeoutSeconds { get; set; }

    /// <summary>Null until the first-run "How will you use UHP?" dialog
    /// has actually been answered once (see UiModeRules/FirstRunModeWindow)
    /// - an added field with a sensible null default, not a schema-version
    /// bump, same reasoning EnvironmentConfig.Description's own remarks
    /// give for the equivalent case there.</summary>
    public UiMode? UiMode { get; set; }

    /// <summary>Remembered DataGrid column widths, keyed "GridName.
    /// ColumnHeader" (e.g. "RecentTasksList.Result") - every resizable
    /// grid's own columns (Environments, Storage, Networking, Recent
    /// Tasks) persist their width here on close and restore it on the
    /// next launch (PR #7 feedback), instead of resetting to this app's
    /// own hardcoded default ratios every time. A star-sized (proportional)
    /// column's own entry is keyed with a trailing "*" and holds its star
    /// weight, not a pixel width - see ColumnWidthPersistence's own remarks
    /// for why a plain pixel entry must never be reinterpreted as one.</summary>
    public Dictionary<string, double> ColumnWidths { get; set; } = new();

    /// <summary>Per-grid key (e.g. "Networking") to the exact ordered list
    /// of column headers that were present when ColumnWidths was last saved
    /// for that grid (ColumnWidthPersistence.ComputeFingerprint) - restoring
    /// skips a grid entirely whenever its current columns don't match this
    /// byte-for-byte, so an added/removed/renamed/reordered column always
    /// discards that grid's whole saved set rather than partially
    /// reapplying widths measured against a different shape. Absent
    /// entirely in a settings.json saved before this existed, which is
    /// exactly equivalent to a mismatch for every grid - nothing from an
    /// older file is ever restored, deliberately.</summary>
    public Dictionary<string, string> ColumnSetFingerprints { get; set; } = new();

    /// <summary>A "qemu" folder bundled next to the .exe (see
    /// package-portable.ps1) wins, then anywhere qemu-system-*.exe is
    /// already reachable via PATH (the installer's own "add to PATH"
    /// option, or a portable QEMU someone unpacked and added themselves),
    /// then the Program Files default as a last resort - this is only ever
    /// the *default value* for a brand-new settings.json; once one exists,
    /// whatever the user saved there is authoritative and this is never
    /// consulted again.</summary>
    private static string DefaultQemuDir()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "qemu");
        if (QemuLocator.LooksLikeQemuDir(bundled)) return bundled;

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) && QemuLocator.LooksLikeQemuDir(dir))
                return dir;
        }

        return @"C:\Program Files\qemu";
    }

    /// <summary>Same idea as DefaultQemuDir, for a "riscv-emu" folder
    /// bundled next to the .exe.</summary>
    private static string DefaultRiscvEmuDir()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "riscv-emu");
        return RiscvEmuLocator.LooksLikeRiscvEmuDir(bundled) ? bundled : "";
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var json = File.ReadAllText(AppPaths.SettingsFile);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded != null)
                {
                    // Additive migration (no loss of the existing value) -
                    // see RiscvShutdownTimeoutSeconds's own remarks. Only a
                    // file saved before ShutdownTimeoutSeconds existed at
                    // all still has a non-null value here.
                    if (loaded.RiscvShutdownTimeoutSeconds is { } legacyTimeout)
                    {
                        loaded.ShutdownTimeoutSeconds = legacyTimeout;
                        loaded.RiscvShutdownTimeoutSeconds = null;
                    }
                    return loaded;
                }
            }
        }
        catch (Exception)
        {
            // Fall through to defaults; a corrupt settings file should not
            // prevent the app from starting. Quarantined first - Save()
            // runs the moment the user changes anything in Settings, which
            // would otherwise permanently overwrite the only copy of
            // whatever this actually was with fresh defaults.
            AtomicFile.QuarantineCorruptFile(AppPaths.SettingsFile);
        }
        return new AppSettings();
    }

    public void Save()
    {
        AppPaths.EnsureDirectories();
        var json = JsonSerializer.Serialize(this, JsonOptions);
        AtomicFile.WriteAllTextAtomic(AppPaths.SettingsFile, json);
    }
}
