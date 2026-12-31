"""Build and run an isolated external consumer of the exact staged Core package."""

import argparse
from pathlib import Path
import shutil
import subprocess
import tempfile
from xml.sax.saxutils import quoteattr


def run(package_directory):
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
            """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup><PackageReference Include="OctetLedger.Core" Version="0.16.0" /></ItemGroup>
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
    Console.WriteLine($"{typeof(ApplicationTrafficHistory).Assembly.GetName().Version}: external consumer works; {availability.PlatformMechanism}");
    return 0;
}
finally
{
    directory.Delete(recursive: true);
}
""", encoding="utf-8")
        subprocess.run(
            ["dotnet", "restore", "--configfile", "NuGet.Config", "--packages", str(project / "packages")],
            cwd=project, check=True, timeout=180,
        )
        subprocess.run(["dotnet", "run", "-c", "Release", "--no-restore"], cwd=project, check=True, timeout=180)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package_directory", type=Path)
    run(parser.parse_args().package_directory)
