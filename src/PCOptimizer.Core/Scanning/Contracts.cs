using PCOptimizer.Core.Models;

namespace PCOptimizer.Core.Scanning;

/// <summary>Read-only scanner. Implementations must never modify the system.</summary>
public interface IScanner
{
    string Name { get; }
    Task<ScanResult> ScanAsync(CancellationToken cancellationToken = default);
}

/// <summary>Applies a set of user-selected items previously returned by the paired scanner.</summary>
public interface ICleaner
{
    Task<CleanReport> ApplyAsync(IReadOnlyList<ScanItem> selectedItems, CancellationToken cancellationToken = default);
}
