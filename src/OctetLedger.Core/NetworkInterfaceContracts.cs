namespace OctetLedger.Core;

public enum NetworkCounterWidth
{
    Unknown,
    Bits32,
    Bits64
}

public enum NetworkCounterReliability
{
    Unavailable,
    Estimated,
    Quantized,
    Exact
}

public enum NetworkInterfaceCategory
{
    Unknown,
    PhysicalEthernet,
    PhysicalWifi,
    Loopback,
    VpnTunnel,
    VirtualTunTap,
    Bridge,
    Vlan,
    AggregateBond,
    ContainerVirtual,
    HypervisorVirtual,
    Bluetooth,
    Cellular,
    FilterPseudo
}

public enum MeasurementBoundaryRole
{
    Uncertain,
    CountedPhysical,
    ExcludedLoopback,
    ExcludedVpnTunnel,
    ExcludedVirtual,
    ExcludedFilterDuplicate,
    ExcludedSlave
}

public sealed record NetworkInterfaceClassification(
    NetworkInterfaceCategory Category,
    MeasurementBoundaryRole Role,
    bool IsLikelyPhysical,
    bool IsVpnOrTunnel,
    bool IsVirtual,
    bool IsUncertain,
    string Reason);

public sealed record NetworkInterfaceSample(
    NetworkInterfaceSnapshot Snapshot,
    NetworkCounterWidth CounterWidth,
    NetworkCounterReliability Reliability,
    bool CountersAvailable,
    string Source,
    int? SystemIndex = null,
    string? LinkKind = null,
    string? MasterInterfaceName = null,
    int? UnderlyingLinkIndex = null,
    bool HasCarrier = true,
    string? Limitations = null,
    bool IsSlave = false);

public interface INetworkInterfaceProvider
{
    string SourceName { get; }

    IReadOnlyList<NetworkInterfaceSample> ReadSamples();
}
