using OctetLedger.Core;

namespace OctetLedger.Tests;

public sealed class ApplicationTrafficTests
{
    [Fact]
    public void CaptureUsesEachEventsUtcHourWhenTheWindowCrossesMidnight()
    {
        var path = Path.Combine(Path.GetTempPath(), $"octetledger-apps-{Guid.NewGuid():N}.db");
        try
        {
            var midnight = new DateTimeOffset(2026, 11, 18, 0, 0, 0, TimeSpan.Zero);
            ApplicationTrafficStore.Add(
            [
                (midnight.AddSeconds(-1).ToOffset(TimeSpan.FromHours(2)), new ApplicationTrafficRow("browser.exe", 100, 0)),
                (midnight.AddMilliseconds(-100), new ApplicationTrafficRow("browser.exe", 0, 50)),
                (midnight, new ApplicationTrafficRow("browser.exe", 0, 75)),
                (midnight.AddSeconds(1), new ApplicationTrafficRow("browser.exe", 25, 0))
            ], path);

            Assert.Equal(new ApplicationTrafficRow("browser.exe", 125, 125),
                Assert.Single(ApplicationTrafficStore.ReadTop(midnight.AddHours(-1), 10, path)));
            Assert.Equal(new ApplicationTrafficRow("browser.exe", 25, 75),
                Assert.Single(ApplicationTrafficStore.ReadTop(midnight, 10, path)));
        }
        finally { File.Delete(path); }
    }
}
