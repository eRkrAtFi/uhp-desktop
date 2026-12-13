using System;
using System.IO;
using System.Text.Json;
using UHP.Core.Models;

namespace UHP.Core.Services;

/// <summary>Loads and saves <see cref="LastRunInfo"/> as one JSON file per
/// Environment Id - same one-file-per-id convention as EnvironmentStore/
/// NvramDir (see AppPaths.LastRunDir's own remarks). Overwritten on every
/// run, not appended - only the most recent run's output is ever kept.</summary>
public static class LastRunStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>A smaller cap than VmService's own live, in-memory
    /// _consoleBuffers (500_000 chars) - this is a quick "what happened
    /// last time" read for a Stopped VM, not a full scrollback.</summary>
    public const int MaxOutputChars = 200_000;

    public static void Save(string vmId, LastRunInfo info)
    {
        AppPaths.EnsureDirectories();
        if (info.Output.Length > MaxOutputChars)
            info.Output = info.Output.Substring(info.Output.Length - MaxOutputChars);
        AtomicFile.WriteAllTextAtomic(PathFor(vmId), JsonSerializer.Serialize(info, JsonOptions));
    }

    /// <summary>Null if this Environment has never run at all, or its
    /// last-run file does not parse (quarantined the same way
    /// EnvironmentStore.LoadAll handles a corrupt config, rather than
    /// throwing out of what is otherwise a read-only UI query).</summary>
    public static LastRunInfo? Load(string vmId)
    {
        var path = PathFor(vmId);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<LastRunInfo>(File.ReadAllText(path));
        }
        catch (Exception)
        {
            AtomicFile.QuarantineCorruptFile(path);
            return null;
        }
    }

    /// <summary>Deleted along with the Environment itself (VmService.Delete) -
    /// same Recycle-Bin-not-outright-delete policy as
    /// VmProcessManager.DeleteUefiState's own NVRAM file, see CLAUDE.md's
    /// "Real user data" section.</summary>
    public static void Delete(string vmId) => RecycleBin.Delete(PathFor(vmId), RecycleBinFallbackLocation.CentralizedAppData);

    private static string PathFor(string vmId) => Path.Combine(AppPaths.LastRunDir, vmId + ".json");
}
