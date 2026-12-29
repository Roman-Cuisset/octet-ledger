namespace OctetLedger.Core;

public static class NetworkInterfaceSelector
{
    public static NetworkInterfaceSnapshot? SelectPrimary(
        IEnumerable<NetworkInterfaceSnapshot> snapshots,
        string? preferredInterfaceId = null)
    {
        var active = snapshots.Where(snapshot => snapshot.Status == "Up").ToArray();

        if (!string.IsNullOrWhiteSpace(preferredInterfaceId))
        {
            var preferred = active.FirstOrDefault(snapshot =>
                string.Equals(snapshot.Id, preferredInterfaceId, StringComparison.OrdinalIgnoreCase));
            if (preferred is not null)
            {
                return preferred;
            }
        }

        return active
            .Where(snapshot => IsLikelyPhysical(snapshot.Name, snapshot.Description, snapshot.Type))
            .OrderByDescending(snapshot => snapshot.BytesReceived + snapshot.BytesSent)
            .FirstOrDefault();
    }

    /// <summary>Selects the primary active physical interface using full sample topology metadata (including Linux IFLA_MASTER SR-IOV exclusion).</summary>
    public static NetworkInterfaceSample? SelectPrimary(
        IEnumerable<NetworkInterfaceSample> samples,
        string? preferredInterfaceId = null)
    {
        var active = samples.Where(sample => sample.Snapshot.Status == "Up").ToArray();
        if (active.Length == 0) return null;

        if (!string.IsNullOrWhiteSpace(preferredInterfaceId))
        {
            var preferred = active.FirstOrDefault(sample =>
                string.Equals(sample.Snapshot.Id, preferredInterfaceId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(sample.Snapshot.Name, preferredInterfaceId, StringComparison.OrdinalIgnoreCase));
            if (preferred is not null)
                return preferred;
        }

        var policy = NetworkInterfaceClassifier.ApplyBoundaryPolicy(active);
        return policy.CountedPhysical
            .OrderByDescending(sample => sample.Snapshot.BytesReceived + sample.Snapshot.BytesSent)
            .FirstOrDefault();
    }

    public static NetworkInterfaceSnapshot? Resolve(
        IEnumerable<NetworkInterfaceSnapshot> snapshots,
        string selector)
    {
        return snapshots.FirstOrDefault(snapshot =>
            string.Equals(snapshot.Id, selector, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(snapshot.Name, selector, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsLikelyPhysical(string name, string description, string type) =>
        NetworkInterfaceClassifier.Classify(name, description, type).IsLikelyPhysical;
}
