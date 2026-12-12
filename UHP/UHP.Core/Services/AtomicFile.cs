using System;
using System.IO;
using System.Threading;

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
        try
        {
            // The GUID above stops two writers from fighting over the
            // SAME temp file, but File.Move's own destination is still
            // shared - two callers racing to rename their own distinct
            // temp file onto the SAME path can still have one of them
            // see a transient UnauthorizedAccessException/IOException
            // from Windows (ERROR_SHARING_VIOLATION/ERROR_ACCESS_DENIED)
            // right at the rename, even though neither write itself was
            // ever actually corrupted - confirmed directly: UHP.SelfTest's
            // own TryReattach scenario (two VmService instances, each
            // with its own still-live Process.Exited subscription for
            // the SAME reattached VM - see VmProcessManager.TryReattach's
            // own remarks) hit exactly this, with no retry in place,
            // crashing the whole process outright. The same symptom is
            // also a well known side effect of antivirus/indexing
            // transiently holding a file open right after it appears,
            // on a path with only ever one real writer - not just a
            // concurrent-write signal. 5 attempts, 50/100/150/200 ms
            // backoff (not an invented number - same neighborhood as
            // this project's other "how long is it reasonable to wait
            // out a transient OS-level lock" precedent,
            // QmpClient.CommandTimeout) - long enough to ride out a
            // momentary lock, short enough that a genuinely stuck lock
            // still fails fast rather than hanging. Deliberately NOT
            // retried for any other exception type (e.g. the directory
            // itself no longer existing) - those would just fail
            // identically five times over, hiding a real problem behind
            // five pointless sleeps before finally surfacing it anyway.
            // Never caught and silently dropped: the final attempt's own
            // exception is left completely unhandled here and propagates
            // straight out to the caller - a failure to persist state
            // the caller cares about must be visible, not swallowed.
            const int maxAttempts = 5;
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    File.Move(tmp, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (attempt < maxAttempts && (ex is UnauthorizedAccessException || ex is IOException))
                {
                    Thread.Sleep(TimeSpan.FromMilliseconds(50 * attempt));
                }
            }
        }
        catch
        {
            // The rename never actually succeeded (otherwise the try
            // block above already returned) - tmp would otherwise be
            // left behind forever. Best-effort: a failure here (tmp
            // already gone somehow) must never replace the real
            // exception below with a different one.
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { }
            throw;
        }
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
