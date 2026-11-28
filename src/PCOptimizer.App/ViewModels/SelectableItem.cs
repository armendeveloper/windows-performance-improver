using CommunityToolkit.Mvvm.ComponentModel;
using PCOptimizer.Core.History;
using PCOptimizer.Core.Models;
using PCOptimizer.Core.RegistryCleanup;

namespace PCOptimizer.App.ViewModels;

/// <summary>A scan finding with a checkbox. Nothing is pre-selected.</summary>
public sealed partial class SelectableItem : ObservableObject
{
    private readonly Action _onSelectionChanged;

    public SelectableItem(ScanItem item, Action onSelectionChanged)
    {
        Item = item;
        _onSelectionChanged = onSelectionChanged;
    }

    public ScanItem Item { get; }

    [ObservableProperty]
    private bool _isSelected;

    partial void OnIsSelectedChanged(bool value) => _onSelectionChanged();

    public string Title => Item.Title;
    public string Category => Item.Category;
    public string Detail => Item.Detail;
    public string? Note => Item.Note;
    public string Risk => Item.Risk.ToString();
    public long SizeBytes => Item.SizeBytes;
    public string SizeText => Item.SizeBytes > 0 ? ByteFormatter.Format(Item.SizeBytes) : "—";
    public int Count => Item.Count;

    // Registry-specific columns.
    public string KeyPath => (Item.Payload as RegistryIssue)?.Key.ToString() ?? Item.Detail;
    public string ValueText => (Item.Payload as RegistryIssue) is { } issue
        ? issue.ValueName is null ? issue.Value : $"{issue.ValueName} = {issue.Value}"
        : string.Empty;
}
