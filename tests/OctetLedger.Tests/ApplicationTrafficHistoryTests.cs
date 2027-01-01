using Microsoft.Data.Sqlite;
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
        history.Append(batch with
        {
            Sequence = 1,
            FromUtc = hour.AddSeconds(5),
            ToUtc = hour.AddSeconds(10),
            Buckets = [],
            Interruption = "Probe unavailable",
            Capability = Capability with { Precision = AppTrafficPrecision.Unavailable },
            IsFinal = true
        });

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
    public async Task FailedBatchLeavesNoPartialHistoryAndCanBeRetried()
    {
        var file = Path.Combine(directory, "apps.db");
        var history = new ApplicationTrafficHistory(file, Path.Combine(directory, "legacy.db"));
        var hour = ApplicationTrafficAggregation.Hour(DateTimeOffset.UtcNow);
        var seed = new AppTrafficBatch(Guid.NewGuid(), 0, hour, hour.AddSeconds(5), Capability, []);
        history.Append(seed);
        using var fault = new SqliteConnection($"Data Source={file};Pooling=False");
        fault.Open();
        using var command = fault.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER fail_qualification_write BEFORE INSERT ON application_hour WHEN NEW.rx = 99
            BEGIN SELECT RAISE(ABORT, 'qualification write failed'); END;
            """;
        command.ExecuteNonQuery();

        var pending = seed with { Sequence = 1, Buckets = [new(Example, hour, 10, 20), new(Example with { Id = "other" }, hour, 99, 29)] };
        Assert.Throws<SqliteException>(() => history.Append(pending));
        var query = new AppTrafficQuery(hour, hour.AddHours(1));
        Assert.Empty(await history.ReadTopAsync(query));
        Assert.Single(await history.ReadCoverageAsync(hour, hour.AddHours(1)));
        command.CommandText = "DROP TRIGGER fail_qualification_write;";
        command.ExecuteNonQuery();

        history.Append(pending);
        history.Append(pending);
        Assert.Equal(109, (await history.ReadTopAsync(query)).Sum(row => row.BytesReceived));
        Assert.Equal(2, (await history.ReadCoverageAsync(hour, hour.AddHours(1))).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentPublicationsAreIdempotentAndBackupRestoresOnlyApplicationHistory(bool separateBackupInstance)
    {
        var file = Path.Combine(directory, "apps.db");
        var backup = Path.Combine(directory, "apps-backup.db");
        var legacy = Path.Combine(directory, "interface.db");
        var hour = ApplicationTrafficAggregation.Hour(DateTimeOffset.UtcNow);
        ApplicationTrafficStore.Add(hour, [new ApplicationTrafficRow("Legacy app", 200, 100)], legacy);
        var originalLegacy = File.ReadAllBytes(legacy);
        var history = new ApplicationTrafficHistory(file, legacy);
        var query = new AppTrafficQuery(hour, hour.AddHours(1), ApplicationId: Example.Id);
        var batch = new AppTrafficBatch(Guid.NewGuid(), 0, hour, hour.AddSeconds(4), Capability, [new(Example, hour, 2, 3)]);
        history.Append(batch);
        var writers = Enumerable.Range(0, 20).Select(sequence => Task.Run(() =>
        {
            history.Append(batch with { Sequence = sequence });
            history.Append(batch with { Sequence = sequence });
        })).ToArray();
        var snapshotSource = separateBackupInstance ? new ApplicationTrafficHistory(file, legacy) : history;
        var snapshot = Task.Run(() => snapshotSource.Backup(backup));
        await Task.WhenAll(writers.Append(snapshot));
        Assert.Equal(40, Assert.Single(await history.ReadTopAsync(query)).BytesReceived);
        Assert.True(ApplicationTrafficHistory.CheckIntegrity(backup).IsHealthy);
        var archived = Assert.Single(await new ApplicationTrafficHistory(backup, legacy).ReadTopAsync(query));
        Assert.InRange(archived.BytesReceived, 2, 40);
        Assert.Equal(0, archived.BytesReceived % 2);

        var restored = history.Restore(backup);
        Assert.NotNull(restored.PreviousDatabaseBackupPath);
        Assert.Equal(40, Assert.Single(await new ApplicationTrafficHistory(restored.PreviousDatabaseBackupPath, legacy).ReadTopAsync(query)).BytesReceived);
        Assert.Equal(archived, Assert.Single(await history.ReadTopAsync(query)));
        Assert.Equal(originalLegacy, File.ReadAllBytes(legacy));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
    }

    [Fact]
    public async Task RestoreRejectsInvalidSourceAndPreservesDamagedDestination()
    {
        var file = Path.Combine(directory, "apps.db");
        var wrong = Path.Combine(directory, "wrong.db");
        var snapshot = Path.Combine(directory, "snapshot.db");
        var history = new ApplicationTrafficHistory(file, Path.Combine(directory, "legacy.db"));
        var hour = ApplicationTrafficAggregation.Hour(DateTimeOffset.UtcNow);
        history.Append(new AppTrafficBatch(Guid.NewGuid(), 0, hour, hour.AddSeconds(1), Capability, [new(Example, hour, 1, 2)]));
        history.Backup(snapshot);
        File.WriteAllText(wrong, "corrupt");
        var original = File.ReadAllBytes(file);
        Assert.False(ApplicationTrafficHistory.CheckIntegrity(wrong).IsHealthy);
        Assert.Throws<InvalidDataException>(() => history.Restore(wrong));
        Assert.Equal(original, File.ReadAllBytes(file));

        File.WriteAllText(file, "damaged active OLAP");
        var recovered = history.Restore(snapshot);
        Assert.Equal("damaged active OLAP", File.ReadAllText(recovered.PreviousDatabaseBackupPath!));
        Assert.True(ApplicationTrafficHistory.CheckIntegrity(file).IsHealthy);
        Assert.Equal(1, Assert.Single(await history.ReadTopAsync(new AppTrafficQuery(hour, hour.AddHours(1)))).BytesReceived);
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
