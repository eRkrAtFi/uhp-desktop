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
    /// active PortForward rules, joined for one DataGrid cell/
    /// RowDetailWindow row (e.g. "TCP 127.0.0.1:2222 -> 22; UDP
    /// 127.0.0.1:5353 -> 53") - "-" for none, same convention
    /// GuestAddressText/GatewayAddressText already use.</summary>
    public string PortForwardsText => Info.PortForwardSummaries.Count == 0 ? "-" : string.Join("; ", Info.PortForwardSummaries);
}
