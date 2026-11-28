using System.Text.Json;

namespace PCOptimizer.Core.History;

public sealed record HistoryEntry(
    DateTime TimestampUtc,
    string Category,
    long BytesFreed,
    int ItemsChanged,
    int ItemsSkipped,
    string? BackupFolder,
    string Summary);

/// <summary>Append-only JSON history of applied cleanups.</summary>
public sealed class HistoryStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly string _file;
    private readonly object _gate = new();

    public HistoryStore(string file) => _file = file;

    public IReadOnlyList<HistoryEntry> Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_file))
                return Array.Empty<HistoryEntry>();
            try
            {
                return JsonSerializer.Deserialize<List<HistoryEntry>>(File.ReadAllText(_file), Options) ?? new List<HistoryEntry>();
            }
            catch (JsonException)
            {
                // Corrupt file: keep it for inspection, start fresh.
                File.Move(_file, _file + ".corrupt-" + DateTime.UtcNow.Ticks, overwrite: true);
                return Array.Empty<HistoryEntry>();
            }
        }
    }

    public void Add(HistoryEntry entry)
    {
        lock (_gate)
        {
            var entries = Load().ToList();
            entries.Add(entry);
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var temp = _file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entries, Options));
            File.Move(temp, _file, overwrite: true);
        }
    }
}

public static class ByteFormatter
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB" };

    public static string Format(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes} B";
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        var format = value >= 100 ? "0" : "0.#";
        return $"{value.ToString(format, System.Globalization.CultureInfo.InvariantCulture)} {Units[unit]}";
    }
}
