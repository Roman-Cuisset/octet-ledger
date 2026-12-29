using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace OctetLedger.Core.Platform;

[SupportedOSPlatform("linux")]
internal sealed class LinuxNetworkInterfaceProvider : INetworkInterfaceProvider
{
    private const int AfNetlink = 16;
    private const int SockRaw = 3;
    private const int SockCloExec = 0x80000;
    private const int NetlinkRoute = 0;
    private const int SolSocket = 1;
    private const int SoRcvTimeo = 20;
    private const int Eintr = 4;
    private const int Eagain = 11;

    private const ushort RtmGetLink = 18;
    private const ushort NlmFRequest = 0x0001;
    private const ushort NlmFDump = 0x0300;
    private const ushort NlmFMulti = 0x0002;

    public string SourceName => "linux-rtnetlink";

    public IReadOnlyList<NetworkInterfaceSample> ReadSamples()
    {
        var capturedAt = DateTimeOffset.Now;
        var netlinkSamples = TryReadViaNetlink(capturedAt);
        if (netlinkSamples is not null)
            return OrderSamples(netlinkSamples);

        return OrderSamples(ReadViaProcNetDev(capturedAt));
    }

    private static List<NetworkInterfaceSample>? TryReadViaNetlink(DateTimeOffset capturedAt)
    {
        var fd = Socket(AfNetlink, SockRaw | SockCloExec, NetlinkRoute);
        if (fd < 0)
            return null;

        try
        {
            var timeout = new TimeVal { Seconds = 2, Microseconds = 0 };
            _ = SetSockOpt(fd, SolSocket, SoRcvTimeo, ref timeout, Marshal.SizeOf<TimeVal>());

            var local = new SockAddrNetlink { Family = AfNetlink, Pid = 0, Groups = 0 };
            if (Bind(fd, ref local, Marshal.SizeOf<SockAddrNetlink>()) != 0)
                return null;

            const uint sequence = 1;
            Span<byte> request = stackalloc byte[32];
            request.Clear();
            // struct nlmsghdr (16 bytes)
            BinaryPrimitives.WriteUInt32LittleEndian(request[0..4], 32);
            BinaryPrimitives.WriteUInt16LittleEndian(request[4..6], RtmGetLink);
            BinaryPrimitives.WriteUInt16LittleEndian(request[6..8], NlmFRequest | NlmFDump);
            BinaryPrimitives.WriteUInt32LittleEndian(request[8..12], sequence);
            // struct ifinfomsg (16 bytes): AF_UNSPEC (0) dumps all interfaces in the current network namespace.

            var kernel = new SockAddrNetlink { Family = AfNetlink, Pid = 0, Groups = 0 };
            var requestArray = request.ToArray();
            var sent = SendTo(fd, requestArray, (nuint)requestArray.Length, 0, ref kernel, Marshal.SizeOf<SockAddrNetlink>());
            if (sent < requestArray.Length)
                return null;

            var parsed = new List<LinuxLinkRecord>();
            var buffer = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                var done = false;
                while (!done)
                {
                    var received = Recv(fd, buffer, (nuint)buffer.Length, 0);
                    if (received < 0)
                    {
                        var errno = Marshal.GetLastPInvokeError();
                        if (errno == Eintr) continue;
                        if (errno == Eagain && parsed.Count > 0) break;
                        return null;
                    }
                    if (received == 0) break;

                    var chunk = buffer.AsSpan(0, (int)received);
                    var batch = LinuxNetlinkParser.ParseMessages(chunk, out var sawDone, out var sawError, out var sawMulti);
                    if (sawError) return null;
                    parsed.AddRange(batch);
                    if (sawDone || !sawMulti) done = true;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            if (parsed.Count == 0)
                return null;

            var indexToName = parsed
                .Where(link => link.Index > 0 && !string.IsNullOrWhiteSpace(link.Name))
                .GroupBy(link => link.Index)
                .ToDictionary(group => group.Key, group => group.First().Name);

            var samples = new List<NetworkInterfaceSample>(parsed.Count);
            foreach (var link in parsed)
            {
                if (string.IsNullOrWhiteSpace(link.Name)) continue;
                var sysfsMeta = ReadSysfsMetadata(link.Name);
                var type = DetermineInterfaceType(link.ArpType, link.LinkKind, link.Flags, sysfsMeta.IsWireless);
                var status = DetermineOperationalStatus(link.OperState, link.Flags);
                var masterName = link.MasterIndex is int master && indexToName.TryGetValue(master, out var resolved)
                    ? resolved
                    : null;
                var rxBytes = CounterDeltaCalculator.ClampToInt64(link.RxBytes);
                var txBytes = CounterDeltaCalculator.ClampToInt64(link.TxBytes);
                var snapshot = new NetworkInterfaceSnapshot(
                    link.Name,
                    link.Name,
                    link.LinkKind is { Length: > 0 } ? $"{link.Name} ({link.LinkKind})" : link.Name,
                    type,
                    status,
                    sysfsMeta.SpeedBitsPerSecond,
                    rxBytes,
                    txBytes,
                    capturedAt);
                var reliability = link.CountersAvailable
                    ? NetworkCounterReliability.Exact
                    : NetworkCounterReliability.Unavailable;
                var limitation = !link.CountersAvailable
                    ? "rtnetlink did not return interface statistics for this link."
                    : link.CounterWidth == NetworkCounterWidth.Bits32
                        ? "rtnetlink returned 32-bit IFLA_STATS counters because IFLA_STATS64 was absent."
                        : null;

                samples.Add(new NetworkInterfaceSample(
                    snapshot,
                    link.CounterWidth,
                    reliability,
                    link.CountersAvailable,
                    Source: "linux-rtnetlink",
                    SystemIndex: link.Index > 0 ? link.Index : null,
                    LinkKind: link.LinkKind,
                    MasterInterfaceName: masterName,
                    UnderlyingLinkIndex: link.UnderlyingLinkIndex > 0 ? link.UnderlyingLinkIndex : null,
                    HasCarrier: link.HasCarrier,
                    Limitations: limitation,
                    IsSlave: link.IsSlave));
            }

            return samples;
        }
        finally
        {
            _ = Close(fd);
        }
    }

    private static List<NetworkInterfaceSample> ReadViaProcNetDev(DateTimeOffset capturedAt)
    {
        const string procPath = "/proc/net/dev";
        if (!File.Exists(procPath))
            return [];

        string text;
        try
        {
            text = File.ReadAllText(procPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var entries = LinuxProcNetDevParser.Parse(text);
        var samples = new List<NetworkInterfaceSample>(entries.Count);
        foreach (var entry in entries)
        {
            var meta = ReadSysfsMetadata(entry.Name);
            var type = DetermineInterfaceType(meta.ArpType, null, meta.Flags, meta.IsWireless);
            var status = meta.OperState switch
            {
                "up" => "Up",
                "down" => "Down",
                "dormant" => "Dormant",
                "lowerlayerdown" => "LowerLayerDown",
                _ => (meta.Flags & LinuxNetlinkParser.IffUp) != 0 ? "Up" : "Unknown"
            };
            var snapshot = new NetworkInterfaceSnapshot(
                entry.Name,
                entry.Name,
                entry.Name,
                type,
                status,
                meta.SpeedBitsPerSecond,
                CounterDeltaCalculator.ClampToInt64(entry.RxBytes),
                CounterDeltaCalculator.ClampToInt64(entry.TxBytes),
                capturedAt);
            samples.Add(new NetworkInterfaceSample(
                snapshot,
                NetworkCounterWidth.Bits64,
                NetworkCounterReliability.Exact,
                CountersAvailable: true,
                Source: "linux-proc-net-dev",
                SystemIndex: meta.IfIndex,
                MasterInterfaceName: meta.MasterName,
                HasCarrier: (meta.Flags & LinuxNetlinkParser.IffLowerUp) != 0 ||
                            (meta.Flags & LinuxNetlinkParser.IffLoopback) != 0,
                Limitations: "Fallback /proc/net/dev used because rtnetlink was unavailable; topology link kind is not available.",
                IsSlave: (meta.Flags & LinuxNetlinkParser.IffSlave) != 0));
        }

        return samples;
    }

    private static SysfsMetadata ReadSysfsMetadata(string interfaceName)
    {
        var basePath = Path.Combine("/sys/class/net", interfaceName);
        if (!Directory.Exists(basePath))
            return default;

        var isWireless = Directory.Exists(Path.Combine(basePath, "wireless")) ||
                         Directory.Exists(Path.Combine(basePath, "phy80211"));
        var speedMbps = TryReadLong(Path.Combine(basePath, "speed"));
        var speedBps = speedMbps is > 0 ? speedMbps.Value * 1_000_000L : -1L;
        var arpType = (int)(TryReadLong(Path.Combine(basePath, "type")) ?? 0);
        var ifIndex = (int?)TryReadLong(Path.Combine(basePath, "ifindex"));
        var operState = TryReadTrimmed(Path.Combine(basePath, "operstate"));
        var flagsText = TryReadTrimmed(Path.Combine(basePath, "flags"));
        uint flags = 0;
        if (flagsText is not null && flagsText.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            uint.TryParse(flagsText.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out flags);

        var masterName = TryReadLinkName(Path.Combine(basePath, "master"));

        return new SysfsMetadata(isWireless, speedBps, arpType, ifIndex, operState, flags, masterName);
    }

    private static string? TryReadLinkName(string path)
    {
        try
        {
            if (!Directory.Exists(path) && !File.Exists(path)) return null;
            var target = Directory.ResolveLinkTarget(path, returnFinalTarget: false);
            return target is not null ? Path.GetFileName(target.Name) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? TryReadTrimmed(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    private static long? TryReadLong(string path)
    {
        var text = TryReadTrimmed(path);
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    internal static string DetermineInterfaceType(int arpType, string? linkKind, uint flags, bool isWireless)
    {
        if ((flags & LinuxNetlinkParser.IffLoopback) != 0 || arpType == LinuxNetlinkParser.ArphrdLoopback)
            return "Loopback";

        if (!string.IsNullOrWhiteSpace(linkKind))
        {
            var kind = linkKind.Trim().ToLowerInvariant();
            if (kind is "wireguard" or "tun" or "ovpn-dco" or "ipip" or "ip6tnl" or "gre" or "gretap" or "ip6gre" or "sit" or "vti" or "vti6" or "xfrm")
                return "Tunnel";
        }

        if (arpType is LinuxNetlinkParser.ArphrdTunnel or LinuxNetlinkParser.ArphrdTunnel6 or LinuxNetlinkParser.ArphrdNone)
            return "Tunnel";

        if (arpType == LinuxNetlinkParser.ArphrdPpp)
            return "Ppp";

        if (isWireless || arpType == LinuxNetlinkParser.ArphrdIeee80211)
            return "Wireless80211";

        if (arpType == LinuxNetlinkParser.ArphrdEther)
            return "Ethernet";

        return "Unknown";
    }

    internal static string DetermineOperationalStatus(byte operState, uint flags) => operState switch
    {
        6 => "Up", // IF_OPER_UP
        2 => "Down", // IF_OPER_DOWN
        3 => "LowerLayerDown", // IF_OPER_LOWERLAYERDOWN
        5 => "Dormant", // IF_OPER_DORMANT
        4 => "Testing", // IF_OPER_TESTING
        1 => "NotPresent", // IF_OPER_NOTPRESENT
        0 => (flags & LinuxNetlinkParser.IffUp) != 0 ? "Up" : "Down", // IF_OPER_UNKNOWN (e.g. lo, wg0, tun0)
        _ => "Unknown"
    };

    private static NetworkInterfaceSample[] OrderSamples(IEnumerable<NetworkInterfaceSample> samples) =>
        samples
            .OrderByDescending(sample => sample.Snapshot.Status == "Up")
            .ThenBy(sample => sample.Snapshot.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private readonly record struct SysfsMetadata(
        bool IsWireless,
        long SpeedBitsPerSecond,
        int ArpType,
        int? IfIndex,
        string? OperState,
        uint Flags,
        string? MasterName);

    [StructLayout(LayoutKind.Sequential)]
    private struct SockAddrNetlink
    {
        public ushort Family;
        public ushort Pad;
        public uint Pid;
        public uint Groups;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TimeVal
    {
        public long Seconds;
        public long Microseconds;
    }

    [DllImport("libc", EntryPoint = "socket", SetLastError = true)]
    private static extern int Socket(int domain, int type, int protocol);

    [DllImport("libc", EntryPoint = "bind", SetLastError = true)]
    private static extern int Bind(int fd, ref SockAddrNetlink addr, int addrLen);

    [DllImport("libc", EntryPoint = "sendto", SetLastError = true)]
    private static extern nint SendTo(int fd, byte[] buf, nuint len, int flags, ref SockAddrNetlink destAddr, int addrLen);

    [DllImport("libc", EntryPoint = "recv", SetLastError = true)]
    private static extern nint Recv(int fd, byte[] buf, nuint len, int flags);

    [DllImport("libc", EntryPoint = "setsockopt", SetLastError = true)]
    private static extern int SetSockOpt(int fd, int level, int optname, ref TimeVal optval, int optlen);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int fd);

    internal static bool IsMultipartFlag(ushort flags) => (flags & NlmFMulti) != 0;
}

internal sealed record LinuxLinkRecord(
    int Index,
    string Name,
    int ArpType,
    uint Flags,
    byte OperState,
    string? LinkKind,
    int? UnderlyingLinkIndex,
    int? MasterIndex,
    ulong RxBytes,
    ulong TxBytes,
    NetworkCounterWidth CounterWidth,
    bool CountersAvailable)
{
    public bool HasCarrier =>
        (Flags & LinuxNetlinkParser.IffLowerUp) != 0 ||
        (Flags & LinuxNetlinkParser.IffLoopback) != 0;

    public bool IsSlave => (Flags & LinuxNetlinkParser.IffSlave) != 0;
}

internal static class LinuxNetlinkParser
{
    internal const ushort NlmsgNoop = 1;
    internal const ushort NlmsgError = 2;
    internal const ushort NlmsgDone = 3;
    internal const ushort RtmNewLink = 16;
    internal const ushort NlmFMulti = 0x0002;

    internal const ushort IflaIfName = 3;
    internal const ushort IflaLink = 5;
    internal const ushort IflaStats = 7;
    internal const ushort IflaMaster = 10;
    internal const ushort IflaOperState = 16;
    internal const ushort IflaLinkInfo = 18;
    internal const ushort IflaStats64 = 23;
    internal const ushort IflaInfoKind = 1;
    internal const ushort NlaTypeMask = 0x3FFF;

    internal const uint IffUp = 1;
    internal const uint IffLoopback = 8;
    internal const uint IffRunning = 64;
    internal const uint IffSlave = 0x0800;
    internal const uint IffLowerUp = 65536;

    internal const int ArphrdEther = 1;
    internal const int ArphrdPpp = 512;
    internal const int ArphrdTunnel = 768;
    internal const int ArphrdTunnel6 = 769;
    internal const int ArphrdLoopback = 772;
    internal const int ArphrdIeee80211 = 801;
    internal const int ArphrdNone = 65534;

    private const int NlmsgHeaderSize = 16;
    private const int IfInfoHeaderSize = 16;
    private const int RtAttrHeaderSize = 4;

    internal static IReadOnlyList<LinuxLinkRecord> ParseMessages(
        ReadOnlySpan<byte> buffer,
        out bool sawDone,
        out bool sawError,
        out bool sawMulti)
    {
        sawDone = false;
        sawError = false;
        sawMulti = false;
        var results = new List<LinuxLinkRecord>();
        var offset = 0;

        while (buffer.Length - offset >= NlmsgHeaderSize)
        {
            var msgLen = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset, 4));
            var msgType = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(offset + 4, 2));
            var msgFlags = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(offset + 6, 2));

            if (msgLen < NlmsgHeaderSize || msgLen > (uint)(buffer.Length - offset))
                break;

            if ((msgFlags & NlmFMulti) != 0)
                sawMulti = true;

            if (msgType == NlmsgDone)
            {
                sawDone = true;
                break;
            }

            if (msgType == NlmsgError)
            {
                if (msgLen >= NlmsgHeaderSize + 4)
                {
                    var errorCode = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(offset + NlmsgHeaderSize, 4));
                    if (errorCode != 0)
                        sawError = true;
                }
                else
                {
                    sawError = true;
                }
                break;
            }

            if (msgType == RtmNewLink && msgLen >= NlmsgHeaderSize + IfInfoHeaderSize)
            {
                var payload = buffer.Slice(offset + NlmsgHeaderSize, (int)msgLen - NlmsgHeaderSize);
                if (ParseLinkMessage(payload) is { } link)
                    results.Add(link);
            }

            var aligned = Align4((int)msgLen);
            if (aligned <= 0 || aligned > buffer.Length - offset)
                break;
            offset += aligned;
        }

        return results;
    }

    private static LinuxLinkRecord? ParseLinkMessage(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < IfInfoHeaderSize)
            return null;

        var arpType = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(2, 2));
        var index = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4, 4));
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(8, 4));

        string? name = null;
        byte operState = 0;
        string? linkKind = null;
        int? underlyingLink = null;
        int? masterIndex = null;
        ulong rxBytes64 = 0;
        ulong txBytes64 = 0;
        var hasStats64 = false;
        ulong rxBytes32 = 0;
        ulong txBytes32 = 0;
        var hasStats32 = false;

        var attrs = payload[IfInfoHeaderSize..];
        var offset = 0;
        while (attrs.Length - offset >= RtAttrHeaderSize)
        {
            var attrLen = BinaryPrimitives.ReadUInt16LittleEndian(attrs.Slice(offset, 2));
            var attrType = (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(attrs.Slice(offset + 2, 2)) & NlaTypeMask);
            if (attrLen < RtAttrHeaderSize || attrLen > attrs.Length - offset)
                break;

            var value = attrs.Slice(offset + RtAttrHeaderSize, attrLen - RtAttrHeaderSize);
            switch (attrType)
            {
                case IflaIfName:
                    name = ReadNullTerminatedUtf8(value);
                    break;
                case IflaOperState when value.Length >= 1:
                    operState = value[0];
                    break;
                case IflaLink when value.Length >= 4:
                    underlyingLink = BinaryPrimitives.ReadInt32LittleEndian(value[..4]);
                    break;
                case IflaMaster when value.Length >= 4:
                    masterIndex = BinaryPrimitives.ReadInt32LittleEndian(value[..4]);
                    break;
                case IflaLinkInfo:
                    linkKind = ParseLinkInfoKind(value);
                    break;
                case IflaStats64 when value.Length >= 32:
                    // struct rtnl_link_stats64: rx_packets(0), tx_packets(8), rx_bytes(16), tx_bytes(24)
                    rxBytes64 = BinaryPrimitives.ReadUInt64LittleEndian(value.Slice(16, 8));
                    txBytes64 = BinaryPrimitives.ReadUInt64LittleEndian(value.Slice(24, 8));
                    hasStats64 = true;
                    break;
                case IflaStats when value.Length >= 16:
                    // struct rtnl_link_stats: rx_packets(0), tx_packets(4), rx_bytes(8), tx_bytes(12)
                    rxBytes32 = BinaryPrimitives.ReadUInt32LittleEndian(value.Slice(8, 4));
                    txBytes32 = BinaryPrimitives.ReadUInt32LittleEndian(value.Slice(12, 4));
                    hasStats32 = true;
                    break;
            }

            var aligned = Align4(attrLen);
            if (aligned <= 0 || aligned > attrs.Length - offset)
                break;
            offset += aligned;
        }

        if (string.IsNullOrWhiteSpace(name))
            return null;

        if (hasStats64)
        {
            return new LinuxLinkRecord(index, name, arpType, flags, operState, linkKind, underlyingLink, masterIndex,
                rxBytes64, txBytes64, NetworkCounterWidth.Bits64, CountersAvailable: true);
        }

        if (hasStats32)
        {
            return new LinuxLinkRecord(index, name, arpType, flags, operState, linkKind, underlyingLink, masterIndex,
                rxBytes32, txBytes32, NetworkCounterWidth.Bits32, CountersAvailable: true);
        }

        return new LinuxLinkRecord(index, name, arpType, flags, operState, linkKind, underlyingLink, masterIndex,
            0, 0, NetworkCounterWidth.Unknown, CountersAvailable: false);
    }

    private static string? ParseLinkInfoKind(ReadOnlySpan<byte> attrs)
    {
        var offset = 0;
        while (attrs.Length - offset >= RtAttrHeaderSize)
        {
            var attrLen = BinaryPrimitives.ReadUInt16LittleEndian(attrs.Slice(offset, 2));
            var attrType = (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(attrs.Slice(offset + 2, 2)) & NlaTypeMask);
            if (attrLen < RtAttrHeaderSize || attrLen > attrs.Length - offset)
                break;

            if (attrType == IflaInfoKind)
                return ReadNullTerminatedUtf8(attrs.Slice(offset + RtAttrHeaderSize, attrLen - RtAttrHeaderSize));

            var aligned = Align4(attrLen);
            if (aligned <= 0 || aligned > attrs.Length - offset)
                break;
            offset += aligned;
        }

        return null;
    }

    private static string ReadNullTerminatedUtf8(ReadOnlySpan<byte> bytes)
    {
        var zero = bytes.IndexOf((byte)0);
        if (zero >= 0) bytes = bytes[..zero];
        return Encoding.UTF8.GetString(bytes).Trim();
    }

    private static int Align4(int length) => (length + 3) & ~3;
}

internal sealed record LinuxProcNetDevEntry(string Name, ulong RxBytes, ulong TxBytes);

internal static class LinuxProcNetDevParser
{
    internal static IReadOnlyList<LinuxProcNetDevEntry> Parse(string content)
    {
        var entries = new List<LinuxProcNetDevEntry>();
        using var reader = new StringReader(content);
        // Skip the two header lines.
        _ = reader.ReadLine();
        _ = reader.ReadLine();

        while (reader.ReadLine() is { } line)
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;

            var name = line[..colon].Trim();
            if (name.Length == 0) continue;

            var fields = line[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 9) continue;

            if (ulong.TryParse(fields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var rxBytes) &&
                ulong.TryParse(fields[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out var txBytes))
            {
                entries.Add(new LinuxProcNetDevEntry(name, rxBytes, txBytes));
            }
        }

        return entries;
    }
}
