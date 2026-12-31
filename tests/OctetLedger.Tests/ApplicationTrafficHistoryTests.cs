using OctetLedger.Core;

namespace OctetLedger.Tests;

public sealed class ApplicationTrafficHistoryTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("octetledger-app-").FullName;
    private static readonly AppTrafficAvailability Capability = new(AppTrafficCapabilityState.Available,
        AppTrafficScope.ProcessTcpUdpPayload, AppTrafficPrecision.Estimated, null, "test");
    private static readonly TrafficApplication Example = new("example", "Example", TrafficApplicationKind.Executable);

    [Fact]
    public async Task PreservesLegacyTrafficSeparatelyAndDeduplicatesPublications()
    {
        var legacy = Path.Combine(directory, "global.db");
        var path = Path.Combine(directory, "apps.db");
        var hour = ApplicationTrafficAggregation.Hour(DateTimeOffset.UtcNow);
        ApplicationTrafficStore.Add(hour, [new ApplicationTrafficRow("Example", 7, 8)], legacy);
        var original = File.ReadAllBytes(legacy);
        var history = new ApplicationTrafficHistory(path, legacy);
        var batch = new AppTrafficBatch(Guid.NewGuid(), 0, hour, hour.AddSeconds(5), Capability,
            [new(Example, hour, 10, 20), new(Example, hour, 5, 6)], EventsLost: 0);
        history.Append(batch);
        history.Append(batch);
        history.Append(batch with { Sequence = 1, FromUtc = hour.AddSeconds(5), ToUtc = hour.AddSeconds(10), Buckets = [],
            Interruption = "Probe unavailable", Capability = Capability with { Precision = AppTrafficPrecision.Unavailable },
            IsFinal = true });

        var query = new AppTrafficQuery(hour, hour.AddHours(1));
        var rows = await history.ReadTopAsync(query);
        Assert.Collection(rows,
            row => Assert.Equal(new AppTrafficSummary(Example, "test", AppTrafficScope.ProcessTcpUdpPayload, 15, 26, hour), row),
            row =>
            {
                Assert.Equal(TrafficApplicationKind.LegacyName, row.Application.Kind);
                Assert.Equal(7, row.BytesReceived);
            });
        Assert.Equal(rows[1], Assert.Single(await history.ReadTopAsync(query with { Count = 1, Offset = 1 })));
        Assert.Equal(26, Assert.Single(await history.ReadPeriodsAsync(query with { ApplicationId = Example.Id })).BytesSent);
        Assert.Equal(new AppTrafficCoverageSummary(1, 1, 1, 0, 0),
            await history.ReadCoverageSummaryAsync(hour, hour.AddHours(1)));
        Assert.Equal(original, File.ReadAllBytes(legacy));
    }

    [Fact]
    public async Task RecentRatesUseTheMeasuredIntervalAndDisappearOnStop()
    {
        var now = DateTimeOffset.UtcNow;
        var hour = ApplicationTrafficAggregation.Hour(now);
        var history = new ApplicationTrafficHistory(Path.Combine(directory, "apps.db"), Path.Combine(directory, "legacy.db"));
        var batch = new AppTrafficBatch(Guid.NewGuid(), 0, now.AddSeconds(-5), now, Capability,
            [new(Example, hour, 200, 50)]);
        history.Append(batch);
        Assert.Equal(new AppTrafficRate(Example, 40, 10), Assert.Single(await history.ReadRecentRatesAsync()));
        history.Append(batch with { Sequence = 1, IsFinal = true, FromUtc = now, ToUtc = now.AddMilliseconds(10), Buckets = [] });
        Assert.Empty(await history.ReadRecentRatesAsync());
    }

    [Fact]
    public async Task SnapshotRetainsTrafficAfterExplicitPruneAndCancellationIsHonored()
    {
        var path = Path.Combine(directory, "apps.db");
        var backup = Path.Combine(directory, "archive.db");
        var legacy = Path.Combine(directory, "missing.db");
        var history = new ApplicationTrafficHistory(path, legacy);
        var hour = ApplicationTrafficAggregation.Hour(DateTimeOffset.UtcNow);
        var query = new AppTrafficQuery(hour, hour.AddHours(1));
        Assert.Empty(await history.ReadTopAsync(query));
        Assert.False(File.Exists(path));
        history.Append(new AppTrafficBatch(Guid.NewGuid(), 0, hour, hour.AddSeconds(10), Capability,
            [new(Example, hour, 50, 20)]));
        history.Backup(backup);
        history.PruneBefore(hour.AddHours(1));
        Assert.Empty(await history.ReadTopAsync(query));
        Assert.Equal(50, Assert.Single(await new ApplicationTrafficHistory(backup, legacy).ReadTopAsync(query)).BytesReceived);
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => history.ReadTopAsync(query, canceled.Token));
    }

    [Fact]
    public async Task StopRequestDrainsAndReleasesTheCaptureLock()
    {
        var control = new ApplicationTrafficControl(directory);
        var provider = new StubProvider();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var capture = control.CaptureAsync(provider, _ => ValueTask.CompletedTask, timeout.Token);
        await provider.Started.Task.WaitAsync(timeout.Token);
        Assert.True(control.IsRunning);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            control.CaptureAsync(provider, _ => ValueTask.CompletedTask, timeout.Token));
        Assert.True(control.RequestStop());
        await capture.WaitAsync(timeout.Token);
        Assert.False(control.IsRunning);
        Assert.False(control.RequestStop());
        Assert.True(provider.Stopped);
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private sealed class StubProvider : IApplicationTrafficCaptureProvider
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Stopped { get; private set; }
        public AppTrafficAvailability GetAvailability() => Capability;

        public async Task CaptureAsync(Func<AppTrafficBatch, ValueTask> publish, CancellationToken cancellationToken)
        {
            Started.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            Stopped = true;
        }
    }
}
