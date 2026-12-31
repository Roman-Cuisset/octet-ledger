using OctetLedger.Core;

namespace OctetLedger.Tests;

public sealed class ApplicationTrafficProviderTests
{
    [Fact]
    public void ExitedProcessCanBeAttributedUntilItsExitWithoutReusingItsIdentity()
    {
        var start = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var next = start.AddSeconds(5);
        var index = new WindowsTrafficProcessIndex(_ => null);
        index.Start(42, start, "first.exe");
        var first = index.Find(42, start.AddSeconds(1));
        index.Stop(42, start.AddSeconds(2));
        Assert.Equal(first, index.Find(42, start.AddSeconds(1)));
        Assert.Equal(TrafficApplicationKind.Unattributed, index.Find(42, next).Kind);

        index.Start(42, next, "first.exe");
        Assert.NotEqual(first.Id, index.Find(42, next).Id);
        Assert.Equal(TrafficApplicationKind.Unattributed, index.Find(42, start).Kind);
    }

    [Fact]
    public void SameNameExecutablesRemainDistinctAndAnUnverifiedPidIsNotAttributed()
    {
        var now = DateTimeOffset.UtcNow;
        var left = new ProcessIdentity(100, now, "app", Path.GetFullPath("left/app"));
        var right = new ProcessIdentity(101, now, "app", Path.GetFullPath("right/app"));
        Assert.NotEqual(TrafficApplicationIdentity.Resolve("test", left).Id,
            TrafficApplicationIdentity.Resolve("test", right).Id);
        Assert.Equal(TrafficApplicationKind.Unattributed,
            TrafficApplicationIdentity.Resolve("test", left with { ProcessStartTimeUtc = null }).Kind);
        var index = new WindowsTrafficProcessIndex(_ => left);
        Assert.Equal(TrafficApplicationKind.Unattributed, index.Find(100, now.AddTicks(-1)).Kind);
    }

    [Fact]
    public void AggregationBoundsMemoryAndKeepsDirectionsAndUtcHours()
    {
        var capture = new ApplicationTrafficAggregation(maximumBuckets: 2);
        var midnight = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var app = new TrafficApplication("test:app", "Test", TrafficApplicationKind.Executable);
        capture.Record(midnight.AddTicks(-1).ToOffset(TimeSpan.FromHours(2)), app, 10, 0);
        capture.Record(midnight, app, 0, 20);
        capture.Record(midnight, app with { Id = "other" }, 100, 100);
        capture.Record(midnight, app, 30, 40);
        var (buckets, overflow) = capture.Drain();

        Assert.Equal(1, overflow);
        Assert.Equal(new AppTrafficBucket(app, midnight.AddHours(-1), 10, 0), buckets[0]);
        Assert.Equal(new AppTrafficBucket(app, midnight, 30, 60), buckets[1]);
        Assert.Empty(capture.Drain().Buckets);
    }

    [Fact]
    public void LinuxCountsCounterDeltasOnlyAndDoesNotGuessOwners()
    {
        var app = new TrafficApplication("app", "Example", TrafficApplicationKind.Executable);
        var owner = new LinuxSocketOwner("instance", app);
        var earlier = new Dictionary<ulong, LinuxSocketCounter> { [1] = new(12, 10, 20, owner), [2] = new(13, 10, 20, owner) };
        var later = new Dictionary<ulong, LinuxSocketCounter>
        {
            [1] = new(12, 110, 45, owner),
            [2] = new(13, 50, 29, owner with { ProcessInstance = "replacement" }),
            [3] = new(14, 400, 500, owner)
        };
        var aggregation = new ApplicationTrafficAggregation();
        LinuxApplicationTrafficProvider.RecordDeltas(earlier, later, DateTimeOffset.UtcNow, aggregation);
        var rows = aggregation.Drain().Buckets;
        Assert.Contains(rows, row => row.Application == app && row.BytesReceived == 100 && row.BytesSent == 25);
        Assert.Contains(rows, row => row.Application.Kind == TrafficApplicationKind.Unattributed && row.BytesReceived == 40 && row.BytesSent == 9);
        Assert.Equal(2, rows.Length);
    }

    [Theory]
    [InlineData("a.b.app.123,1234,5678,", 123)]
    [InlineData("\"App, with a comma.456\",1234,5678,", 456)]
    public void MacParserReadsOnlyRawProcessCounters(string line, int pid)
    {
        Assert.True(MacApplicationTrafficProvider.IsHeader(",bytes_in,bytes_out,"));
        Assert.True(MacApplicationTrafficProvider.TryReadRow(line, out var row));
        Assert.Equal(new MacApplicationTrafficProvider.NettopRow(pid, 1234, 5678), row);
        Assert.False(MacApplicationTrafficProvider.TryReadRow("app.1,-1,2,", out _));
    }
}
