using System.Collections.Generic;
using System.Linq;

namespace UHP.Core.Services;

/// <summary>One DataGrid column's identity and current XAML-declared sizing,
/// as MainWindow.xaml.cs's own RestoreColumnWidths/SaveColumnWidths see it -
/// kept WPF-free so UHP.SelfTest can exercise the actual restore/save logic
/// directly, the same way every other Core-side rule in this project already
/// is (see VmProcessManager.ValidatePortForwards for the established
/// pattern).</summary>
public readonly record struct ColumnWidthSpec(string Header, bool IsStar);

/// <summary>The logic behind AppSettings.ColumnWidths - factored out of
/// MainWindow.xaml.cs after a real, confirmed bug (2026-12-31): a star-sized
/// (proportional) DataGrid column that had EVER been saved while it was
/// still pixel-sized (true for every settings.json saved before the
/// Networking page's columns were converted from fixed pixel widths to
/// star/*) got that stale PIXEL number permanently re-applied as an absolute
/// width on every later launch - RestoreColumnWidths had no way to tell "this
/// saved number was a pixel width" apart from "this saved number was a star
/// weight," since both were just a bare double under the same key. Confirmed
/// directly against a real user's own settings.json, read-only copied into
/// an isolated test dir: with the stale save present, the Networking page's
/// columns rendered clamped to their own MinWidth with the real window width
/// left unused - this was never about any WPF DataGrid star-column
/// recompute quirk (an earlier theory in this same investigation, reverted
/// once this was found), just a straightforward unit-type mix-up.
///
/// Fixed two ways, both load-bearing:
/// 1. A star column's saved key gets a "*" suffix distinct from a pixel
///    column's key, so an old pixel-only save is simply absent under the
///    star key the first time a column becomes star-sized - nothing to
///    misinterpret, nothing to migrate.
/// 2. A per-grid fingerprint (the exact ordered list of column headers) is
///    saved alongside the widths; if a grid's current column set doesn't
///    match byte-for-byte (a column added, removed, renamed, or reordered
///    since the save), the WHOLE saved set for that grid is discarded rather
///    than partially re-applied against a shape it was never measured
///    against.</summary>
public static class ColumnWidthPersistence
{
    public static string ComputeFingerprint(IEnumerable<ColumnWidthSpec> columns) =>
        string.Join("|", columns.Select(c => c.Header));

    private static string PixelKey(string gridKey, string header) => $"{gridKey}.{header}";
    private static string StarKey(string gridKey, string header) => $"{gridKey}.{header}*";

    /// <summary>What RestoreColumnWidths should actually apply: a map from
    /// column header to the width to set (a star weight for a column
    /// currently star-sized, a pixel width otherwise) - columns absent from
    /// the result should be left at their own XAML-declared default,
    /// whether because nothing was ever saved for them or because the
    /// saved set as a whole was judged stale.</summary>
    public static IReadOnlyDictionary<string, double> Resolve(
        IReadOnlyList<ColumnWidthSpec> currentColumns,
        IReadOnlyDictionary<string, double> savedWidths,
        IReadOnlyDictionary<string, string> savedFingerprints,
        string gridKey)
    {
        var result = new Dictionary<string, double>();
        if (!savedFingerprints.TryGetValue(gridKey, out var savedFingerprint)) return result;
        if (savedFingerprint != ComputeFingerprint(currentColumns)) return result;

        foreach (var column in currentColumns)
        {
            var key = column.IsStar ? StarKey(gridKey, column.Header) : PixelKey(gridKey, column.Header);
            if (savedWidths.TryGetValue(key, out var width) && width > 0)
                result[column.Header] = width;
        }
        return result;
    }

    /// <summary>What SaveColumnWidths should write back - one ColumnWidths
    /// entry per column (star weight under the "*" key for a star column,
    /// actual pixel width otherwise) plus this grid's own fingerprint entry,
    /// merged into the caller's existing dictionaries (other grids' entries
    /// untouched).</summary>
    public static void Save(
        IReadOnlyList<(ColumnWidthSpec Column, double CurrentWidthOrWeight)> currentColumns,
        IDictionary<string, double> widths,
        IDictionary<string, string> fingerprints,
        string gridKey)
    {
        fingerprints[gridKey] = ComputeFingerprint(currentColumns.Select(c => c.Column));
        foreach (var (column, widthOrWeight) in currentColumns)
        {
            var key = column.IsStar ? StarKey(gridKey, column.Header) : PixelKey(gridKey, column.Header);
            widths[key] = widthOrWeight;
        }
    }
}
