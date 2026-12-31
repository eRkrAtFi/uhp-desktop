using System.Collections.Generic;

namespace UHP.Core.Models;

/// <summary>One Environment's own network configuration, read-only - the
/// Networking page's own list. See Services.IVmService.GetNetworkInventory.</summary>
public record NetworkInfo(
    string EnvironmentName,
    string EngineDisplayName,
    /// <summary>"NAT" or "none" - Platform.NetworkMode's own values
    /// ("user"/anything else) translated to display-ready text, the same
    /// convention VmHardwareDescription already uses throughout.</summary>
    string Mode,
    /// <summary>The guest's own address under NAT - both engines' default
    /// user-mode network is 10.0.2.0/24 (QEMU's own long-standing
    /// built-in default; riscv-emu's net.c deliberately matches it, see
    /// its own NET_GUEST_IP) - null for Mode == "none".</summary>
    string? GuestAddress,
    /// <summary>The gateway/DNS address under NAT - null for Mode ==
    /// "none".</summary>
    string? GatewayAddress,
    /// <summary>v1.0 roadmap item 3 (#67) - this Environment's own active
    /// PortForward rules, pre-formatted for display (e.g. "TCP
    /// 127.0.0.1:2222 -> 22" - VmService's own, slightly more explicit
    /// variant of VmProcessManager.DescribePortForward, which the
    /// Summary tab's own card uses instead; this one spells out the
    /// guest port too, since the Networking page has no per-row "guest
    /// port 22" context line the way the Summary tab's card does).
    /// Always empty for riscv-emu (no hostfwd equivalent at all) and for
    /// Mode == "none" (no NAT backend for a rule to attach to).</summary>
    IReadOnlyList<string> PortForwardSummaries);
