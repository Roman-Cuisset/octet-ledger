using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace OctetLedger.Core.Platform;

[SupportedOSPlatform("macos")]
internal sealed class MacOsNetworkInterfaceProvider : INetworkInterfaceProvider
{
    private const int CtlNet = 4;
    private const int PfLink = 18;
    private const int NetLinkGeneric = 0;
    private const int IfMibIfData = 2;
    private const int IfDataGeneral = 1;

    private const byte AfLink = 18;
    private const uint IffUp = 0x1;
    private const uint IffLoopback = 0x8;
    private const uint IffRunning = 0x40;

    public string SourceName => "macos-sysctl-ifmib";

    public IReadOnlyList<NetworkInterfaceSample> ReadSamples()
    {
        var capturedAt = DateTimeOffset.Now;
        var samples = new List<NetworkInterfaceSample>();

        if (GetIfAddrs(out var head) != 0 || head == IntPtr.Zero)
            return samples;

        try
        {
            var seenNames = new HashSet<string>(StringComparer.Ordinal);
            var current = head;
            while (current != IntPtr.Zero)
            {
                var ifa = Marshal.PtrToStructure<IfAddrs>(current);
                current = ifa.Next;

                if (ifa.Name == IntPtr.Zero || ifa.Address == IntPtr.Zero)
                    continue;

                var sdlLen = Marshal.ReadByte(ifa.Address, 0);
                var family = Marshal.ReadByte(ifa.Address, 1);
                if (family != AfLink || sdlLen < 6)
                    continue;

                var name = Marshal.PtrToStringUTF8(ifa.Name);
                if (string.IsNullOrWhiteSpace(name) || !seenNames.Add(name))
                    continue;

                var ifIndex = (ushort)Marshal.ReadInt16(ifa.Address, 2);
                var sdlType = Marshal.ReadByte(ifa.Address, 4);
                var flags = ifa.Flags;

                MacOsIfMibStats stats;
                string source;
                string? limitation;
                bool countersAvailable;

                if (ifIndex > 0 && TryQueryIfMibData(ifIndex, out stats))
                {
                    source = "macos-sysctl-ifmib";
                    countersAvailable = true;
                    limitation = stats.Width == NetworkCounterWidth.Bits32
                        ? "macOS IFMIB_IFDATA returned 32-bit counters (4 GiB wraparound risk)."
                        : "macOS interface counters may be quantized to 1 KiB steps depending on OS privacy policy; validate >4 GiB continuity on target macOS release.";
                    if (stats.Flags != 0) flags = stats.Flags;
                    if (stats.IfType != 0) sdlType = stats.IfType;
                }
                else if (ifa.Data != IntPtr.Zero && TryReadIfAddrsData(ifa.Data, out stats))
                {
                    source = "macos-getifaddrs-ifdata";
                    countersAvailable = true;
                    limitation = "Fallback getifaddrs if_data counters are 32-bit (wrap at 4 GiB) and may be rounded; verify on macOS.";
                }
                else
                {
                    stats = default;
                    source = "macos-getifaddrs-no-counters";
                    countersAvailable = false;
                    limitation = "Interface counters were unavailable from sysctl IFMIB_IFDATA and getifaddrs.";
                }

                var type = MapIfType(sdlType, name, flags);
                var status = (flags & IffUp) != 0 && (flags & IffRunning) != 0
                    ? "Up"
                    : (flags & IffUp) != 0 ? "Dormant" : "Down";
                var speed = stats.BaudRate > 0 ? CounterDeltaCalculator.ClampToInt64(stats.BaudRate) : -1L;

                var snapshot = new NetworkInterfaceSnapshot(
                    name,
                    name,
                    name,
                    type,
                    status,
                    speed,
                    CounterDeltaCalculator.ClampToInt64(stats.RxBytes),
                    CounterDeltaCalculator.ClampToInt64(stats.TxBytes),
                    capturedAt);

                samples.Add(new NetworkInterfaceSample(
                    snapshot,
                    countersAvailable ? stats.Width : NetworkCounterWidth.Unknown,
                    countersAvailable ? NetworkCounterReliability.Quantized : NetworkCounterReliability.Unavailable,
                    countersAvailable,
                    source,
                    SystemIndex: ifIndex > 0 ? ifIndex : null,
                    HasCarrier: status == "Up",
                    Limitations: limitation));
            }
        }
        finally
        {
            FreeIfAddrs(head);
        }

        return samples
            .OrderByDescending(sample => sample.Snapshot.Status == "Up")
            .ThenBy(sample => sample.Snapshot.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool TryQueryIfMibData(int ifIndex, out MacOsIfMibStats stats)
    {
        stats = default;
        var mib = new[] { CtlNet, PfLink, NetLinkGeneric, IfMibIfData, ifIndex, IfDataGeneral };
        var buffer = new byte[256];
        var length = (nuint)buffer.Length;

        if (Sysctl(mib, (uint)mib.Length, buffer, ref length, IntPtr.Zero, 0) != 0)
            return false;

        return MacOsMibParser.TryParseIfMibData(buffer.AsSpan(0, (int)length), out stats);
    }

    private static bool TryReadIfAddrsData(IntPtr dataPtr, out MacOsIfMibStats stats)
    {
        var buffer = new byte[MacOsMibParser.IfData32Size];
        Marshal.Copy(dataPtr, buffer, 0, buffer.Length);
        return MacOsMibParser.TryParseIfData32(buffer, out stats);
    }

    internal static string MapIfType(byte ifType, string name, uint flags)
    {
        if ((flags & IffLoopback) != 0 || ifType == 24) // IFT_LOOP
            return "Loopback";

        if (ifType is 23 or 53 or 131) // IFT_PPP, IFT_PROPVIRTUAL, IFT_ENC/tunnel
            return "Tunnel";

        if (ifType == 71) // IFT_IEEE80211
            return "Wireless80211";

        if (ifType == 6) // IFT_ETHER
            return "Ethernet";

        var classification = NetworkInterfaceClassifier.Classify(name, name, "Unknown");
        return classification.Category switch
        {
            NetworkInterfaceCategory.Loopback => "Loopback",
            NetworkInterfaceCategory.VpnTunnel or NetworkInterfaceCategory.VirtualTunTap => "Tunnel",
            NetworkInterfaceCategory.PhysicalWifi => "Wireless80211",
            _ => "Unknown"
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IfAddrs
    {
        public IntPtr Next;
        public IntPtr Name;
        public uint Flags;
        public IntPtr Address;
        public IntPtr Netmask;
        public IntPtr DstAddr;
        public IntPtr Data;
    }

    [DllImport("libc", EntryPoint = "getifaddrs", SetLastError = true)]
    private static extern int GetIfAddrs(out IntPtr ifap);

    [DllImport("libc", EntryPoint = "freeifaddrs")]
    private static extern void FreeIfAddrs(IntPtr ifap);

    [DllImport("libc", EntryPoint = "sysctl", SetLastError = true)]
    private static extern int Sysctl(int[] name, uint namelen, byte[] oldp, ref nuint oldlenp, IntPtr newp, nuint newlen);
}

internal readonly record struct MacOsIfMibStats(
    uint Flags,
    byte IfType,
    ulong BaudRate,
    ulong RxBytes,
    ulong TxBytes,
    NetworkCounterWidth Width);

internal static class MacOsMibParser
{
    // Darwin <net/if_mib.h> header preceding ifmd_data:
    // ifmd_name[16] + ifmd_pcount(4) + ifmd_flags(4) + ifmd_snd_len(4) + ifmd_snd_maxlen(4) + ifmd_snd_drops(4) + ifmd_filler[4](16) = 52 bytes.
    internal const int IfMibHeaderSize = 52;
    internal const int IfData32Size = 96;
    internal const int IfData64Size = 128;
    internal const int IfMibData32Size = IfMibHeaderSize + IfData32Size; // 148
    internal const int IfMibData64Size = IfMibHeaderSize + IfData64Size; // 180

    /// <summary>
    /// Strictly validates the kernel-returned buffer size before reading counters so an ABI mismatch
    /// across macOS versions or architectures fails safely instead of returning corrupted numbers.
    /// Avoids NET_RT_IFLIST2 (which has documented 4 GiB truncation issues for third-party callers, rdar://106029568).
    /// </summary>
    internal static bool TryParseIfMibData(ReadOnlySpan<byte> buffer, out MacOsIfMibStats stats)
    {
        stats = default;
        if (buffer.Length == IfMibData64Size)
        {
            var flags = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(20, 4));
            var data = buffer.Slice(IfMibHeaderSize, IfData64Size);
            var ifType = data[0];
            var baudRate = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(16, 8));
            var rxBytes = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(64, 8));
            var txBytes = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(72, 8));
            stats = new MacOsIfMibStats(flags, ifType, baudRate, rxBytes, txBytes, NetworkCounterWidth.Bits64);
            return true;
        }

        if (buffer.Length == IfMibData32Size)
        {
            var flags = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(20, 4));
            if (TryParseIfData32(buffer.Slice(IfMibHeaderSize, IfData32Size), out var parsed))
            {
                stats = parsed with { Flags = flags };
                return true;
            }
        }

        return false;
    }

    internal static bool TryParseIfData32(ReadOnlySpan<byte> data, out MacOsIfMibStats stats)
    {
        stats = default;
        if (data.Length < 48)
            return false;

        var ifType = data[0];
        var baudRate = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(16, 4));
        var rxBytes = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(40, 4));
        var txBytes = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(44, 4));
        stats = new MacOsIfMibStats(0, ifType, baudRate, rxBytes, txBytes, NetworkCounterWidth.Bits32);
        return true;
    }
}
