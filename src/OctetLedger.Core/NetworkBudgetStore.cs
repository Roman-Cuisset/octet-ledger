using System.Text.Json;
using System.Text.Json.Serialization;

namespace OctetLedger.Core;

/// <summary>Versioned local budget configuration and bounded current-cycle alert state.</summary>
public sealed class NetworkBudgetStore
{
    private const int MaximumFileSize = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = true,
        MaxDepth = 16
    };
    private readonly string path;

    public NetworkBudgetStore(string? path = null) =>
        this.path = Path.GetFullPath(path ?? AppDataPaths.BudgetConfigurationPath);

    public IReadOnlyList<NetworkBudget> List() => ReadEntries().Select(item => item.Budget).ToArray();

    public IReadOnlyList<BudgetAlert> ListAlerts() => ReadEntries().Where(item => item.Budget.Enabled).SelectMany(item => item.Alerts).ToArray();

    public NetworkBudget Create(NetworkBudget budget) => Save(budget, create: true);

    public NetworkBudget Update(NetworkBudget budget) => Save(budget, create: false);

    public bool SetEnabled(Guid id, bool enabled) => Change(entries =>
    {
        var index = entries.FindIndex(item => item.Budget.Id == id);
        if (index < 0) return (false, false);
        var prior = entries[index];
        if (prior.Budget.Enabled == enabled) return (true, false);
        entries[index] = new(prior.Budget with { Enabled = enabled }, Guid.NewGuid(), null, null, []);
        return (true, true);
    });

    public bool Delete(Guid id) => Change(entries =>
    {
        var removed = entries.RemoveAll(item => item.Budget.Id == id) != 0;
        return (removed, removed);
    });

    /// <summary>Writes a consistent snapshot to a new destination under the caller's control.</summary>
    public void Backup(string destination)
    {
        var snapshot = new BudgetDocument(1, ReadEntries());
        WriteFile(Path.GetFullPath(destination), snapshot, overwrite: false);
    }

    internal List<BudgetEntry> ReadEntries()
    {
        FileStream file;
        try { file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }

        using (file)
        {
            if (file.Length > MaximumFileSize) throw new InvalidDataException("Budget configuration exceeds 2 MiB.");
            try
            {
                var document = JsonSerializer.Deserialize<BudgetDocument>(file, Json);
                if (document is not { Version: 1, Entries: not null } || document.Entries.Count > 100 ||
                    document.Entries.Select(item => item.Budget.Id).Distinct().Count() != document.Entries.Count)
                    throw new InvalidDataException("Invalid or unsupported budget configuration.");
                foreach (var entry in document.Entries)
                {
                    entry.Budget.Validate();
                    if (entry.Revision == Guid.Empty || entry.Alerts is null || entry.Alerts.Count > 22)
                        throw new InvalidDataException("Invalid budget alert state.");
                }
                return document.Entries;
            }
            catch (Exception error) when (error is JsonException or ArgumentException or NullReferenceException)
            { throw new InvalidDataException("Invalid budget configuration.", error); }
        }
    }

    internal IReadOnlyList<BudgetAlert> Record(BudgetEntry expected, DateTimeOffset cycle, DateTimeOffset at,
        List<(BudgetAlertKind Kind, int? Threshold)> signals)
    {
        if (expected.Cycle == cycle && expected.Alerts.Count == signals.Count &&
            expected.Alerts.All(alert => alert.Active && signals.Contains((alert.Kind, alert.ThresholdPercent))))
            return expected.Alerts;
        return Change<IReadOnlyList<BudgetAlert>>(entries =>
        {
            var index = entries.FindIndex(item => item.Budget.Id == expected.Budget.Id && item.Revision == expected.Revision);
            if (index < 0) return ([], false);
            var entry = entries[index];
            if (entry.Cycle > cycle || entry.CheckedAt > at) return (entry.Alerts, false);
            var events = entry.Cycle == cycle ? entry.Alerts.Select(alert =>
                alert with { Active = signals.Contains((alert.Kind, alert.ThresholdPercent)) }).ToList() : [];
            foreach (var signal in signals)
                if (!events.Any(alert => alert.Kind == signal.Kind && alert.ThresholdPercent == signal.Threshold))
                    events.Add(new(entry.Budget.Id, cycle, signal.Kind, signal.Threshold, at, true));
            if (entry.Cycle == cycle && events.SequenceEqual(entry.Alerts)) return (entry.Alerts, false);
            entries[index] = entry with { Cycle = cycle, CheckedAt = at, Alerts = events };
            return (events, true);
        });
    }

    private NetworkBudget Save(NetworkBudget budget, bool create)
    {
        ArgumentNullException.ThrowIfNull(budget);
        budget.Validate();
        var normalized = budget with { Name = budget.Name.Trim(), ThresholdPercents = budget.ThresholdPercents.Order().ToArray() };
        return Change(entries =>
        {
            var index = entries.FindIndex(item => item.Budget.Id == normalized.Id);
            var replacement = new BudgetEntry(normalized, Guid.NewGuid(), null, null, []);
            if (create)
            {
                if (index >= 0) throw new InvalidOperationException("A budget with this ID already exists.");
                if (entries.Count >= 100) throw new InvalidOperationException("At most 100 budgets can be configured.");
                entries.Add(replacement);
            }
            else
            {
                if (index < 0) throw new KeyNotFoundException("Budget not found.");
                var previous = entries[index];
                if (previous.Budget with { ThresholdPercents = normalized.ThresholdPercents } == normalized &&
                    previous.Budget.ThresholdPercents.SequenceEqual(normalized.ThresholdPercents))
                    return (normalized, false);
                if (previous.Budget with { Name = normalized.Name, ThresholdPercents = normalized.ThresholdPercents } == normalized &&
                    previous.Budget.ThresholdPercents.SequenceEqual(normalized.ThresholdPercents))
                    replacement = previous with { Budget = normalized };
                entries[index] = replacement;
            }
            return (normalized, true);
        });
    }

    private TResult Change<TResult>(Func<List<BudgetEntry>, (TResult Result, bool Changed)> update)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        using var gate = OctetLedgerSettings.AcquireUnixFileLock(path + ".lock", TimeSpan.FromSeconds(5));
        var entries = ReadEntries();
        var (result, changed) = update(entries);
        if (changed) WriteFile(path, new BudgetDocument(1, entries), overwrite: true);
        return result;
    }

    private static void WriteFile(string destination, BudgetDocument document, bool overwrite)
    {
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.CreateNew, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                JsonSerializer.Serialize(stream, document, Json);
                if (stream.Length > MaximumFileSize) throw new InvalidDataException("Budget configuration exceeds 2 MiB.");
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, destination, overwrite);
        }
        finally { File.Delete(temporary); }
    }

    private sealed record BudgetDocument(int Version, List<BudgetEntry> Entries);
}

internal sealed record BudgetEntry(NetworkBudget Budget, Guid Revision,
    DateTimeOffset? Cycle, DateTimeOffset? CheckedAt, List<BudgetAlert> Alerts);
