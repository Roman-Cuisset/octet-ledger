using System.Net.NetworkInformation;
using OctetLedger.Core.Platform;

namespace OctetLedger.Core;

public static class NetworkInterfaceReader
{
    public static INetworkInterfaceProvider CreatePlatformProvider()
    {
        if (OperatingSystem.IsWindows())
            return new WindowsNetworkInterfaceProvider();
        if (OperatingSystem.IsLinux())
            return new LinuxNetworkInterfaceProvider();
        if (OperatingSystem.IsMacOS())
            return new MacOsNetworkInterfaceProvider();
        return new WindowsNetworkInterfaceProvider();
    }

    public static IReadOnlyList<NetworkInterfaceSample> ReadSamples() =>
        CreatePlatformProvider().ReadSamples();

    public static IReadOnlyList<NetworkInterfaceSample> ReadDistinctSamples()
    {
        var samples = ReadSamples();
        var collapsed = CollapseDuplicates(samples.Select(sample => sample.Snapshot))
            .Select(snapshot => snapshot.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return samples
            .Where(sample => collapsed.Contains(sample.Snapshot.Id))
            .OrderByDescending(sample => sample.Snapshot.Status == OperationalStatus.Up.ToString())
            .ThenBy(sample => sample.Snapshot.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<NetworkInterfaceSnapshot> ReadAll() =>
        ReadSamples().Select(sample => sample.Snapshot).ToArray();

    public static IReadOnlyList<NetworkInterfaceSnapshot> ReadDistinct()
    {
        return CollapseDuplicates(ReadAll());
    }

    public static IReadOnlyList<NetworkInterfaceSnapshot> CollapseDuplicates(
        IEnumerable<NetworkInterfaceSnapshot> snapshots)
    {
        var snapshotList = snapshots.ToArray();
        return snapshotList
            .Where(snapshot =>
            {
                var baseName = GetBaseAdapterName(snapshot.Name);
                return baseName is null || !snapshotList.Any(candidate =>
                    string.Equals(candidate.Name, baseName, StringComparison.OrdinalIgnoreCase));
            })
            .OrderByDescending(snapshot => snapshot.Status == OperationalStatus.Up.ToString())
            .ThenBy(snapshot => snapshot.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static NetworkInterfaceSnapshot? Find(string selector)
    {
        return ReadAll().FirstOrDefault(snapshot =>
            string.Equals(snapshot.Id, selector, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(snapshot.Name, selector, StringComparison.OrdinalIgnoreCase));
    }


    private static string? GetBaseAdapterName(string name)
    {
        string[] filterSuffixes =
        [
            "-Kaspersky",
            "-Npcap",
            "-QoS",
            "-WFP",
            "-Native",
            "-VirtualBox",
            "-Virtual WiFi",
            "-Hyper-V"
        ];

        var suffixIndex = filterSuffixes
            .Select(suffix => name.IndexOf(suffix, StringComparison.OrdinalIgnoreCase))
            .Where(index => index > 0)
            .DefaultIfEmpty(-1)
            .Min();

        return suffixIndex > 0 ? name[..suffixIndex] : null;
    }
}
