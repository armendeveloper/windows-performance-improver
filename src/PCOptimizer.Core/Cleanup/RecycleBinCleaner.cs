using PCOptimizer.Core.Abstractions;
using PCOptimizer.Core.Models;
using PCOptimizer.Core.Scanning;

namespace PCOptimizer.Core.Cleanup;

/// <summary>Empties the Recycle Bin through the shell API (SHEmptyRecycleBin), not via file deletion.</summary>
public sealed class RecycleBinCleaner : IScanner, ICleaner
{
    public const string ItemId = "recycle-bin";
    private readonly IRecycleBin _recycleBin;
    private readonly IActionLog _log;

    public RecycleBinCleaner(IRecycleBin recycleBin, IActionLog log)
    {
        _recycleBin = recycleBin;
        _log = log;
    }

    public string Name => "Recycle Bin";

    public Task<ScanResult> ScanAsync(CancellationToken cancellationToken = default)
    {
        var (size, count) = _recycleBin.Query();
        var item = new ScanItem(ItemId, CacheCleaner.Category, "Recycle Bin", "Deleted files on all drives (permanently removed)",
            size, (int)Math.Min(count, int.MaxValue), RiskLevel.Medium, "Files in the Recycle Bin cannot be recovered afterwards.");
        return Task.FromResult(new ScanResult(Name, new[] { item }, Array.Empty<string>()));
    }

    public Task<CleanReport> ApplyAsync(IReadOnlyList<ScanItem> selectedItems, CancellationToken cancellationToken = default)
    {
        var report = new CleanReport(CacheCleaner.Category);
        if (!selectedItems.Any(i => i.Id == ItemId))
            return Task.FromResult(report);

        var (size, count) = _recycleBin.Query();
        if (count == 0)
            return Task.FromResult(report);

        var error = _recycleBin.Empty();
        if (error is null)
        {
            report.ItemsApplied += (int)Math.Min(count, int.MaxValue);
            report.BytesFreed += size;
            _log.Write(LogKind.Applied, CacheCleaner.Category, $"emptied Recycle Bin ({count} items, {size} bytes)");
        }
        else
        {
            report.ItemsSkipped += (int)Math.Min(count, int.MaxValue);
            report.Messages.Add($"Recycle Bin could not be emptied: {error}");
            _log.Write(LogKind.Error, CacheCleaner.Category, $"Recycle Bin empty failed: {error}");
        }
        _log.Flush();
        return Task.FromResult(report);
    }
}
