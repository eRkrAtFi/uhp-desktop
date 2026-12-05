using System;
using System.IO;
using System.Runtime.InteropServices;

namespace QemuManager.Services;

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
/// a bug in this app's own cleanup code runs.</summary>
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

    /// <summary>Recycles path (a single file, or a whole directory
    /// recursively) - true on success, or if path did not exist to begin
    /// with (the same "already gone" case every File.Delete call site
    /// here already treated as success). False on any real failure
    /// (including the operation being aborted) - callers must not treat
    /// false as "deleted anyway", the entire reason this exists.</summary>
    public static bool Delete(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return true;

        var fileOp = new SHFILEOPSTRUCT
        {
            wFunc = FoDelete,
            // Double-null-terminated per SHFileOperation's own contract
            // for pFrom, even for a single path.
            pFrom = Path.GetFullPath(path) + "\0\0",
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
}
