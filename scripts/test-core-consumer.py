"""Build and run an isolated external consumer of the exact staged Core package."""

import argparse
from pathlib import Path
import shutil
import subprocess
import tempfile
from xml.sax.saxutils import quoteattr


def run(package_directory, version):
    with tempfile.TemporaryDirectory(prefix="octetledger-external-core-") as temporary:
        project = Path(temporary)
        shutil.copyfile(Path(__file__).resolve().parent.parent / "global.json", project / "global.json")
        (project / "NuGet.Config").write_text(
            f"""<configuration>
  <packageSources>
    <clear />
    <add key="staged" value={quoteattr(str(package_directory.resolve()))} />
    <add key="nuget" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="staged"><package pattern="OctetLedger.Core" /></packageSource>
    <packageSource key="nuget"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
""", encoding="utf-8")
        (project / "Consumer.csproj").write_text(
            f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup><PackageReference Include="OctetLedger.Core" Version="{version}" /></ItemGroup>
</Project>
""", encoding="utf-8")
        (project / "Program.cs").write_text(
            """using OctetLedger.Core;

var directory = Directory.CreateTempSubdirectory("ol-external-consumer-");
try
{
    var availability = ApplicationTrafficProviders.ForCurrentPlatform().GetAvailability();
    var database = Path.Combine(directory.FullName, "apps.db");
    var history = new ApplicationTrafficHistory(database, Path.Combine(directory.FullName, "legacy.db"));
    var hour = DateTimeOffset.UtcNow;
    var start = new DateTimeOffset(hour.Year, hour.Month, hour.Day, hour.Hour, 0, 0, TimeSpan.Zero);
    var query = new AppTrafficQuery(start, start.AddHours(1));
    if ((await history.ReadTopAsync(query)).Count != 0 || File.Exists(database)) return 1;
    var app = new TrafficApplication("external:app", "External application", TrafficApplicationKind.Executable);
    var fixture = new AppTrafficAvailability(AppTrafficCapabilityState.Available, AppTrafficScope.ProcessTcpUdpPayload,
        AppTrafficPrecision.Estimated, null, "external-fixture");
    var batch = new AppTrafficBatch(Guid.NewGuid(), 0, start, start.AddSeconds(5), fixture, [new(app, start, 12, 34)]);
    history.Append(batch);
    history.Append(batch);
    var rows = await history.ReadTopAsync(query);
    if (rows.Count != 1 || rows[0].BytesReceived != 12 || rows[0].BytesSent != 34) return 2;
    if (!ApplicationTrafficHistory.CheckIntegrity(database).IsHealthy) return 3;
    // ANALYTICS_CHECKS
    Console.WriteLine($"{typeof(ApplicationTrafficHistory).Assembly.GetName().Version}: external consumer works; {availability.PlatformMechanism}");
    return 0;
}
finally
{
    directory.Delete(recursive: true);
}
""".replace("    // ANALYTICS_CHECKS", """    using var ledger = TrafficStore.OpenAnalytics(Path.Combine(directory.FullName, "oldg.db"));
    var analytics = new TrafficAnalytics(ledger, history, archiveTimeZone: TimeZoneInfo.Utc);
    var scope = new AnalyticsScope(AnalyticsScopeKind.Application, app.Id,
        "external-fixture", AppTrafficScope.ProcessTcpUdpPayload);
    var day = DateOnly.FromDateTime(start.UtcDateTime);
    var period = new AnalyticsPeriod(start, start.AddHours(1), TimeZoneInfo.Utc);
    var stats = await analytics.ReadAsync(new(period, AnalyticsGranularity.Hour, scope));
    if (stats.Observed?.Total != 46 || stats.Coverage.Quality != AnalyticsQuality.Partial) return 4;
    var prior = period with { Start = start.AddHours(-1), End = start };
    var compare = await analytics.CompareAsync(period, prior, scope, period.End);
    if (compare.Reference.Observed is not null || compare.Total.RelativePercent is not null) return 5;
    var forecast = await TrafficForecast.EstimateAsync(analytics, period, scope, start.AddMinutes(30));
    if (forecast.EstimatedEndVolume is not null || forecast.UnavailableReason is null) return 6;
    var storage = new NetworkBudgetStore(Path.Combine(directory.FullName, "budgets.json"));
    var budget = new NetworkBudget(Guid.NewGuid(), "external", scope, AnalyticsDirection.Both, 20,
        BudgetUnit.Bytes, "UTC", new(BudgetCycleKind.Fixed, day, day.AddDays(1)), [50, 100]);
    storage.Create(budget);
    var statuses = await new NetworkBudgetService(analytics, storage).EvaluateAsync(period.End);
    if (statuses.Single().Exceeded != true) return 7;
    using var output = new MemoryStream();
    await AnalyticsReportWriter.WriteAsync(output, new(stats, compare, forecast, statuses), AnalyticsReportFormat.Json);
    if (output.Length == 0 || AnalyticsCalendar.FromDates(day, day.AddDays(1), TimeZoneInfo.Utc).Duration.TotalHours != 24) return 8;
    if ((await history.RankApplicationsAsync(query)).Items.Single().Observed.Total != 46) return 9;
""" if version == "0.17.0" else ""), encoding="utf-8")
        subprocess.run(
            ["dotnet", "restore", "--configfile", "NuGet.Config", "--packages", str(project / "packages")],
            cwd=project, check=True, timeout=180,
        )
        subprocess.run(["dotnet", "run", "-c", "Release", "--no-restore"], cwd=project, check=True, timeout=180)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package_directory", type=Path)
    parser.add_argument("--version", choices=("0.16.0", "0.17.0"), default="0.16.0")
    args = parser.parse_args()
    run(args.package_directory, args.version)
