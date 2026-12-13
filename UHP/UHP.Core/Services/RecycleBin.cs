using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace UHP.Core.Services;

/// <summary>Where RecycleBin.Delete's own app-trash fallback puts a file
/// it could not verifiably hand off to the real Windows Recycle Bin -
/// chosen explicitly by each of the 6 call sites, never auto-detected
/// from the path itself (fix/recycle-bin-verify, per explicit review
/// feedback: auto-detecting "is this path under AppDataDir" would make
/// the trash root depend on exactly where a disk image happens to be
/// saved today, not on what kind of state it actually is).</summary>
public enum RecycleBinFallbackLocation
{
    /// <summary>AppPaths.TrashDir (AppDataDir\.uhp-trash\&lt;date&gt;) - for a
    /// file or folder this app itself manages inside AppDataDir (vms/
    /// *.json, nvram/*.fd, uefi-boot/&lt;id&gt;, last-run/*.json). One single
    /// root, never a ".uhp-trash" nested inside VmsDir/NvramDir/
    /// UefiBootDir/LastRunDir themselves - see AppPaths.TrashDir's own
    /// remarks for why, and RecycleBinLoaderExclusionTests (UHP.SelfTest)
    /// for the regression check that no loader ever reads it back as if
    /// it were a live config/NVRAM/last-run file.</summary>
    CentralizedAppData,

    /// <summary>"&lt;the folder actually containing this file&gt;\.uhp-trash\
    /// &lt;date&gt;" - for a file that can legitimately live anywhere the user
    /// chose (a disk image, via Browse or "Create disk"'s own suggested
    /// default under AppPaths.DisksDir) - local to wherever it actually
    /// is, not centralized, so recovering it by hand needs no more than
    /// looking right next to where it used to be.</summary>
    LocalToFile,
}

/// <summary>What RecycleBin.Delete actually did - never just true/false,
/// because "false" used to mean both "nothing was lost, just not via the
/// Recycle Bin" and "something went wrong" identically, which is exactly
/// the ambiguity fix/recycle-bin-verify exists to remove.</summary>
public enum RecycleOutcome
{
    /// <summary>Confirmed (not just attempted - see VerifyLandedInRecycleBin)
    /// present in the real Windows Recycle Bin.</summary>
    Recycled,

    /// <summary>The real Recycle Bin was not attempted (pre-flight said it
    /// is not usable here) or was attempted but never confirmed - moved to
    /// this app's own trash instead (see RecycleBinFallbackLocation).
    /// Still fully recoverable, just not through Explorer's own Recycle
    /// Bin UI.</summary>
    MovedToAppTrash,

    /// <summary>Neither worked - the caller's own data-safety guarantee is
    /// broken if this is ever ignored. Every one of the 6 production call
    /// sites surfaces this as a real error, never silently.</summary>
    Failed,
}

/// <summary>Fired once per RecycleBin.Delete call that did not cleanly land
/// in the real Recycle Bin - the "one shared helper" the fix/recycle-bin-
/// verify review asked for instead of 6 copies of the same notification
/// logic. VmService subscribes exactly once (its constructor) and turns
/// this into a Recent Tasks row via ITaskHistory - the same mechanism
/// DetectUnexpectedStop already uses for an equally "nobody asked for
/// this, the user should still know" event.</summary>
public readonly record struct RecycleFallbackNotice(string OriginalPath, RecycleOutcome Outcome, string Message);

/// <summary>Sends a file or folder to the Windows Recycle Bin instead of
/// deleting it outright - plain P/Invoke against shell32.dll's own
/// SHFileOperation (the same mechanism Explorer's own Delete uses), not a
/// new package reference: UHP.Core's own net8.0 TargetFramework
/// deliberately has no WPF/WinForms dependency (see its own .csproj
/// remarks), and Microsoft.VisualBasic.FileIO's RecycleOption needs the
/// Windows Desktop runtime for that. "Windows-specific is fine in
/// UHP.Core, WPF-specific is not" - the same line WhpxStatus's own
/// P/Invoke already draws.
///
/// Exists because of a real incident (see CLAUDE.md's own "Real user
/// data" section): a disk image, an Environment's own config, or UEFI
/// NVRAM state this app deletes is the user's own data, not scratch -
/// recoverable through the one mechanism every Windows user already
/// knows (the Recycle Bin), not gone the instant a button is clicked or
/// a bug in this app's own cleanup code runs.
///
/// fix/recycle-bin-verify rewrote this from a bare bool to the full
/// pre-flight -> attempt -> verify -> fallback pipeline below, after a
/// real measurement (1000-item Recycle Bin, see that PR's own
/// description) showed SHFileOperation reporting "success" is NOT by
/// itself proof a file is actually recoverable: the original CLAUDE.md
/// incident (real disk images/configs missing from publish\data between
/// 2026-11-27 and 2026-12-02) was never root-caused, but a silent
/// SHFileOperation failure under a non-interactive session (no Explorer
/// shell - true of some CI/service contexts) is exactly the kind of gap
/// that would look identical: the call returns success, nothing is in
/// the Recycle Bin, and the file is just gone.</summary>
public static class RecycleBin
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT fileOp);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    private const uint FoDelete = 0x0003;
    private const ushort FofAllowUndo = 0x0040; // the whole point - recycle, don't delete
    private const ushort FofNoConfirmation = 0x0010; // this app already asked (or decided) - no second OS-level prompt
    private const ushort FofSilent = 0x0004; // no progress dialog for one small file
    private const ushort FofNoErrorUi = 0x0400; // errors are reported to our own caller, not a Windows dialog

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    /// <summary>A safety copy (see ShouldMakeSafetyCopy) is only worth
    /// making for something small - a VM config, an NVRAM file, a
    /// last-run record, or the small FAT boot stub uefi-boot/&lt;id&gt;
    /// normally stages. Above this, the copy itself would cost real time/
    /// disk for no benefit the pre-flight checks below don't already
    /// provide - disk images (RecycleBinFallbackLocation.LocalToFile)
    /// never attempt one regardless of size, see Delete's own remarks.</summary>
    private const long SafetyCopySizeCapBytes = 64L * 1024 * 1024;

    /// <summary>How long VerifyLandedInRecycleBin keeps polling
    /// $Recycle.Bin\&lt;SID&gt; before giving up - SHFileOperation returning
    /// does not guarantee the $I metadata file is already flushed and
    /// visible to a reader the instant control returns, so a single
    /// immediate check risked a false negative on an otherwise-successful
    /// recycle.</summary>
    private static readonly TimeSpan VerificationWindow = TimeSpan.FromMilliseconds(500);

    private static readonly object UnavailableDrivesLock = new();
    private static readonly HashSet<string> UnavailableDrives = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>See RecycleFallbackNotice's own remarks - the one shared
    /// notification point every one of the 6 production call sites goes
    /// through automatically, none of them needing to call this
    /// themselves.</summary>
    public static event Action<RecycleFallbackNotice>? OnFallback;

    // Test-only seams (UHP.SelfTest, via this assembly's own
    // InternalsVisibleTo - see VmProcessManager.cs) for deterministic
    // coverage of both outcomes without depending on whether THIS
    // machine's own Recycle Bin happens to work, and - for the "it
    // works" path specifically - without ever letting a forced-success
    // assertion mask a real, silent data loss: TestTryRecycleViaShellOverride
    // and TestVerifyLandedInRecycleBinOverride replace the actual OS
    // boundary calls with a test-supplied stand-in that performs its own
    // real (just not-the-real-Recycle-Bin) move and check, so the
    // "gone from its original path" contract is still genuinely exercised,
    // never faked out from under the test.
    internal static bool? TestForceCanAttemptRecycleBin;
    internal static Func<string, bool>? TestTryRecycleViaShellOverride;
    internal static Func<string, bool>? TestVerifyLandedInRecycleBinOverride;

    /// <summary>Recycles path (a single file, or a whole directory
    /// recursively), falling back to this app's own trash
    /// (fallbackLocation) when the real Recycle Bin is not usable here or
    /// its own result cannot be confirmed. Returns RecycleOutcome.Recycled
    /// if path did not exist to begin with (the same "already gone" case
    /// every File.Delete call site here already treated as success).</summary>
    public static RecycleOutcome Delete(string path, RecycleBinFallbackLocation fallbackLocation)
    {
        try
        {
            var isDirectory = Directory.Exists(path);
            if (!isDirectory && !File.Exists(path)) return RecycleOutcome.Recycled;

            var fullPath = Path.GetFullPath(path);

            if (CanAttemptRecycleBin(fullPath))
            {
                // Safety copy FIRST, before anything touches the original -
                // closes the exact window a silent SHFileOperation failure
                // could otherwise lose data in: "reports success" and
                // "actually verified in the Recycle Bin" are two different
                // facts (see this class's own remarks), and the gap between
                // them is precisely where the original file could already be
                // gone with nothing to show for it.
                var safetyCopyPath = ShouldMakeSafetyCopy(fullPath, isDirectory, fallbackLocation)
                    ? TryMakeSafetyCopy(fullPath, fallbackLocation, isDirectory)
                    : null;

                if (TryRecycleViaShell(fullPath) && VerifyLandedInRecycleBin(fullPath))
                {
                    if (safetyCopyPath != null) TryDeleteBestEffort(safetyCopyPath, isDirectory);
                    return RecycleOutcome.Recycled;
                }

                MarkRecycleBinUnavailableForDrive(fullPath);

                // The attempt above may or may not have already removed the
                // original - delete it directly now if it is still there
                // (best effort; the data is already safe in safetyCopyPath,
                // or in a freshly-made destination below).
                var dest = safetyCopyPath ?? MoveToAppTrash(fullPath, fallbackLocation, isDirectory);
                if (safetyCopyPath != null) TryDeleteBestEffort(fullPath, isDirectory);

                RaiseFallback(fullPath, dest != null ? RecycleOutcome.MovedToAppTrash : RecycleOutcome.Failed,
                    dest != null
                        ? "The Recycle Bin did not confirm this delete - moved to the app's own trash instead."
                        : "The Recycle Bin did not confirm this delete, and the app-trash fallback also failed.");
                return dest != null ? RecycleOutcome.MovedToAppTrash : RecycleOutcome.Failed;
            }

            // Pre-flight already says the Recycle Bin is not usable here -
            // go straight to app-trash via a plain move (nothing has
            // touched the original yet, so no separate safety copy is
            // needed first).
            var moved = MoveToAppTrash(fullPath, fallbackLocation, isDirectory);
            RaiseFallback(fullPath, moved != null ? RecycleOutcome.MovedToAppTrash : RecycleOutcome.Failed,
                "The Recycle Bin is not usable for this file right now - moved to the app's own trash instead.");
            return moved != null ? RecycleOutcome.MovedToAppTrash : RecycleOutcome.Failed;
        }
        catch (Exception ex)
        {
            RaiseFallback(path, RecycleOutcome.Failed, $"Unexpected error: {ex.Message}");
            return RecycleOutcome.Failed;
        }
    }

    private static void RaiseFallback(string path, RecycleOutcome outcome, string message)
    {
        if (outcome == RecycleOutcome.Recycled) return;
        SafeEventInvoke.Invoke(OnFallback, new RecycleFallbackNotice(path, outcome, message), nameof(OnFallback));
    }

    /// <summary>Four checks, each independently confirmed to matter (see
    /// this class's own remarks): a fixed local drive (not removable/
    /// network/UNC - a Recycle Bin on one of those is either absent or not
    /// this machine's own responsibility), SHQueryRecycleBin itself
    /// succeeding for that drive, an interactive session with an Explorer
    /// shell actually running in it (the literal gap a non-interactive
    /// session leaves - SHFileOperation's own undo mechanism goes through
    /// the shell namespace, which has nothing to talk to without this),
    /// and - once a drive has already failed once this run - staying off
    /// that drive for the rest of it rather than re-trying the same
    /// failure on every subsequent delete (MarkRecycleBinUnavailableForDrive).
    /// Internal (not private) so UHP.SelfTest can predict, with no
    /// override active, what a real (non-forced) Delete call is actually
    /// about to do on THIS machine - Recycled on a real interactive
    /// session, MovedToAppTrash on CI - and assert the real outcome
    /// matches that prediction, rather than accepting either outcome as
    /// equally fine.</summary>
    internal static bool CanAttemptRecycleBin(string fullPath)
    {
        if (TestForceCanAttemptRecycleBin is { } forced) return forced;

        try
        {
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root)) return false;

            lock (UnavailableDrivesLock)
            {
                if (UnavailableDrives.Contains(root)) return false;
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady || drive.DriveType != DriveType.Fixed) return false;

            if (!HasInteractiveDesktopSession()) return false;

            var rbInfo = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            return SHQueryRecycleBin(root, ref rbInfo) == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>SHFileOperation's own undo mechanism (FOF_ALLOWUNDO) moves
    /// the file through Explorer's own shell namespace - with no Explorer
    /// shell running in this session (the literal non-interactive-session
    /// gap this class exists to catch), there is nothing for it to hand
    /// the file to.</summary>
    private static bool HasInteractiveDesktopSession()
    {
        try
        {
            if (!Environment.UserInteractive) return false;
            var sessionId = Process.GetCurrentProcess().SessionId;
            foreach (var p in Process.GetProcessesByName("explorer"))
            {
                using (p)
                {
                    if (p.SessionId == sessionId) return true;
                }
            }
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void MarkRecycleBinUnavailableForDrive(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root)) return;
        lock (UnavailableDrivesLock) { UnavailableDrives.Add(root); }
    }

    private static bool TryRecycleViaShell(string path)
    {
        if (TestTryRecycleViaShellOverride != null) return TestTryRecycleViaShellOverride(path);

        var fileOp = new SHFILEOPSTRUCT
        {
            wFunc = FoDelete,
            // Double-null-terminated per SHFileOperation's own contract
            // for pFrom, even for a single path.
            pFrom = path + "\0\0",
            fFlags = (ushort)(FofAllowUndo | FofNoConfirmation | FofSilent | FofNoErrorUi),
        };
        try
        {
            var result = SHFileOperation(ref fileOp);
            return result == 0 && fileOp.fAnyOperationsAborted == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Reads $Recycle.Bin\&lt;current user's SID&gt;\$I* directly
    /// instead of Shell.Application COM automation - chosen after a real
    /// measurement (fix/recycle-bin-verify's own PR description): full
    /// Shell.Application enumeration took up to ~700ms at ~1700 items
    /// (too slow to do inline after every delete), and - more importantly
    /// - it needs a working Explorer/COM session, which is exactly the gap
    /// this whole class exists to detect rather than depend on. The $I/$R
    /// pair format itself is undocumented but has been stable since
    /// Windows Vista; if a future Windows release ever changes it, this
    /// just always returns false (never a false positive), which only
    /// means always falling back to app-trash - never silent data loss.</summary>
    private static bool VerifyLandedInRecycleBin(string path)
    {
        if (TestVerifyLandedInRecycleBinOverride != null) return TestVerifyLandedInRecycleBinOverride(path);

        var deadline = DateTime.UtcNow + VerificationWindow;
        do
        {
            if (CheckRecycleBinOnce(path)) return true;
            Thread.Sleep(25);
        } while (DateTime.UtcNow < deadline);
        return false;
    }

    private static bool CheckRecycleBinOnce(string fullPath)
    {
        try
        {
            var root = Path.GetPathRoot(fullPath);
            // This app only ever runs on Windows (RuntimeIdentifier win-x64) -
            // CA1416 flags WindowsIdentity as "Windows-only" because this
            // project's own TargetFramework is plain net8.0, not because
            // there is any real cross-platform risk here to fix (see
            // VmService.GetCpuDescription's own identical reasoning for
            // Registry.GetValue).
#pragma warning disable CA1416
            var sid = WindowsIdentity.GetCurrent().User?.Value;
#pragma warning restore CA1416
            if (string.IsNullOrEmpty(root) || sid == null) return false;

            var rbPath = Path.Combine(root, "$Recycle.Bin", sid);
            if (!Directory.Exists(rbPath)) return false;

            var cutoff = DateTime.UtcNow.AddSeconds(-15);
            foreach (var iFile in Directory.EnumerateFiles(rbPath, "$I*"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(iFile) < cutoff) continue;
                    var text = Encoding.Unicode.GetString(File.ReadAllBytes(iFile));
                    if (text.Contains(fullPath, StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch (Exception)
                {
                    // One unreadable $I file (e.g. a race with Explorer's
                    // own cleanup) must not abort the whole scan - keep
                    // checking the rest.
                }
            }
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Worth making a safety copy only when it is cheap - never
    /// for RecycleBinFallbackLocation.LocalToFile (a disk image: could be
    /// many gigabytes, and pre-flight's own drive/session/SHQueryRecycleBin
    /// checks are the only guard there is for it - see this class's own
    /// remarks), and only up to SafetyCopySizeCapBytes even for the
    /// otherwise-always-small CentralizedAppData case (uefi-boot/&lt;id&gt; is
    /// normally a tiny staged FAT boot stub, but is ultimately sized by
    /// whatever EfiAppPath a user pointed at, so this still measures
    /// rather than assumes).</summary>
    private static bool ShouldMakeSafetyCopy(string fullPath, bool isDirectory, RecycleBinFallbackLocation fallbackLocation)
    {
        if (fallbackLocation != RecycleBinFallbackLocation.CentralizedAppData) return false;
        try
        {
            var sizeBytes = isDirectory ? GetDirectorySizeBytes(fullPath) : new FileInfo(fullPath).Length;
            if (sizeBytes > SafetyCopySizeCapBytes) return false;

            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root)) return false;
            var drive = new DriveInfo(root);
            return drive.IsReady && drive.AvailableFreeSpace > sizeBytes * 2;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static long GetDirectorySizeBytes(string dir)
    {
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            try { total += new FileInfo(file).Length; }
            catch (Exception) { /* a file that vanished mid-scan just does not count */ }
        }
        return total;
    }

    private static string? TryMakeSafetyCopy(string fullPath, RecycleBinFallbackLocation fallbackLocation, bool isDirectory)
    {
        try
        {
            var dest = ComputeTrashDestination(fullPath, fallbackLocation);
            if (isDirectory) CopyDirectoryRecursive(fullPath, dest);
            else File.Copy(fullPath, dest);
            return dest;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? MoveToAppTrash(string fullPath, RecycleBinFallbackLocation fallbackLocation, bool isDirectory)
    {
        try
        {
            var dest = ComputeTrashDestination(fullPath, fallbackLocation);
            if (isDirectory) Directory.Move(fullPath, dest);
            else File.Move(fullPath, dest);
            return dest;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void TryDeleteBestEffort(string path, bool isDirectory)
    {
        try
        {
            if (isDirectory) Directory.Delete(path, recursive: true);
            else File.Delete(path);
        }
        catch (Exception)
        {
            // Best effort only - if this fails, the original is simply left
            // behind alongside its own safety copy, which is still a safe
            // (if untidy) outcome, never a lost one.
        }
    }

    private static string ComputeTrashDestination(string fullPath, RecycleBinFallbackLocation fallbackLocation)
    {
        var trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var trashRoot = fallbackLocation == RecycleBinFallbackLocation.CentralizedAppData
            ? AppPaths.TrashDir
            : Path.Combine(
                Path.GetDirectoryName(trimmed) ?? throw new InvalidOperationException($"'{fullPath}' has no parent directory."),
                ".uhp-trash");

        var dayDir = Path.Combine(trashRoot, DateTime.Now.ToString("yyyy-MM-dd"));
        Directory.CreateDirectory(dayDir);

        var name = Path.GetFileName(trimmed);
        var dest = Path.Combine(dayDir, name);
        for (var attempt = 1; File.Exists(dest) || Directory.Exists(dest); attempt++)
            dest = Path.Combine(dayDir, $"{name}.{attempt}");
        return dest;
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)));
        foreach (var dir in Directory.GetDirectories(sourceDir))
            CopyDirectoryRecursive(dir, Path.Combine(destDir, Path.GetFileName(dir)));
    }
}
