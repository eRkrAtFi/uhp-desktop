using System.Runtime.InteropServices;

namespace UHP.SelfTest;

/// <summary>Wraps shlwapi.dll's PathMatchSpecEx - the exact matching logic
/// Windows' own common file-open dialog uses for a semicolon-separated
/// filter pattern list (vision/NEXT.md's own Browse-filter fix) - so a
/// filter string's real behavior can be verified from UHP.SelfTest without
/// ever opening a dialog window (CLAUDE.md's own "prefer verifying without
/// putting a window on the user's screen" rule).</summary>
public static class FileFilterMatching
{
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int PathMatchSpecExW(string pszFile, string pszSpec, uint dwFlags);

    // PMSF_NORMAL treats the whole pszSpec as ONE single pattern - a
    // semicolon in it is then just a literal character, never a
    // separator. Confirmed directly: "hello.elf" against "*.bin;*.elf"
    // with PMSF_NORMAL returned no match even though "*.elf" alone
    // matched it fine. PMSF_MULTIPLE is what actually turns pszSpec into
    // several semicolon-separated patterns, tried in turn - exactly what
    // Microsoft.Win32.OpenFileDialog's own Filter groups rely on.
    private const uint PMSF_MULTIPLE = 0x00000001;

    /// <summary>True if fileName matches any pattern in the semicolon-
    /// separated spec (e.g. "*.bin;*.elf;KernelImage") - same semantics
    /// Microsoft.Win32.OpenFileDialog's own Filter string uses for each of
    /// its '|'-separated groups.</summary>
    public static bool Matches(string fileName, string semicolonSeparatedSpec) =>
        PathMatchSpecExW(fileName, semicolonSeparatedSpec, PMSF_MULTIPLE) == 0; // S_OK
}
