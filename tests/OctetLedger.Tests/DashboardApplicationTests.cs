namespace OctetLedger.Tests;

[Collection("Dashboard Chromium")]
public sealed class DashboardApplicationTests
{
    [Theory]
    [InlineData(320)]
    [InlineData(390)]
    [InlineData(768)]
    [InlineData(1024)]
    [InlineData(1440)]
    public Task ApplicationRankingAndDetailAreAccessibleAndEscapeMetadata(int width) =>
        DashboardBrowser.VerifyAsync(
            new
            {
                generatedAt = DateTimeOffset.UtcNow,
                today = "2026-12-31",
                rows = Array.Empty<object>(),
                calendar = Array.Empty<object>(),
                history = new { days = Array.Empty<object>(), gaps = Array.Empty<object>() },
                events = Array.Empty<object>()
            },
            """
            const byId = id => document.getElementById(id);
            const waitFor = async predicate => {
              for (let attempt = 0; attempt < 60; attempt++) {
                if (predicate()) return;
                await new Promise(resolve => setTimeout(resolve, 30));
              }
              throw new Error('Application response did not render.');
            };
            byId('app-nav').click();
            await waitFor(() => byId('app-rows').querySelector('button'));
            const list = byId('app-rows');
            const entry = list.querySelector('button');
            check(entry.textContent === '<b>Éditeur 日本</b>', 'Application text was not preserved.');
            check(!list.querySelector('b'), 'Application metadata was interpreted as markup.');
            check(document.documentElement.scrollWidth <= innerWidth, 'Page overflow at application viewport.');
            check(byId('app-capability').textContent.includes('TCP only'), 'Scope missing from the application view.');
            entry.focus();
            check(document.activeElement === entry, 'Application cannot receive keyboard focus.');
            entry.click();
            await waitFor(() => byId('app-hours').textContent.includes('2026-12-31 09:00'));
            check(document.activeElement === byId('app-history-title'), 'History focus was not moved to its heading.');
            byId('app-close').click();
            check(document.activeElement === entry, 'Closing did not restore focus.');
            byId('app-days').value = '7';
            byId('app-sort').value = 'received';
            byId('app-search').value = 'fixture-empty';
            byId('app-filters').requestSubmit();
            await waitFor(() => list.textContent.includes('No application volumes'));
            byId('app-search').value = 'fixture-error';
            byId('app-filters').requestSubmit();
            await waitFor(() => byId('app-load').textContent.includes('unavailable'));
            """,
            width,
            new
            {
                active = true,
                coverage = new { measuredIntervals = 1, reportedEventsLost = (long?)null },
                capability = new { platformMechanism = "linux-inet-diag", limitations = "TCP only" },
                latest = new { mechanism = "linux-inet-diag" },
                applications = new[]
                {
                    new
                    {
                        application = new { id = "editor", name = "<b>Éditeur 日本</b>", kind = "executable", executablePath = "/test/editor" },
                        bytesReceived = 1024,
                        bytesSent = 4096,
                        mechanism = "linux-inet-diag"
                    }
                },
                rates = Array.Empty<object>(),
                hours = new[]
                {
                    new { hourUtc = "2026-12-31T09:00:00Z", mechanism = "linux-inet-diag", bytesReceived = 1024, bytesSent = 4096 }
                },
                hasNext = false
            });
}
