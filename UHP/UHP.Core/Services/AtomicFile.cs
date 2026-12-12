using System;
using System.IO;

namespace UHP.Core.Services;

/// <summary>Two small building blocks every "small state file" store in
/// this project (TaskHistoryStore, EnvironmentStore, DiskRegistryStore,
/// AppSettings) should use instead of a plain File.WriteAllText/catch-
/// and-default pair - see CLAUDE.md's own "Real user data" section for
/// the real incident this closes: tasks.json (and, suspected but never
/// confirmed, others) went from real content to empty around the same
/// time real disk images disappeared, with no crash or error anyone
/// noticed at the time.</summary>
public static class AtomicFile
{
    /// <summary>Writes content to path via a temp file + atomic rename,
    /// never by truncating path directly. If this process is killed (or
    /// the machine loses power) at any point during the write, path
    /// itself is either still its old, complete self, or already the
    /// new, complete content - never a half-written truncation of
    /// either, which a plain File.WriteAllText has no such guarantee
    /// against (it opens path itself in truncate mode first, then
    /// writes - a kill between those two steps leaves an empty file in
    /// its place, permanently, the moment anything next reads and
    /// re-saves it).</summary>
    public static void WriteAllTextAtomic(string path, string content)
    {
        // The temp name includes a GUID, not just ".tmp" - two concurrent
        // callers writing the SAME path (e.g. LastRunStore.Save from two
        // overlapping OnProcessExited calls for a VM that was quickly
        // restarted) used to race on one shared temp file, one of them
        // getting "being used by another process" instead of either
        // write actually failing silently - confirmed directly as a real,
        // reproducible crash from UHP.SelfTest's own rapid start/stop
        // NVRAM round-trip scenarios. File.Move's own overwrite still
        // makes the final rename step a plain last-writer-wins, which is
        // fine here - this only fixes the two writers stepping on each
        // other's temp file, not which one's content should "win".
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Copies path aside to "path.bak" (overwriting any
    /// previous one - only the most recent failure is kept, not an
    /// unbounded trail) before a caller that failed to parse it
    /// proceeds to use a default/empty value instead - which, in every
    /// store this exists for, that caller will likely Save() right back
    /// over path the moment anything changes, permanently replacing
    /// whatever was actually in it with that default. Call this from
    /// the catch block, before returning the fallback - not after,
    /// and not only when about to Save either, since "corrupt but never
    /// re-saved" is still worth a diagnosable copy. Best-effort: a
    /// failure here (e.g. path disappeared between the caller's own
    /// read and this call) must never turn an already-handled parse
    /// failure into a new, unhandled exception.</summary>
    public static void QuarantineCorruptFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            File.Copy(path, path + ".bak", overwrite: true);
        }
        catch (Exception)
        {
        }
    }
}
