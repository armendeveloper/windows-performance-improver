namespace PCOptimizer.Core.Models;

public enum RiskLevel
{
    Low,
    Medium,
    High,
}

/// <summary>One selectable finding produced by a scanner.</summary>
/// <param name="Id">Stable identifier inside its scanner.</param>
/// <param name="Category">Display category (e.g. "Cache", "Registry").</param>
/// <param name="Title">Short display name.</param>
/// <param name="Detail">Location / key path / explanation.</param>
/// <param name="SizeBytes">Reclaimable bytes, 0 when not applicable.</param>
/// <param name="Count">Number of underlying entries (files, values...).</param>
/// <param name="Risk">How risky applying this item is.</param>
/// <param name="Note">Optional warning shown to the user (e.g. "Close Chrome first").</param>
/// <param name="Payload">Scanner-specific data the matching cleaner needs.</param>
public sealed record ScanItem(
    string Id,
    string Category,
    string Title,
    string Detail,
    long SizeBytes,
    int Count,
    RiskLevel Risk,
    string? Note = null,
    object? Payload = null);

public sealed record ScanResult(string ScannerName, IReadOnlyList<ScanItem> Items, IReadOnlyList<string> Errors)
{
    public long TotalBytes => Items.Sum(i => i.SizeBytes);
}

public sealed class CleanReport
{
    public CleanReport(string category) => Category = category;

    public string Category { get; }
    public int ItemsApplied { get; set; }
    public int ItemsSkipped { get; set; }
    public long BytesFreed { get; set; }
    public List<string> Messages { get; } = new();

    public void Merge(CleanReport other)
    {
        ItemsApplied += other.ItemsApplied;
        ItemsSkipped += other.ItemsSkipped;
        BytesFreed += other.BytesFreed;
        Messages.AddRange(other.Messages);
    }
}

public sealed record ScanProgress(int Completed, int Total, string Label);
