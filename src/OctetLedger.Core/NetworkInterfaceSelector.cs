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
