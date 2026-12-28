using System;
using System.IO;
using System.Linq;

namespace UHP.Core.Services;

/// <summary>Centralizes where this app keeps its own state, separate from
/// QEMU's. Two modes, chosen explicitly rather than inferred from where the
/// .exe happens to be running from:
///
/// - Portable: a "data" folder next to the .exe (found via
///   AppContext.BaseDirectory, which - unlike Assembly.Location - resolves
///   correctly for a PublishSingleFile build too). Copying UHP.Desktop.exe
///   plus its "data" folder to a USB stick or a different machine carries
///   every VM config and setting with it. Opted into by a "portable.flag"
///   marker file next to the .exe, or by a "data" folder already existing
///   there (so an existing portable install upgrading to this check still
///   works without anyone having to retroactively drop a flag file next to
///   it) - package-portable.ps1 writes the marker into every bundle it
///   builds.
/// - Default (no marker): %APPDATA%\UHP, the one real location for every
///   normal run of every build variant (publish/, bin/Debug, bin/Release)
///   that was not explicitly set up as a portable bundle. Before the
///   refactor/rename-uhp rebrand, this was %APPDATA%\QemuManager - see
///   MigrateLegacyBrandDataIfNeeded for the one-time, same-machine copy
///   that carries an existing install's data across that rename.
///
/// Before this existed, the deciding factor was simply "does a 'data'
/// folder exist next to whichever .exe just ran" - which meant every
/// freshly-built .exe (a new bin/Debug output, a throwaway test build, a
/// differently-configured publish/ output, ...) silently cloned whatever
/// was in %APPDATA%\UHP into its own local "data" folder the first
/// time it ran and found none there yet, one independent, instantly-
/// diverging copy per build folder - which is how a VM created for a
/// one-off repro in a Debug build ended up looking like it was "in the
/// user's list": that Debug .exe had, on its very first run, already
/// cloned the real list into a folder that then diverged from it.</summary>
public static class AppPaths
{
    /// <summary>The pre-rename brand's own folder name under %APPDATA% -
    /// still referenced by MigrateLegacyBrandDataIfNeeded (one-time copy)
    /// and SingleInstanceGuard's own cross-check (so a QemuManager-branded
    /// build still running against it blocks a UHP.Desktop build from
    /// starting a second, uncoordinated instance over the same
    /// Environments).</summary>
    public const string LegacyAppDataDirName = "QemuManager";

    public const string AppDataDirName = "UHP";

    public static string AppDataDir { get; } = ResolveAppDataDir();

    public static string VmsDir { get; } = Path.Combine(AppDataDir, "vms");

    /// <summary>Where "Create disk" (Storage page, Phase 6) suggests
    /// putting a new disk image by default - Browse can always point
    /// elsewhere instead, the same as every other file path field in
    /// this app.</summary>
    public static string DisksDir { get; } = Path.Combine(AppDataDir, "disks");

    /// <summary>Where EnvironmentStore.LoadAll backs up a VM config file's
    /// original, pre-migration bytes before overwriting it with the
    /// migrated EnvironmentConfig shape - one per config, same filename,
    /// so the exact old JSON is always recoverable rather than only ever
    /// trusting the migration to have been lossless.</summary>
    public static string VmsMigrationBackupDir { get; } = Path.Combine(AppDataDir, "vms-pre-migration-backup");

    /// <summary>Sidecar runtime-state files (see RuntimeStateStore) - one per
    /// currently-running VM, separate from the VM's own persisted config.</summary>
    public static string RuntimeDir { get; } = Path.Combine(AppDataDir, "run");

    public static string SettingsFile { get; } = Path.Combine(AppDataDir, "settings.json");

    /// <summary>Every disk path ever created or added via "Create disk"/
    /// "Add existing disk" (Storage page) - see DiskRegistryStore. Not
    /// tied to DisksDir at all: a disk saved somewhere else entirely
    /// still has to stay visible (and removable from the list) once its
    /// owning Environment is deleted, which a directory scan of
    /// DisksDir alone could never see.</summary>
    public static string DiskRegistryFile { get; } = Path.Combine(AppDataDir, "disks.json");

    /// <summary>Recent Tasks' own persisted history (see TaskHistoryStore) -
    /// one flat JSON array, not one file per record like VmStore's own
    /// vms/*.json: this is a single ordered list with a fixed cap
    /// (TaskHistoryService.MaxRecords), not a keyed collection something
    /// else looks records up in by id.</summary>
    public static string TasksFile { get; } = Path.Combine(AppDataDir, "tasks.json");

    /// <summary>Per-Environment NVRAM variable files for the "Firmware /
    /// UEFI" template (roadmap item 4) - one file per Environment Id
    /// (same one-file-per-id convention as VmsDir), copied once from
    /// Firmware.UefiVarsTemplatePath the first time that Environment
    /// starts (see VmProcessManager.StartAsync), then read/written
    /// directly by QEMU/OVMF itself on every start after that. Deleted
    /// along with the Environment itself (VmService.Delete) - unlike a
    /// disk (DiskRegistryStore), this is internal UEFI state with no
    /// meaning once its own Environment is gone, not a user asset.</summary>
    public static string NvramDir { get; } = Path.Combine(AppDataDir, "nvram");

    /// <summary>Per-Environment staging folder for the UEFI application
    /// workload's own virtual FAT disk (EFI/BOOT/BOOTX64.EFI) - see
    /// VmProcessManager.StartAsync. Refreshed (not reused) on every
    /// start, so an updated Workload.EfiAppPath is always picked up;
    /// deleted along with the Environment itself, same as NvramDir.</summary>
    public static string UefiBootDir { get; } = Path.Combine(AppDataDir, "uefi-boot");

    /// <summary>Per-Environment last-run console output + outcome (UX-1's
    /// Console tab, shown read-only for a Stopped VM) - one file per
    /// Environment Id (same one-file-per-id convention as VmsDir/NvramDir),
    /// written once per run as it ends (see VmService's own ProcessExited
    /// subscriber), overwritten by the next run. Deleted along with the
    /// Environment itself (VmService.Delete), same as NvramDir - this is
    /// derived, disposable state, not a user asset of its own.</summary>
    public static string LastRunDir { get; } = Path.Combine(AppDataDir, "last-run");

    /// <summary>Per-Environment engine diagnostic log (see EngineLogService) -
    /// where VmProcessManager/RiscvEmuProcessManager's own startup/shutdown
    /// timing lines and riscv-emu's known-safe informational stderr lines
    /// (segment loads, virtio-net attach, ...) actually end up. These used
    /// to go through Console.Error.WriteLine alone, which - confirmed
    /// directly - writes nowhere retrievable at all in the real shipped
    /// UHP.Desktop.exe (OutputType WinExe, no console ever attached when
    /// launched normally): the process does not crash, the call just has no
    /// destination. Deliberately not copied by MigrateLegacyBrandDataIfNeeded/
    /// ImportLegacyConfigs - diagnostic, not state, same reasoning as disks/.</summary>
    public static string LogsDir { get; } = Path.Combine(AppDataDir, "logs");

    /// <summary>QEMU's own "-chardev ...,logfile=..." raw capture of a
    /// console-mode VM's serial output, one file per Environment Id -
    /// QEMU writes this itself, directly, bypassing the local TCP
    /// console socket entirely (see VmProcessManager.BuildArguments's
    /// own remarks on why that socket alone is not reliable: QEMU
    /// closing it via RST on a guest that exits quickly can make Winsock
    /// discard already-received, unread bytes before this app's own
    /// console pump gets to read them - confirmed directly, 2026-12-28,
    /// from a real run's own diagnostic log). VmProcessManager reads this
    /// file once a run ends to fill in whatever the live TCP pump missed,
    /// then truncates it before the VM's next run - see
    /// VmProcessManager.OnProcessExited's own remarks. Diagnostic/
    /// disposable, same as LogsDir above - not copied by
    /// MigrateLegacyBrandDataIfNeeded/ImportLegacyConfigs, not deleted by
    /// VmService.Delete either.</summary>
    public static string ConsoleRawLogsDir { get; } = Path.Combine(AppDataDir, "console-raw");

    /// <summary>App-trash root for anything RecycleBin.Delete falls back
    /// to for a file/folder this app itself manages inside AppDataDir
    /// (vms/*.json, nvram/*.fd, uefi-boot/&lt;id&gt;, last-run/*.json) - see
    /// RecycleBin.RecycleBinFallbackLocation.CentralizedAppData. One
    /// single root here, never a ".uhp-trash" dropped inside VmsDir/
    /// NvramDir/UefiBootDir/LastRunDir themselves: EnvironmentStore.
    /// LoadAll, DiskRegistryStore.MigrateIfNeeded, and friends only ever
    /// enumerate their own directory's top level (confirmed directly,
    /// none use SearchOption.AllDirectories) and LastRunStore/
    /// VmProcessManager's own NVRAM reads are always by an exact,
    /// constructed-from-id path rather than a scan - so nothing here
    /// could actually read a fallback copy back in today - but a single,
    /// clearly-separate root is the one that stays true even if a future
    /// loader ever does start scanning recursively, rather than relying
    /// on every future loader remembering not to. A disk image's own
    /// local, next-to-the-file ".uhp-trash" (outside AppDataDir) is
    /// unrelated - see RecycleBinFallbackLocation.LocalToFile.</summary>
    public static string TrashDir { get; } = Path.Combine(AppDataDir, ".uhp-trash");

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(VmsDir);
        Directory.CreateDirectory(RuntimeDir);
        Directory.CreateDirectory(DisksDir);
        Directory.CreateDirectory(NvramDir);
        Directory.CreateDirectory(UefiBootDir);
        Directory.CreateDirectory(LastRunDir);
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(ConsoleRawLogsDir);
    }

    private static string ResolveAppDataDir() => ResolveAppDataDir(
        AppContext.BaseDirectory,
        ResolveDataDirOverride(),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

    /// <summary>UHP_DATA_DIR, or - if that is not set - the pre-rename
    /// QEMUMANAGER_DATA_DIR, kept working as a deprecated alias (with a
    /// warning to stderr) rather than breaking anyone's existing override
    /// outright the moment this build replaces an older one. UHP_DATA_DIR
    /// wins outright when both are set.
    ///
    /// Exposed as its own method (not inlined into ResolveAppDataDir's
    /// own initializer) so UHP.SelfTest can exercise the alias/warning/
    /// precedence behavior directly against real environment variables,
    /// without needing a whole process restart to re-decide a static
    /// field.</summary>
    public static string? ResolveDataDirOverride()
    {
        var value = Environment.GetEnvironmentVariable("UHP_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(value)) return value;

        var legacy = Environment.GetEnvironmentVariable("QEMUMANAGER_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(legacy))
        {
            Console.Error.WriteLine("Warning: QEMUMANAGER_DATA_DIR is deprecated - set UHP_DATA_DIR instead.");
            return legacy;
        }
        return null;
    }

    /// <summary>The actual decision, as a pure-enough function of explicit
    /// inputs rather than reading AppContext/Environment directly, so
    /// UHP.SelfTest can exercise every branch (override set, marker
    /// present via flag file, marker present via existing "data" folder,
    /// no marker at all) against temp directories it controls - without
    /// that, the real AppDataDir property's result is cached in a static
    /// field the first time anything touches it, and there would be no way
    /// to re-decide it a second time with different inputs inside the same
    /// test process.
    ///
    /// overrideDir (UHP_DATA_DIR, or the legacy QEMUMANAGER_DATA_DIR alias)
    /// wins outright when set - no marker check, no %APPDATA% migration,
    /// just that exact directory. This is how UHP.SelfTest (and any debug/
    /// automation run launched for development, not by the real user)
    /// stays completely isolated from both the real %APPDATA% location and
    /// from a real portable bundle's own "data" folder.
    ///
    /// Deliberately performs NO side effects (no copying) - see
    /// MigrateLegacyBrandDataIfNeeded for why that is a separate, explicit
    /// call instead of being folded in here.</summary>
    public static string ResolveAppDataDir(string baseDirectory, string? overrideDir, string roamingAppDataDir)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir)) return overrideDir;

        var portableDir = Path.Combine(baseDirectory, "data");
        var isPortable = File.Exists(Path.Combine(baseDirectory, "portable.flag")) || Directory.Exists(portableDir);
        return isPortable ? portableDir : Path.Combine(roamingAppDataDir, AppDataDirName);
    }

    /// <summary>The legacy (pre-rename) roaming data folder this run's own
    /// AppDataDir should be cross-checked against for single-instance
    /// purposes (see SingleInstanceGuard's own legacyDataDir parameter) and
    /// migrated from (see MigrateLegacyBrandDataIfNeeded) - null whenever
    /// there is no such ambiguity to begin with: a portable bundle and an
    /// explicit UHP_DATA_DIR/QEMUMANAGER_DATA_DIR override both already
    /// have their own unambiguous identity, with no "an old build might
    /// also be pointed here" risk for either.</summary>
    public static string? LegacyAppDataDirForSingleInstanceCheck { get; } = ResolveLegacyAppDataDirForSingleInstanceCheck(
        AppContext.BaseDirectory,
        ResolveDataDirOverride(),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

    public static string? ResolveLegacyAppDataDirForSingleInstanceCheck(string baseDirectory, string? overrideDir, string roamingAppDataDir)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir)) return null;

        var portableDir = Path.Combine(baseDirectory, "data");
        var isPortable = File.Exists(Path.Combine(baseDirectory, "portable.flag")) || Directory.Exists(portableDir);
        if (isPortable) return null;

        return Path.Combine(roamingAppDataDir, LegacyAppDataDirName);
    }

    /// <summary>The migration's own completion marker - presence of this
    /// exact file, not mere existence of newDir, is what "already
    /// migrated" means (see MigrateLegacyBrandDataIfNeeded). newDir can
    /// legitimately exist without it: EnsureDirectories() (called from
    /// several Store classes' own Save/Load) can create vms/, nvram/, etc.
    /// under newDir for an entirely fresh install that never had a legacy
    /// folder at all, and a prior migration attempt interrupted partway
    /// through (disk full, process killed) also leaves newDir existing
    /// but incomplete. Checking the marker instead of the directory means
    /// both of those correctly look like "not migrated yet" and a retry
    /// resumes rather than silently no-op'ing forever.</summary>
    public const string MigrationMarkerFileName = "migrated-from-qemumanager.txt";

    /// <summary>One-time, same-machine COPY (never a move, never
    /// overwrites anything already at the destination) of the small,
    /// essential-state subset of %APPDATA%\QemuManager (the pre-rename
    /// brand's own default data folder) into %APPDATA%\UHP, the first time
    /// a UHP.Desktop build ever runs on a machine that still only has the
    /// old folder. No-op once MigrationMarkerFileName exists in the new
    /// folder - including every run after the first successful one - so
    /// this is safe to call unconditionally on every startup.
    ///
    /// Resumable by construction, not just idempotent: every copy below
    /// skips a destination that already exists rather than failing or
    /// re-copying it (see CopyFileIfMissing/CopyDirectoryIfMissing), and
    /// the marker is written only as the very last step, after every
    /// copy has returned successfully. So if this is interrupted midway
    /// (disk full, process killed, machine loses power) the next run sees
    /// no marker, re-enters, and finishes whatever was left - it can never
    /// settle into a half-copied state that then reads as "done".
    ///
    /// Deliberately selective, the same reasoning ImportLegacyConfigs
    /// already established for the roaming-to-portable case: copies vms/
    /// (configs), settings.json, disks.json (the disk *registry* - just
    /// paths, not image bytes), tasks.json (Recent Tasks history), nvram/
    /// (per-Environment UEFI variable state - small .fd files, and the
    /// only way those persisted variables would otherwise NOT survive the
    /// rename, since nothing stores their path as a string anywhere -
    /// VmProcessManager always derives it fresh from AppPaths.NvramDir),
    /// uefi-boot/ (staging, small), run/ (RuntimeStateStore's own sidecar
    /// files - needed so a VM started by an old QemuManager-branded build
    /// can still be reattached by this build), and
    /// vms-pre-migration-backup/ if present.
    ///
    /// Deliberately NEVER copies disks/ (a real disk image created at the
    /// suggested default location could be many gigabytes) or logs/
    /// (diagnostic, not state) - exactly like ImportLegacyConfigs already
    /// chose not to. This is NOT a correctness problem: every path this
    /// app stores as a literal string (Workload.DiskPath/CdromPath/
    /// KernelPath/InitrdPath/ElfPath/EfiAppPath, Firmware.FirmwarePath/
    /// UefiCodePath/UefiVarsTemplatePath) is already an absolute path, and
    /// the OLD folder is never deleted or modified by this copy - so a
    /// config copied into the NEW folder that happens to reference a file
    /// still physically sitting under the OLD folder keeps working exactly
    /// as before. The migration marker file below says this explicitly, so
    /// nobody mistakes "migrated" for "the old folder is now safe to
    /// delete."</summary>
    public static bool MigrateLegacyBrandDataIfNeeded(string roamingAppDataDir)
    {
        var newDir = Path.Combine(roamingAppDataDir, AppDataDirName);
        var legacyDir = Path.Combine(roamingAppDataDir, LegacyAppDataDirName);
        var markerPath = Path.Combine(newDir, MigrationMarkerFileName);
        if (File.Exists(markerPath) || !Directory.Exists(legacyDir)) return false;

        Directory.CreateDirectory(newDir);
        CopyFileIfMissing(Path.Combine(legacyDir, "settings.json"), Path.Combine(newDir, "settings.json"));
        CopyFileIfMissing(Path.Combine(legacyDir, "disks.json"), Path.Combine(newDir, "disks.json"));
        CopyFileIfMissing(Path.Combine(legacyDir, "tasks.json"), Path.Combine(newDir, "tasks.json"));
        CopyDirectoryIfMissing(Path.Combine(legacyDir, "vms"), Path.Combine(newDir, "vms"));
        CopyDirectoryIfMissing(Path.Combine(legacyDir, "nvram"), Path.Combine(newDir, "nvram"));
        CopyDirectoryIfMissing(Path.Combine(legacyDir, "uefi-boot"), Path.Combine(newDir, "uefi-boot"));
        CopyDirectoryIfMissing(Path.Combine(legacyDir, "run"), Path.Combine(newDir, "run"));
        CopyDirectoryIfMissing(Path.Combine(legacyDir, "vms-pre-migration-backup"), Path.Combine(newDir, "vms-pre-migration-backup"));

        File.WriteAllText(markerPath,
            $"This folder's configs/settings/tasks/NVRAM/run-state were copied from " +
            $"'{legacyDir}' on {DateTime.UtcNow:O} UTC, as a one-time step of the " +
            "QemuManager -> UHP Desktop rename (refactor/rename-uhp).\n\n" +
            "The original folder was left completely untouched - nothing there was " +
            "moved or deleted. Do NOT delete it: disk images, kernels, or firmware " +
            "files Browse'd to at their suggested default location under it (not " +
            "copied here on purpose - see AppPaths.MigrateLegacyBrandDataIfNeeded) " +
            "are still referenced by absolute path from the configs copied into " +
            "this folder, and would stop resolving if that folder went away.\n");
        return true;
    }

    public static bool MigrateLegacyBrandDataIfNeeded() =>
        MigrateLegacyBrandDataIfNeeded(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

    /// <summary>Copies to a "&lt;dest&gt;.migrating.tmp" sibling first, then
    /// atomically renames it onto dest - never writes dest directly. A
    /// crash mid-copy (disk full, process killed) leaves only the .tmp
    /// truncated, never dest itself, so a File.Exists(dest) check on the
    /// next run can never see a half-written file and mistake it for a
    /// complete one (the File.Copy(overwrite:false) version this replaced
    /// could do exactly that - dest would exist, truncated, and every
    /// future run would skip it as "already there"). Any leftover .tmp
    /// from a prior interrupted attempt is deleted unconditionally before
    /// a fresh copy starts, whether or not dest itself ended up
    /// existing.</summary>
    private static void CopyFileIfMissing(string source, string dest)
    {
        var tmp = dest + ".migrating.tmp";
        if (File.Exists(tmp))
        {
            try { File.Delete(tmp); } catch { }
        }
        if (!File.Exists(source) || File.Exists(dest)) return;

        File.Copy(source, tmp, overwrite: true);
        File.Move(tmp, dest, overwrite: false);
    }

    private static void CopyDirectoryIfMissing(string sourceDir, string destDir)
    {
        if (!Directory.Exists(sourceDir)) return;
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
            CopyFileIfMissing(file, Path.Combine(destDir, Path.GetFileName(file)));
        foreach (var dir in Directory.GetDirectories(sourceDir))
            CopyDirectoryIfMissing(dir, Path.Combine(destDir, Path.GetFileName(dir)));
    }

    /// <summary>True exactly when there is something worth asking about: in
    /// portable mode, the portable "data" folder does not exist yet, and a
    /// non-portable install's own roaming data (preferring %APPDATA%\UHP,
    /// falling back to the pre-rename %APPDATA%\QemuManager - see
    /// ResolveRoamingLegacyDirForImport) has at least one saved VM. The
    /// caller - MainWindow, before its first LoadVms() - is expected to
    /// ask the user Import/Start empty on this, not act on it silently.
    ///
    /// This used to be a silent, automatic copy done inside
    /// ResolveAppDataDir itself, including every disk image - which meant
    /// opening a portable build on a machine that already had a real
    /// roaming install silently duplicated potentially multi-gigabyte disk
    /// images into the portable folder with no warning and no way to
    /// decline. Splitting "detect" from "import" like this, and having
    /// import copy only VM configs (see ImportLegacyConfigs), fixes both:
    /// nothing happens without the user choosing it, and what does happen
    /// is small and fast regardless of how large any attached disk images
    /// are - their Workload.DiskPath is an absolute path already pointing
    /// at the original files in their old location, untouched by copying
    /// only the JSON that contains it.</summary>
    public static bool HasUnimportedLegacyData(string baseDirectory, string? overrideDir, string roamingAppDataDir)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir)) return false;

        var portableDir = Path.Combine(baseDirectory, "data");
        var isPortable = File.Exists(Path.Combine(baseDirectory, "portable.flag")) || Directory.Exists(portableDir);
        if (!isPortable || Directory.Exists(portableDir)) return false;

        var legacyVmsDir = Path.Combine(ResolveRoamingLegacyDirForImport(roamingAppDataDir), "vms");
        return Directory.Exists(legacyVmsDir) && Directory.EnumerateFiles(legacyVmsDir, "*.json").Any();
    }

    public static bool HasUnimportedLegacyData() => HasUnimportedLegacyData(
        AppContext.BaseDirectory,
        ResolveDataDirOverride(),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

    /// <summary>Which roaming folder ImportLegacyConfigs/HasUnimportedLegacyData
    /// should treat as "the non-portable install's own data": %APPDATA%\UHP
    /// if it exists (the current brand, including anything
    /// MigrateLegacyBrandDataIfNeeded already copied into it), otherwise
    /// the pre-rename %APPDATA%\QemuManager - so a machine that has only
    /// ever run the old brand, and is trying portable mode for the very
    /// first time with this build, still gets offered the import.</summary>
    private static string ResolveRoamingLegacyDirForImport(string roamingAppDataDir)
    {
        var newDir = Path.Combine(roamingAppDataDir, AppDataDirName);
        return Directory.Exists(newDir) ? newDir : Path.Combine(roamingAppDataDir, LegacyAppDataDirName);
    }

    /// <summary>Copies VM configs (vms/*.json) and settings.json from the
    /// roaming install's own data folder (see ResolveRoamingLegacyDirForImport)
    /// into the portable "data" folder - deliberately never disks/, logs/,
    /// or run/ (runtime/process state that only ever makes sense for the
    /// install that wrote it). Returns how many VM configs were copied.
    /// Each copied Environment's own Workload.DiskPath is left exactly as
    /// saved - still an absolute path into the *old* location - so the
    /// imported VM keeps working without this needing to move or even
    /// touch the disk image itself.</summary>
    public static int ImportLegacyConfigs(string baseDirectory, string roamingAppDataDir)
    {
        var portableDir = Path.Combine(baseDirectory, "data");
        var legacyDir = ResolveRoamingLegacyDirForImport(roamingAppDataDir);

        var portableVmsDir = Path.Combine(portableDir, "vms");
        Directory.CreateDirectory(portableVmsDir);

        var count = 0;
        var legacyVmsDir = Path.Combine(legacyDir, "vms");
        if (Directory.Exists(legacyVmsDir))
        {
            foreach (var file in Directory.EnumerateFiles(legacyVmsDir, "*.json"))
            {
                File.Copy(file, Path.Combine(portableVmsDir, Path.GetFileName(file)), overwrite: false);
                count++;
            }
        }

        var legacySettings = Path.Combine(legacyDir, "settings.json");
        if (File.Exists(legacySettings))
            File.Copy(legacySettings, Path.Combine(portableDir, "settings.json"), overwrite: false);

        return count;
    }
}
