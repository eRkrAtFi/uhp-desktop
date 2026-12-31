using UHP.Core.Models;

namespace UHP.Desktop.Models;

/// <summary>Wraps one Services.NetworkInfo for the Networking page's own
/// read-only DataGrid (Phase 6).</summary>
public class NetworkListItem
{
    public NetworkInfo Info { get; }

    public NetworkListItem(NetworkInfo info) => Info = info;

    public string EnvironmentName => Info.EnvironmentName;
    public string EngineDisplayName => Info.EngineDisplayName;
    public string Mode => Info.Mode;
    public string GuestAddressText => Info.GuestAddress ?? "-";
    public string GatewayAddressText => Info.GatewayAddress ?? "-";

    /// <summary>v1.0 roadmap item 3 (#67) - this Environment's own
    /// active PortForward rules, joined for the RowDetailWindow row
    /// (double-click - full, selectable/copyable text, see
    /// NetworkList_MouseDoubleClick's own remarks) - e.g. "TCP
    /// 127.0.0.1:2222 -> 22; UDP 127.0.0.1:5353 -> 53" - "-" for none,
    /// same convention GuestAddressText/GatewayAddressText already use.</summary>
    public string PortForwardsText => Info.PortForwardSummaries.Count == 0 ? "-" : string.Join("; ", Info.PortForwardSummaries);

    /// <summary>Manual test feedback, 2026-12-31: the DataGrid cell
    /// itself is too narrow to usefully show 2+ rules even with
    /// TextTrimming - a single-rule cell shows that rule directly, a
    /// multi-rule cell collapses to a count ("3 rules") with the full
    /// list only in PortForwardsTooltipText/the double-click detail
    /// window, rather than an unreadable truncated run-on.</summary>
    public string PortForwardsCellText => Info.PortForwardSummaries.Count <= 1 ? PortForwardsText
        : $"{Info.PortForwardSummaries.Count} rules";

    /// <summary>Same data as PortForwardsText, one rule per line - reads
    /// better in a tooltip's own multi-line popup than a single
    /// semicolon-joined run-on does.</summary>
    public string PortForwardsTooltipText => Info.PortForwardSummaries.Count == 0 ? "-" : string.Join("\n", Info.PortForwardSummaries);
}
