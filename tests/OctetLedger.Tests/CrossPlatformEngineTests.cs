using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using OctetLedger.Core;
using OctetLedger.Core.Platform;

namespace OctetLedger.Tests;

public class CrossPlatformEngineTests
{
    [Theory]
    [InlineData("eth0", "eth0", "Ethernet", null, true, NetworkInterfaceCategory.PhysicalEthernet)]
    [InlineData("enp3s0", "", "Ethernet", null, true, NetworkInterfaceCategory.PhysicalEthernet)]
    [InlineData("en0", "en0", "Ethernet", null, true, NetworkInterfaceCategory.PhysicalEthernet)]
    [InlineData("wlan0", "wlan0", "Wireless80211", null, true, NetworkInterfaceCategory.PhysicalWifi)]
    [InlineData("wlp2s0", "", "Wireless80211", null, true, NetworkInterfaceCategory.PhysicalWifi)]
    [InlineData("tailscale0", "tailscale0", "Ethernet", null, false, NetworkInterfaceCategory.VpnTunnel)]
    [InlineData("wg0", "wg0", "Ethernet", null, false, NetworkInterfaceCategory.VpnTunnel)]
    [InlineData("wg0", "", "Ethernet", "wireguard", false, NetworkInterfaceCategory.VpnTunnel)]
    [InlineData("tun0", "tun0", "Ethernet", null, false, NetworkInterfaceCategory.VirtualTunTap)]
    [InlineData("tap0", "tap0", "Ethernet", null, false, NetworkInterfaceCategory.VirtualTunTap)]
    [InlineData("utun3", "utun3", "Unknown", null, false, NetworkInterfaceCategory.VpnTunnel)]
    [InlineData("openvpn0", "openvpn0", "Ethernet", null, false, NetworkInterfaceCategory.VpnTunnel)]
    [InlineData("docker0", "docker0", "Ethernet", "bridge", false, NetworkInterfaceCategory.Bridge)]
    [InlineData("veth1a2b3c4", "veth1a2b3c4", "Ethernet", "veth", false, NetworkInterfaceCategory.ContainerVirtual)]
    [InlineData("br-9f8e7d6c", "br-9f8e7d6c", "Ethernet", null, false, NetworkInterfaceCategory.Bridge)]
    [InlineData("virbr0", "virbr0", "Ethernet", null, false, NetworkInterfaceCategory.HypervisorVirtual)]
    [InlineData("bond0", "bond0", "Ethernet", "bond", false, NetworkInterfaceCategory.AggregateBond)]
    [InlineData("eth0.100", "eth0.100", "Ethernet", null, false, NetworkInterfaceCategory.Vlan)]
    [InlineData("lo", "lo", "Loopback", null, false, NetworkInterfaceCategory.Loopback)]
    [InlineData("lo0", "lo0", "Ethernet", null, false, NetworkInterfaceCategory.Loopback)]
    [InlineData("awdl0", "awdl0", "Ethernet", null, false, NetworkInterfaceCategory.FilterPseudo)]
    [InlineData("wg0 uplink", "Intel(R) Ethernet Connection I219-V", "Ethernet", null, true, NetworkInterfaceCategory.PhysicalEthernet)]
    [InlineData("custom0", "custom0", "Unknown", null, false, NetworkInterfaceCategory.Unknown)]
    public void ClassifierHandlesUnixPrefixesLinkKindsAndRenamedWindowsAdapters(
        string name,
        string description,
        string type,
        string? linkKind,
        bool expectedPhysical,
        NetworkInterfaceCategory expectedCategory)
    {
        var result = NetworkInterfaceClassifier.Classify(name, description, type, linkKind);

        Assert.Equal(expectedPhysical, result.IsLikelyPhysical);
        Assert.Equal(expectedCategory, result.Category);
        Assert.Equal(expectedPhysical, NetworkInterfaceSelector.IsLikelyPhysical(name, description, type) || linkKind is not null && expectedPhysical);
    }

    [Fact]
    public void VpnBoundaryPolicySeparatesPhysicalExcludesTunnelsAndSurfacesUncertainAdapters()
    {
        var now = DateTimeOffset.UtcNow;
        var samples = new[]
        {
            Sample("eth0", "eth0", "Ethernet", 1_000, 500, now, linkKind: null),
            Sample("wlan0", "wlan0", "Wireless80211", 2_000, 300, now, linkKind: null),
            Sample("wg0", "wg0", "Tunnel", 900, 400, now, linkKind: "wireguard"),
            Sample("tailscale0", "tailscale0", "Ethernet", 800, 200, now, linkKind: "tun"),
            Sample("docker0", "docker0", "Ethernet", 100, 50, now, linkKind: "bridge"),
            Sample("lo", "lo", "Loopback", 50_000, 50_000, now, linkKind: null),
            Sample("mystery0", "mystery0", "Unknown", 10, 10, now, linkKind: null)
        };

        var summary = NetworkInterfaceClassifier.ApplyBoundaryPolicy(samples);

        Assert.Equal(2, summary.CountedPhysical.Count);
        Assert.Equal(2, summary.ExcludedVpnTunnels.Count);
        Assert.Single(summary.ExcludedVirtual);
        Assert.Single(summary.ExcludedLoopback);
        Assert.Single(summary.Uncertain);
        Assert.NotEmpty(summary.Limitations);
    }

    [Fact]
    public void CounterDeltaCalculatorHandles64BitValuesResetsAndLongIntervalsWithoutInventingTraffic()
    {
        var t0 = new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);
        var prev = Sample("eth0", "eth0", "Ethernet", 5_000_000_000L, 1_000_000_000L, t0);
        var curr = Sample("eth0", "eth0", "Ethernet", 5_100_000_000L, 1_050_000_000L, t0.AddSeconds(60));

        var measured = CounterDeltaCalculator.Calculate(prev, curr);
        Assert.Equal(CounterDeltaOutcome.Measured, measured.Outcome);
        Assert.Equal(100_000_000L, measured.BytesReceivedDelta);
        Assert.Equal(50_000_000L, measured.BytesSentDelta);
        Assert.False(measured.IsEstimated);
        Assert.False(measured.IsGap);

        var reset = CounterDeltaCalculator.Calculate(curr, Sample("eth0", "eth0", "Ethernet", 100, 50, t0.AddSeconds(120)));
        Assert.Equal(CounterDeltaOutcome.CounterReset, reset.Outcome);
        Assert.Equal(0, reset.BytesReceivedDelta);
        Assert.Equal(0, reset.BytesSentDelta);
        Assert.True(reset.IsGap);

        var longGap = CounterDeltaCalculator.Calculate(curr, Sample("eth0", "eth0", "Ethernet", 5_200_000_000L, 1_060_000_000L, t0.AddMinutes(10)));
        Assert.Equal(CounterDeltaOutcome.LongIntervalGap, longGap.Outcome);
        Assert.Equal(100_000_000L, longGap.BytesReceivedDelta);
        Assert.True(longGap.IsGap);
    }

    [Fact]
    public void CounterDeltaCalculatorHandles32BitWraparoundConservatively()
    {
        var t0 = new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);
        var prev = Sample("en0", "en0", "Ethernet", uint.MaxValue - 1024L, 500, t0, width: NetworkCounterWidth.Bits32);
        var curr = Sample("en0", "en0", "Ethernet", 4096L, 1500, t0.AddSeconds(60), width: NetworkCounterWidth.Bits32);

        // Default conservative mode treats decrease as reset (never invents traffic).
        var conservative = CounterDeltaCalculator.Calculate(prev, curr);
        Assert.Equal(CounterDeltaOutcome.CounterReset, conservative.Outcome);
        Assert.Equal(0, conservative.BytesReceivedDelta);

        // Explicit 32-bit wraparound mode recovers the exact delta when within plausible rate bounds.
        var wrapped = CounterDeltaCalculator.Calculate(prev, curr, allow32BitWraparound: true);
        Assert.Equal(CounterDeltaOutcome.CounterWrapped32Bit, wrapped.Outcome);
        Assert.Equal(1025L + 4096L, wrapped.BytesReceivedDelta);
        Assert.Equal(1000L, wrapped.BytesSentDelta);
        Assert.True(wrapped.IsEstimated);
    }

    [Fact]
    public void CounterDeltaCalculatorDetectsUnavailableReusedIdentityAndMonotonicRate()
    {
        var t0 = new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);
        var prev = Sample("wg0", "wg0", "Tunnel", 1000, 500, t0, systemIndex: 4, linkKind: "wireguard");
        var reused = Sample("wg0", "wg0", "Tunnel", 2000, 800, t0.AddSeconds(60), systemIndex: 9, linkKind: "wireguard");
        var unavailable = prev with { CountersAvailable = false, Reliability = NetworkCounterReliability.Unavailable };

        Assert.Equal(CounterDeltaOutcome.InterfaceIdReused, CounterDeltaCalculator.Calculate(prev, reused).Outcome);
        Assert.Equal(CounterDeltaOutcome.CounterUnavailable, CounterDeltaCalculator.Calculate(prev, unavailable).Outcome);
        Assert.Equal(CounterDeltaOutcome.BaselineCreated, CounterDeltaCalculator.Calculate(null, prev).Outcome);

        var rate = CounterDeltaCalculator.CalculateMonotonicRate(100, 50, 1100, 550, TimeSpan.FromSeconds(10));
        Assert.Equal(100, rate.ReceivedBytesPerSecond);
        Assert.Equal(50, rate.SentBytesPerSecond);
        Assert.Equal(0, CounterDeltaCalculator.CalculateMonotonicRate(1000, 500, 100, 50, TimeSpan.FromSeconds(10)).TotalBytesPerSecond);
    }

    [Fact]
    public void LinuxNetlinkParserReads64BitCountersLinkKindMasterAndDone()
    {
        const ulong expectedRx = 6_000_000_000UL;
        const ulong expectedTx = 2_500_000_000UL;
        var message = BuildNetlinkLinkMessage(
            index: 7,
            arpType: LinuxNetlinkParser.ArphrdEther,
            flags: LinuxNetlinkParser.IffUp | LinuxNetlinkParser.IffLowerUp,
            name: "wg0",
            operState: 6,
            linkKind: "wireguard",
            rxBytes: expectedRx,
            txBytes: expectedTx,
            masterIndex: 2);
        var done = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(done.AsSpan(0, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(done.AsSpan(4, 2), LinuxNetlinkParser.NlmsgDone);
        var combined = message.Concat(done).ToArray();

        var links = LinuxNetlinkParser.ParseMessages(combined, out var sawDone, out var sawError, out var sawMulti);

        Assert.True(sawDone);
        Assert.False(sawError);
        Assert.True(sawMulti);
        var link = Assert.Single(links);
        Assert.Equal("wg0", link.Name);
        Assert.Equal(7, link.Index);
        Assert.Equal(2, link.MasterIndex);
        Assert.Equal("wireguard", link.LinkKind);
        Assert.Equal(NetworkCounterWidth.Bits64, link.CounterWidth);
        Assert.Equal(expectedRx, link.RxBytes);
        Assert.Equal(expectedTx, link.TxBytes);
        Assert.True(link.CountersAvailable);
    }

    [Fact]
    public void LinuxNetlinkParserHandlesErrorAndTruncatedFramesSafely()
    {
        var errorMsg = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(errorMsg.AsSpan(0, 4), 20);
        BinaryPrimitives.WriteUInt16LittleEndian(errorMsg.AsSpan(4, 2), LinuxNetlinkParser.NlmsgError);
        BinaryPrimitives.WriteInt32LittleEndian(errorMsg.AsSpan(16, 4), -13); // -EACCES

        var links = LinuxNetlinkParser.ParseMessages(errorMsg, out _, out var sawError, out _);
        Assert.True(sawError);
        Assert.Empty(links);

        Assert.Empty(LinuxNetlinkParser.ParseMessages([1, 2, 3], out _, out _, out _));
    }

    [Fact]
    public void LinuxProcNetDevParserReads64BitByteColumns()
    {
        const string sample = """
            Inter-|   Receive                                                |  Transmit
             face |bytes    packets errs drop fifo frame compressed multicast|bytes    packets errs drop fifo colls carrier compressed
                lo: 123456    100    0    0    0     0          0         0   123456    100    0    0    0     0       0          0
              eth0: 8589934592 50000 0    0    0     0          0         0 4294967296 30000 0    0    0     0       0          0
            """;

        var entries = LinuxProcNetDevParser.Parse(sample);

        Assert.Equal(2, entries.Count);
        Assert.Equal("eth0", entries[1].Name);
        Assert.Equal(8_589_934_592UL, entries[1].RxBytes);
        Assert.Equal(4_294_967_296UL, entries[1].TxBytes);
    }

    [Fact]
    public void MacOsMibParserValidatesExactSizesAndReads64BitAnd32BitCounters()
    {
        var buf64 = new byte[MacOsMibParser.IfMibData64Size];
        BinaryPrimitives.WriteUInt32LittleEndian(buf64.AsSpan(20, 4), 0x41); // IFF_UP | IFF_RUNNING
        buf64[MacOsMibParser.IfMibHeaderSize] = 6; // IFT_ETHER
        BinaryPrimitives.WriteUInt64LittleEndian(buf64.AsSpan(MacOsMibParser.IfMibHeaderSize + 16, 8), 1_000_000_000UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf64.AsSpan(MacOsMibParser.IfMibHeaderSize + 64, 8), 5_368_709_120UL); // 5 GiB
        BinaryPrimitives.WriteUInt64LittleEndian(buf64.AsSpan(MacOsMibParser.IfMibHeaderSize + 72, 8), 2_147_483_648UL);

        Assert.True(MacOsMibParser.TryParseIfMibData(buf64, out var stats64));
        Assert.Equal(NetworkCounterWidth.Bits64, stats64.Width);
        Assert.Equal(5_368_709_120UL, stats64.RxBytes);
        Assert.Equal(2_147_483_648UL, stats64.TxBytes);
        Assert.Equal(1_000_000_000UL, stats64.BaudRate);

        var buf32 = new byte[MacOsMibParser.IfMibData32Size];
        buf32[MacOsMibParser.IfMibHeaderSize] = 6;
        BinaryPrimitives.WriteUInt32LittleEndian(buf32.AsSpan(MacOsMibParser.IfMibHeaderSize + 40, 4), 123_456u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf32.AsSpan(MacOsMibParser.IfMibHeaderSize + 44, 4), 65_432u);

        Assert.True(MacOsMibParser.TryParseIfMibData(buf32, out var stats32));
        Assert.Equal(NetworkCounterWidth.Bits32, stats32.Width);
        Assert.Equal(123_456UL, stats32.RxBytes);
        Assert.Equal(65_432UL, stats32.TxBytes);

        // Reject unexpected ABI sizes instead of reading garbage.
        Assert.False(MacOsMibParser.TryParseIfMibData(new byte[160], out _));
    }

    [Fact]
    public void ApplicationTrafficAbstractionsNeverConflateUnavailableWithZero()
    {
        var provider = UnsupportedApplicationTrafficProvider.ForCurrentPlatform();
        var availability = provider.GetAvailability();

        Assert.False(availability.IsAvailable);
        Assert.Equal(AppTrafficCapabilityState.UnsupportedPlatform, availability.State);
        Assert.Equal(AppTrafficPrecision.Unavailable, availability.Precision);

        var p1 = new ProcessIdentity(1234, new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero), "app");
        var p2 = new ProcessIdentity(1234, new DateTimeOffset(2026, 12, 24, 9, 5, 0, TimeSpan.Zero), "other");
        Assert.NotEqual(p1.StableKey, p2.StableKey);

        var unavailable = new AppTrafficMeasurement(p1, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow,
            null, null, AppTrafficPrecision.Unavailable, IsEstimated: false, IsPartial: false);
        Assert.False(unavailable.IsDataAvailable);
    }

    [Fact]
    public void CollectorUnitBuildersEscapePathsProperly()
    {
        var systemd = CollectorTaskManager.BuildSystemdUserUnit("/opt/my apps/octetledger", "/home/alice/.local/share/OctetLedger");
        Assert.Contains("ExecStart=\"/opt/my apps/octetledger\" monitor --quiet --background", systemd);
        Assert.Contains("XDG_DATA_HOME=/home/alice/.local/share", systemd);

        var plist = CollectorTaskManager.BuildLaunchAgentPlist("/Applications/OctetLedger & Co/octetledger", "/Users/alice/Library/Application Support/OctetLedger/launchd.err.log");
        Assert.Contains("OctetLedger &amp; Co/octetledger", plist);
        Assert.Contains(CollectorTaskManager.LaunchAgentLabel, plist);
    }

    [Theory]
    [InlineData(true, false, false, Architecture.X64, "win-x64")]
    [InlineData(true, false, false, Architecture.Arm64, "win-arm64")]
    [InlineData(false, true, false, Architecture.X64, "linux-x64")]
    [InlineData(false, true, false, Architecture.Arm64, "linux-arm64")]
    [InlineData(false, false, true, Architecture.X64, "osx-x64")]
    [InlineData(false, false, true, Architecture.Arm64, "osx-arm64")]
    public void UpdateCheckerResolvesAllSixTargetRuntimeIdentifiers(
        bool isWindows, bool isLinux, bool isMacOS, Architecture arch, string expected)
    {
        Assert.Equal(expected, UpdateChecker.ResolveRuntimeIdentifier(isWindows, isLinux, isMacOS, arch));
    }

    private static NetworkInterfaceSample Sample(
        string id,
        string name,
        string type,
        long rx,
        long tx,
        DateTimeOffset at,
        NetworkCounterWidth width = NetworkCounterWidth.Bits64,
        int? systemIndex = null,
        string? linkKind = null)
    {
        return new NetworkInterfaceSample(
            new NetworkInterfaceSnapshot(id, name, name, type, "Up", 1_000_000_000, rx, tx, at),
            width,
            width == NetworkCounterWidth.Bits32 ? NetworkCounterReliability.Quantized : NetworkCounterReliability.Exact,
            CountersAvailable: true,
            Source: "test",
            SystemIndex: systemIndex,
            LinkKind: linkKind);
    }

    private static byte[] BuildNetlinkLinkMessage(
        int index,
        ushort arpType,
        uint flags,
        string name,
        byte operState,
        string linkKind,
        ulong rxBytes,
        ulong txBytes,
        int masterIndex)
    {
        var attrs = new List<byte>();
        AppendAttr(attrs, LinuxNetlinkParser.IflaIfName, Encoding.UTF8.GetBytes(name + "\0"));
        AppendAttr(attrs, LinuxNetlinkParser.IflaOperState, [operState]);
        var masterBytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(masterBytes, masterIndex);
        AppendAttr(attrs, LinuxNetlinkParser.IflaMaster, masterBytes);

        var stats64 = new byte[200];
        BinaryPrimitives.WriteUInt64LittleEndian(stats64.AsSpan(16, 8), rxBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(stats64.AsSpan(24, 8), txBytes);
        AppendAttr(attrs, LinuxNetlinkParser.IflaStats64, stats64);

        var infoKind = new List<byte>();
        AppendAttr(infoKind, LinuxNetlinkParser.IflaInfoKind, Encoding.UTF8.GetBytes(linkKind + "\0"));
        AppendAttr(attrs, LinuxNetlinkParser.IflaLinkInfo, [.. infoKind]);

        var totalLen = 16 + 16 + attrs.Count;
        var msg = new byte[totalLen];
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(0, 4), (uint)totalLen);
        BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(4, 2), LinuxNetlinkParser.RtmNewLink);
        BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(6, 2), LinuxNetlinkParser.NlmFMulti);
        BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(18, 2), arpType);
        BinaryPrimitives.WriteInt32LittleEndian(msg.AsSpan(20, 4), index);
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(24, 4), flags);
        attrs.CopyTo(msg, 32);
        return msg;
    }

    private static void AppendAttr(List<byte> target, ushort type, byte[] value)
    {
        var len = 4 + value.Length;
        var paddedLen = (len + 3) & ~3;
        var header = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0, 2), (ushort)len);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(2, 2), type);
        target.AddRange(header);
        target.AddRange(value);
        for (var i = len; i < paddedLen; i++)
            target.Add(0);
    }
}
