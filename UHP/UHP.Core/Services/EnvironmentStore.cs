using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using UHP.Core.Models;

namespace UHP.Core.Services;

/// <summary>Loads and saves <see cref="EnvironmentConfig"/> as one JSON
/// file per Environment - the same role VmStore played, same folder
/// (AppPaths.VmsDir), same one-file-per-config convention. Was called
/// VmStore; renamed alongside the model it persists.
///
/// LoadAll transparently migrates any file still in the pre-Environment
/// VmConfig shape (see EnvironmentMigration) - the file's original bytes
/// are backed up to AppPaths.VmsMigrationBackupDir first, then the
/// migrated EnvironmentConfig is written back over the original file
/// (same Id, same filename), so every future load sees the new shape
/// directly and migration genuinely only ever happens once per file.</summary>
public class EnvironmentStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>fix/migration-quarantine: every file the most recent
    /// LoadAll() quarantined instead of loading - a genuinely corrupt
    /// file (the original reason this existed) as well as a new-shape
    /// file missing SchemaVersion (see
    /// EnvironmentMigration.LooksLikeNewShapeMissingSchemaVersion). Full
    /// paths, for whatever UI surfaces this to format as it likes.
    /// Overwritten, not accumulated, on every LoadAll() call - "what got
    /// quarantined this run," not a running total.</summary>
    public IReadOnlyList<string> LastQuarantinedFiles { get; private set; } = Array.Empty<string>();

    public List<EnvironmentConfig> LoadAll()
    {
        AppPaths.EnsureDirectories();
        var result = new List<EnvironmentConfig>();
        var quarantined = new List<string>();
        foreach (var file in Directory.EnumerateFiles(AppPaths.VmsDir, "*.json"))
        {
            try
            {
                var json = File.ReadAllText(file);
                var env = LoadOne(file, json);
                if (env != null) result.Add(env);
            }
            catch (Exception)
            {
                // Skip a file that does not parse (or - see LoadOne's own
                // new-shape-missing-SchemaVersion check - that must not
                // be migrated - rather than failing the whole list; one
                // bad config should not hide the others. Quarantined
                // first - nothing here re-saves this specific file on its
                // own, but a future "clean up orphaned configs" pass or a
                // hand edit easily could, and this one Environment's only
                // copy should not depend on that never happening.
                AtomicFile.QuarantineCorruptFile(file);
                quarantined.Add(file);
            }
        }
        LastQuarantinedFiles = quarantined;
        return result.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static EnvironmentConfig? LoadOne(string file, string json)
    {
        int schemaVersion;
        using (var doc = JsonDocument.Parse(json))
        {
            if (EnvironmentMigration.LooksLikeNewShapeMissingSchemaVersion(doc.RootElement))
                throw new InvalidDataException(
                    $"'{file}' has the current Environment shape (a top-level Platform/Firmware/Workload/Debug object) but no SchemaVersion property - " +
                    "refusing to run it through the legacy-VmConfig migration, which would silently discard every one of its real fields and overwrite it with defaults.");

            if (!EnvironmentMigration.NeedsMigration(doc.RootElement))
                return JsonSerializer.Deserialize<EnvironmentConfig>(json);

            schemaVersion = doc.RootElement.TryGetProperty(nameof(EnvironmentConfig.SchemaVersion), out var v) && v.ValueKind == JsonValueKind.Number
                ? v.GetInt32() : 0;
        }

        // Back up the exact original bytes before this file is ever
        // overwritten - same filename, a separate directory, so a
        // migration bug is recoverable from rather than only ever
        // trusted to have been lossless.
        Directory.CreateDirectory(AppPaths.VmsMigrationBackupDir);
        var backupPath = Path.Combine(AppPaths.VmsMigrationBackupDir, Path.GetFileName(file));
        if (!File.Exists(backupPath)) File.Copy(file, backupPath);

        // schemaVersion 0 (no property at all - the original flat
        // VmConfig shape) needs the full legacy conversion first;
        // MigrateFromJson already carries that all the way up to
        // CurrentSchemaVersion. Anything already Environment-shaped
        // (schemaVersion >= 1, e.g. every file saved under v0.4.0) only
        // needs whatever later version steps (MigrateV1ToV2, ...) it is
        // still behind on.
        var migrated = schemaVersion == 0
            ? EnvironmentMigration.MigrateFromJson(json)
            : EnvironmentMigration.MigrateV4ToV5(EnvironmentMigration.MigrateV3ToV4(EnvironmentMigration.MigrateV2ToV3(EnvironmentMigration.MigrateV1ToV2(JsonSerializer.Deserialize<EnvironmentConfig>(json)!))));
        AtomicFile.WriteAllTextAtomic(file, JsonSerializer.Serialize(migrated, JsonOptions));
        return migrated;
    }

    public void Save(EnvironmentConfig env)
    {
        // Refuses outright rather than silently writing back a config
        // this build does not fully understand - see
        // EnvironmentMigration.IsFromNewerSchema's own remarks. Callers
        // (the UI's Edit flow in particular) should check that predicate
        // themselves first, so this shows up as a clear message instead
        // of an exception surfacing from deep inside Save - this check
        // only exists as the actual backstop no caller gets to skip.
        if (EnvironmentMigration.IsFromNewerSchema(env))
            throw new InvalidOperationException($"'{env.Name}' was saved by a newer version of this app (schema {env.SchemaVersion}, this build understands up to {EnvironmentMigration.CurrentSchemaVersion}) - saving it here would silently drop fields this build does not recognize. Read-only until this app is upgraded.");

        AppPaths.EnsureDirectories();
        var path = PathFor(env.Id);
        var json = JsonSerializer.Serialize(env, JsonOptions);
        AtomicFile.WriteAllTextAtomic(path, json);
    }

    /// <summary>Recycles this Environment's own config file - see
    /// CLAUDE.md's own "Real user data" section and RecycleBin's own
    /// remarks for why: deleting an Environment is exactly the kind of
    /// action that should stay recoverable through the Recycle Bin, the
    /// same as a disk image or NVRAM state.</summary>
    public void Delete(EnvironmentConfig env) => RecycleBin.Delete(PathFor(env.Id), RecycleBinFallbackLocation.CentralizedAppData);

    private static string PathFor(string id) => Path.Combine(AppPaths.VmsDir, id + ".json");
}
