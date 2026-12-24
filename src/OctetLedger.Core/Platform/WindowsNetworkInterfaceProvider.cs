using System.Net.NetworkInformation;

namespace OctetLedger.Core.Platform;

internal sealed class WindowsNetworkInterfaceProvider : INetworkInterfaceProvider
{
    public string SourceName => "windows-ip-helper";

    public IReadOnlyList<NetworkInterfaceSample> ReadSamples()
    {
        var capturedAt = DateTimeOffset.Now;
        var samples = new List<NetworkInterfaceSample>();

        foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                var statistics = networkInterface.GetIPStatistics();
                var snapshot = new NetworkInterfaceSnapshot(
                    networkInterface.Id,
                    networkInterface.Name,
                    networkInterface.Description,
                    networkInterface.NetworkInterfaceType.ToString(),
                    networkInterface.OperationalStatus.ToString(),
                    networkInterface.Speed,
                    statistics.BytesReceived,
                    statistics.BytesSent,
                    capturedAt);
                samples.Add(new NetworkInterfaceSample(
                    snapshot,
                    NetworkCounterWidth.Bits64,
                    NetworkCounterReliability.Exact,
                    CountersAvailable: true,
                    Source: SourceName,
                    HasCarrier: networkInterface.OperationalStatus == OperationalStatus.Up));
            }
            catch (NetworkInformationException)
            {
                // Some short-lived virtual adapters disappear while being read.
            }
        }

        return samples
            .OrderByDescending(sample => sample.Snapshot.Status == OperationalStatus.Up.ToString())
            .ThenBy(sample => sample.Snapshot.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
