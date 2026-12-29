namespace OctetLedger.Core;

public sealed record VpnDeduplicationSummary(
    IReadOnlyList<NetworkInterfaceSample> CountedPhysical,
    IReadOnlyList<NetworkInterfaceSample> ExcludedVpnTunnels,
    IReadOnlyList<NetworkInterfaceSample> ExcludedVirtual,
    IReadOnlyList<NetworkInterfaceSample> ExcludedLoopback,
    IReadOnlyList<NetworkInterfaceSample> Uncertain,
    IReadOnlyList<string> Limitations);

public static class NetworkInterfaceClassifier
{
    private static readonly string[] VirtualMarkers =
    [
        "Async Adapter",
        "Bluetooth",
        "Hyper-V",
        "IP-HTTPS",
        "Kernel Debug",
        "Loopback",
        "ISATAP",
        "Npcap",
        "Pseudo-Interface",
        "Tailscale",
        "OpenVPN",
        "TAP",
        "Teredo",
        "Tunnel",
        "Virtual",
        "VirtualBox",
        "VMware",
        "VPN",
        "vEthernet",
        "vSwitch",
        "WAN Miniport",
        "Wi-Fi Direct",
        "WireGuard",
        "Wintun",
        "WSL"
    ];

    // Prefixes used by Unix/Linux/macOS drivers where descriptions often mirror interface names
    // (e.g. "tailscale0", "wg0", "utun3", "veth1a2b", "docker0", "br-012345").
    private static readonly (string Prefix, NetworkInterfaceCategory Category, MeasurementBoundaryRole Role, bool DigitsOrDelimiterOnly, string Reason)[] UnixPrefixes =
    [
        ("lo", NetworkInterfaceCategory.Loopback, MeasurementBoundaryRole.ExcludedLoopback, true, "unix_loopback_prefix"),
        ("tailscale", NetworkInterfaceCategory.VpnTunnel, MeasurementBoundaryRole.ExcludedVpnTunnel, true, "tailscale_prefix"),
        ("wg", NetworkInterfaceCategory.VpnTunnel, MeasurementBoundaryRole.ExcludedVpnTunnel, true, "wireguard_prefix"),
        ("utun", NetworkInterfaceCategory.VpnTunnel, MeasurementBoundaryRole.ExcludedVpnTunnel, true, "macos_utun_prefix"),
        ("ipsec", NetworkInterfaceCategory.VpnTunnel, MeasurementBoundaryRole.ExcludedVpnTunnel, true, "ipsec_prefix"),
        ("openvpn", NetworkInterfaceCategory.VpnTunnel, MeasurementBoundaryRole.ExcludedVpnTunnel, true, "openvpn_prefix"),
        ("ovpn", NetworkInterfaceCategory.VpnTunnel, MeasurementBoundaryRole.ExcludedVpnTunnel, true, "openvpn_prefix"),
        ("ppp", NetworkInterfaceCategory.VpnTunnel, MeasurementBoundaryRole.ExcludedVpnTunnel, true, "ppp_prefix"),
        ("zt", NetworkInterfaceCategory.VpnTunnel, MeasurementBoundaryRole.ExcludedVpnTunnel, false, "zerotier_prefix"),
        ("tun", NetworkInterfaceCategory.VirtualTunTap, MeasurementBoundaryRole.ExcludedVpnTunnel, true, "tun_prefix"),
        ("tap", NetworkInterfaceCategory.VirtualTunTap, MeasurementBoundaryRole.ExcludedVpnTunnel, true, "tap_prefix"),
        ("veth", NetworkInterfaceCategory.ContainerVirtual, MeasurementBoundaryRole.ExcludedVirtual, false, "container_veth_prefix"),
        ("docker", NetworkInterfaceCategory.ContainerVirtual, MeasurementBoundaryRole.ExcludedVirtual, true, "docker_bridge_prefix"),
        ("podman", NetworkInterfaceCategory.ContainerVirtual, MeasurementBoundaryRole.ExcludedVirtual, true, "podman_bridge_prefix"),
        ("cni", NetworkInterfaceCategory.ContainerVirtual, MeasurementBoundaryRole.ExcludedVirtual, true, "cni_bridge_prefix"),
        ("flannel", NetworkInterfaceCategory.ContainerVirtual, MeasurementBoundaryRole.ExcludedVirtual, true, "flannel_prefix"),
        ("cali", NetworkInterfaceCategory.ContainerVirtual, MeasurementBoundaryRole.ExcludedVirtual, false, "calico_prefix"),
        ("virbr", NetworkInterfaceCategory.HypervisorVirtual, MeasurementBoundaryRole.ExcludedVirtual, true, "libvirt_bridge_prefix"),
        ("vmnet", NetworkInterfaceCategory.HypervisorVirtual, MeasurementBoundaryRole.ExcludedVirtual, true, "vmware_vmnet_prefix"),
        ("vboxnet", NetworkInterfaceCategory.HypervisorVirtual, MeasurementBoundaryRole.ExcludedVirtual, true, "virtualbox_vboxnet_prefix"),
        ("vmbr", NetworkInterfaceCategory.Bridge, MeasurementBoundaryRole.ExcludedVirtual, true, "proxmox_bridge_prefix"),
        ("br-", NetworkInterfaceCategory.Bridge, MeasurementBoundaryRole.ExcludedVirtual, false, "bridge_dash_prefix"),
        ("bridge", NetworkInterfaceCategory.Bridge, MeasurementBoundaryRole.ExcludedVirtual, true, "bridge_prefix"),
        ("bond", NetworkInterfaceCategory.AggregateBond, MeasurementBoundaryRole.ExcludedVirtual, true, "bond_aggregate_prefix"),
        ("team", NetworkInterfaceCategory.AggregateBond, MeasurementBoundaryRole.ExcludedVirtual, true, "team_aggregate_prefix"),
        ("vlan", NetworkInterfaceCategory.Vlan, MeasurementBoundaryRole.ExcludedVirtual, true, "vlan_prefix"),
        ("dummy", NetworkInterfaceCategory.FilterPseudo, MeasurementBoundaryRole.ExcludedVirtual, true, "dummy_prefix"),
        ("gif", NetworkInterfaceCategory.VpnTunnel, MeasurementBoundaryRole.ExcludedVpnTunnel, true, "gif_tunnel_prefix"),
        ("stf", NetworkInterfaceCategory.VpnTunnel, MeasurementBoundaryRole.ExcludedVpnTunnel, true, "stf_tunnel_prefix"),
        ("awdl", NetworkInterfaceCategory.FilterPseudo, MeasurementBoundaryRole.ExcludedVirtual, true, "apple_awdl_prefix"),
        ("llw", NetworkInterfaceCategory.FilterPseudo, MeasurementBoundaryRole.ExcludedVirtual, true, "apple_llw_prefix"),
        ("anpi", NetworkInterfaceCategory.FilterPseudo, MeasurementBoundaryRole.ExcludedVirtual, true, "apple_anpi_prefix"),
        ("ap", NetworkInterfaceCategory.FilterPseudo, MeasurementBoundaryRole.ExcludedVirtual, true, "apple_ap_prefix"),
        ("ifb", NetworkInterfaceCategory.FilterPseudo, MeasurementBoundaryRole.ExcludedVirtual, true, "linux_ifb_prefix")
    ];

    public static NetworkInterfaceClassification Classify(NetworkInterfaceSample sample) =>
        Classify(sample.Snapshot.Name, sample.Snapshot.Description, sample.Snapshot.Type, sample.LinkKind, sample.UnderlyingLinkIndex);

    public static NetworkInterfaceClassification Classify(
        string name,
        string description,
        string type,
        string? linkKind = null,
        int? underlyingLinkIndex = null)
    {
        if (string.Equals(type, "Loopback", StringComparison.OrdinalIgnoreCase))
        {
            return new(NetworkInterfaceCategory.Loopback, MeasurementBoundaryRole.ExcludedLoopback,
                IsLikelyPhysical: false, IsVpnOrTunnel: false, IsVirtual: true, IsUncertain: false, "type_loopback");
        }

        if (!string.IsNullOrWhiteSpace(linkKind))
        {
            var kindClassification = ClassifyLinuxLinkKind(linkKind, name);
            if (kindClassification is not null)
                return kindClassification;
        }

        if (string.Equals(type, "Tunnel", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(type, "53", StringComparison.Ordinal) ||
            string.Equals(type, "131", StringComparison.Ordinal))
        {
            return new(NetworkInterfaceCategory.VpnTunnel, MeasurementBoundaryRole.ExcludedVpnTunnel,
                IsLikelyPhysical: false, IsVpnOrTunnel: true, IsVirtual: true, IsUncertain: false, "type_tunnel");
        }

        if (string.Equals(type, "Ppp", StringComparison.OrdinalIgnoreCase))
        {
            return new(NetworkInterfaceCategory.VpnTunnel, MeasurementBoundaryRole.ExcludedVpnTunnel,
                IsLikelyPhysical: false, IsVpnOrTunnel: true, IsVirtual: true, IsUncertain: false, "type_ppp");
        }

        if (string.Equals(type, "Unknown", StringComparison.OrdinalIgnoreCase))
        {
            var unixFromUnknown = TryClassifyUnixName(name);
            if (unixFromUnknown is not null) return unixFromUnknown;
            return new(NetworkInterfaceCategory.Unknown, MeasurementBoundaryRole.Uncertain,
                IsLikelyPhysical: false, IsVpnOrTunnel: false, IsVirtual: true, IsUncertain: true, "type_unknown");
        }

        var isWifi = string.Equals(type, "Wireless80211", StringComparison.OrdinalIgnoreCase);
        var isEthernet = type.Contains("Ethernet", StringComparison.OrdinalIgnoreCase);
        if (!isWifi && !isEthernet)
        {
            return new(NetworkInterfaceCategory.Unknown, MeasurementBoundaryRole.Uncertain,
                IsLikelyPhysical: false, IsVpnOrTunnel: false, IsVirtual: true, IsUncertain: true, $"type_{type}");
        }

        // The friendly name can be freely renamed on Windows. Prefer the device/driver description;
        // use the name only when older stored metadata has no description.
        var identity = string.IsNullOrWhiteSpace(description) ? name : description;
        foreach (var marker in VirtualMarkers)
        {
            if (ContainsDelimitedMarker(identity, marker))
            {
                var category = ClassifyMarkerCategory(marker);
                var isVpn = category is NetworkInterfaceCategory.VpnTunnel or NetworkInterfaceCategory.VirtualTunTap;
                var role = isVpn ? MeasurementBoundaryRole.ExcludedVpnTunnel :
                    category == NetworkInterfaceCategory.Loopback ? MeasurementBoundaryRole.ExcludedLoopback :
                    MeasurementBoundaryRole.ExcludedVirtual;
                return new(category, role, IsLikelyPhysical: false, IsVpnOrTunnel: isVpn, IsVirtual: true, IsUncertain: false,
                    $"marker_{marker.Replace(' ', '_').ToLowerInvariant()}");
            }
        }

        // Check Unix-style interface names only when description is empty or mirrors the interface name
        // (so a renamed Windows NIC like "wg0 uplink" with description "Intel(R) Ethernet" stays physical).
        if (string.IsNullOrWhiteSpace(description) || string.Equals(description, name, StringComparison.OrdinalIgnoreCase))
        {
            var unixMatch = TryClassifyUnixName(name);
            if (unixMatch is not null)
                return unixMatch;
        }

        // VLAN subinterfaces (e.g., eth0.100, en0.42) carry traffic already counted on the parent link.
        if (LooksLikeVlanSubinterface(name, description, underlyingLinkIndex))
        {
            return new(NetworkInterfaceCategory.Vlan, MeasurementBoundaryRole.ExcludedVirtual,
                IsLikelyPhysical: false, IsVpnOrTunnel: false, IsVirtual: true, IsUncertain: false, "vlan_subinterface");
        }

        return new(
            isWifi ? NetworkInterfaceCategory.PhysicalWifi : NetworkInterfaceCategory.PhysicalEthernet,
            MeasurementBoundaryRole.CountedPhysical,
            IsLikelyPhysical: true,
            IsVpnOrTunnel: false,
            IsVirtual: false,
            IsUncertain: false,
            isWifi ? "physical_wifi" : "physical_ethernet");
    }

    public static VpnDeduplicationSummary ApplyBoundaryPolicy(IEnumerable<NetworkInterfaceSample> samples)
    {
        var sampleList = samples.ToArray();
        var physical = new List<NetworkInterfaceSample>();
        var vpn = new List<NetworkInterfaceSample>();
        var virtualIfaces = new List<NetworkInterfaceSample>();
        var loopback = new List<NetworkInterfaceSample>();
        var uncertain = new List<NetworkInterfaceSample>();
        var limitations = new HashSet<string>(StringComparer.Ordinal);

        // First classify each sample individually (no MAC-based deduplication).
        var classified = sampleList
            .Select(sample => (Sample: sample, Classification: Classify(sample)))
            .ToArray();

        // Build lookup of counted physical interfaces by name so we can detect SR-IOV / netvsc
        // master-slave relationships (e.g. enP61083s1 -> master eth0) without excluding physical
        // NICs that are enslaved to a bridge/bond/team (whose master is excluded as virtual).
        var physicalMasterNames = classified
            .Where(item => item.Classification.Role == MeasurementBoundaryRole.CountedPhysical)
            .Select(item => item.Sample.Snapshot.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var (sample, classification) in classified)
        {
            if (!string.IsNullOrWhiteSpace(sample.Limitations))
                limitations.Add(sample.Limitations);

            if (classification.Role == MeasurementBoundaryRole.CountedPhysical &&
                !string.IsNullOrWhiteSpace(sample.MasterInterfaceName) &&
                physicalMasterNames.Contains(sample.MasterInterfaceName) &&
                !string.Equals(sample.Snapshot.Name, sample.MasterInterfaceName, StringComparison.OrdinalIgnoreCase))
            {
                virtualIfaces.Add(sample);
                var slaveKind = sample.IsSlave ? "IFF_SLAVE + IFLA_MASTER" : "IFLA_MASTER";
                limitations.Add(
                    $"Interface '{sample.Snapshot.Name}' is enslaved to physical master '{sample.MasterInterfaceName}' ({slaveKind}) " +
                    "and is excluded from default physical totals to prevent SR-IOV/failover double counting. " +
                    "Individual counters remain available via explicit interface selection.");
                continue;
            }

            switch (classification.Role)
            {
                case MeasurementBoundaryRole.CountedPhysical:
                    physical.Add(sample);
                    break;
                case MeasurementBoundaryRole.ExcludedLoopback:
                    loopback.Add(sample);
                    break;
                case MeasurementBoundaryRole.ExcludedVpnTunnel:
                    vpn.Add(sample);
                    break;
                case MeasurementBoundaryRole.ExcludedVirtual:
                case MeasurementBoundaryRole.ExcludedFilterDuplicate:
                case MeasurementBoundaryRole.ExcludedSlave:
                    virtualIfaces.Add(sample);
                    break;
                default:
                    uncertain.Add(sample);
                    limitations.Add($"Interface '{sample.Snapshot.Name}' has uncertain topology/classification ({classification.Reason}) and is excluded from default physical totals.");
                    break;
            }
        }

        if (vpn.Count > 0 && physical.Count > 0)
        {
            limitations.Add("Active VPN/tunnel traffic is excluded from default totals because encapsulated traffic is already counted on physical interfaces (including tunnel overhead).");
        }
        else if (vpn.Count > 0 && physical.Count == 0)
        {
            limitations.Add("Only VPN/tunnel interfaces are currently active; no physical interface was identified to avoid blind summation.");
        }

        if (vpn.Count > 1)
        {
            limitations.Add("Multiple simultaneous VPN/tunnel interfaces are active; they are tracked individually and must not be summed because nested or split tunnels can carry overlapping traffic.");
        }

        if (physical.Count > 1)
        {
            limitations.Add("Multiple physical interfaces are active; they are tracked separately rather than blindly merged.");
        }

        return new VpnDeduplicationSummary(physical, vpn, virtualIfaces, loopback, uncertain, limitations.ToArray());
    }

    private static NetworkInterfaceClassification? ClassifyLinuxLinkKind(string linkKind, string name)
    {
        var kind = linkKind.Trim().ToLowerInvariant();
        return kind switch
        {
            "wireguard" or "ovpn-dco" or "ipip" or "ip6tnl" or "gre" or "gretap" or "ip6gre" or "sit" or "vti" or "vti6" or "xfrm" or "bareudp" =>
                new(NetworkInterfaceCategory.VpnTunnel, MeasurementBoundaryRole.ExcludedVpnTunnel,
                    false, true, true, false, $"link_kind_{kind}"),
            "tun" or "tap" =>
                new(NetworkInterfaceCategory.VirtualTunTap, MeasurementBoundaryRole.ExcludedVpnTunnel,
                    false, true, true, false, $"link_kind_{kind}"),
            "bridge" =>
                new(NetworkInterfaceCategory.Bridge, MeasurementBoundaryRole.ExcludedVirtual,
                    false, false, true, false, "link_kind_bridge"),
            "vlan" =>
                new(NetworkInterfaceCategory.Vlan, MeasurementBoundaryRole.ExcludedVirtual,
                    false, false, true, false, "link_kind_vlan"),
            "bond" or "team" =>
                new(NetworkInterfaceCategory.AggregateBond, MeasurementBoundaryRole.ExcludedVirtual,
                    false, false, true, false, "link_kind_aggregate"),
            "veth" or "macvlan" or "macvtap" or "ipvlan" or "ipvtap" or "vxlan" or "geneve" or "erspan" =>
                new(NetworkInterfaceCategory.ContainerVirtual, MeasurementBoundaryRole.ExcludedVirtual,
                    false, false, true, false, $"link_kind_{kind}"),
            "dummy" or "nlmon" or "ifb" or "vrf" =>
                new(NetworkInterfaceCategory.FilterPseudo, MeasurementBoundaryRole.ExcludedVirtual,
                    false, false, true, false, $"link_kind_{kind}"),
            _ when kind.Length > 0 =>
                new(NetworkInterfaceCategory.Unknown, MeasurementBoundaryRole.Uncertain,
                    false, false, true, true, $"link_kind_unknown_{kind}_{name}"),
            _ => null
        };
    }

    private static NetworkInterfaceClassification? TryClassifyUnixName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var value = name.Trim().ToLowerInvariant();
        if (value == "lo")
            return new(NetworkInterfaceCategory.Loopback, MeasurementBoundaryRole.ExcludedLoopback, false, false, true, false, "unix_loopback");

        foreach (var (prefix, category, role, digitsOrDelimiterOnly, reason) in UnixPrefixes)
        {
            if (!value.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (value.Length == prefix.Length)
                return new(category, role, false, role == MeasurementBoundaryRole.ExcludedVpnTunnel, true, false, reason);

            var rest = value[prefix.Length..];
            if (!digitsOrDelimiterOnly)
                return new(category, role, false, role == MeasurementBoundaryRole.ExcludedVpnTunnel, true, false, reason);

            var validSuffix = rest.All(ch => char.IsAsciiDigit(ch) || ch is '-' or '_' or '.');
            if (validSuffix && char.IsAsciiDigit(rest[0]) || rest[0] is '-' or '_' or '.')
                return new(category, role, false, role == MeasurementBoundaryRole.ExcludedVpnTunnel, true, false, reason);
        }

        return null;
    }

    private static bool LooksLikeVlanSubinterface(string name, string description, int? underlyingLinkIndex)
    {
        if (underlyingLinkIndex is > 0 && !string.IsNullOrWhiteSpace(name) && name.Contains('.'))
            return true;
        if (!string.IsNullOrWhiteSpace(description) && !string.Equals(description, name, StringComparison.OrdinalIgnoreCase))
            return false;

        var dot = name.LastIndexOf('.');
        if (dot <= 0 || dot >= name.Length - 1) return false;
        return name[(dot + 1)..].All(char.IsAsciiDigit);
    }

    private static NetworkInterfaceCategory ClassifyMarkerCategory(string marker) => marker switch
    {
        "Loopback" => NetworkInterfaceCategory.Loopback,
        "Bluetooth" => NetworkInterfaceCategory.Bluetooth,
        "Hyper-V" or "VirtualBox" or "VMware" or "vEthernet" or "vSwitch" or "WSL" => NetworkInterfaceCategory.HypervisorVirtual,
        "Tailscale" or "OpenVPN" or "Tunnel" or "VPN" or "WireGuard" or "Wintun" or "IP-HTTPS" or "ISATAP" or "Teredo" => NetworkInterfaceCategory.VpnTunnel,
        "TAP" => NetworkInterfaceCategory.VirtualTunTap,
        _ => NetworkInterfaceCategory.FilterPseudo
    };

    private static bool ContainsDelimitedMarker(string identity, string marker)
    {
        var start = 0;
        while (start < identity.Length)
        {
            var index = identity.IndexOf(marker, start, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return false;
            var end = index + marker.Length;
            if ((index == 0 || !char.IsLetterOrDigit(identity[index - 1])) &&
                (end == identity.Length || !char.IsLetterOrDigit(identity[end])))
                return true;
            start = end;
        }
        return false;
    }
}
