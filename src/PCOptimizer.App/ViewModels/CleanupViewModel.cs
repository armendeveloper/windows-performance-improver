using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PCOptimizer.App.Services;
using PCOptimizer.Core.Cleanup;
using PCOptimizer.Core.History;
using PCOptimizer.Core.Models;

namespace PCOptimizer.App.ViewModels;

public sealed partial class CleanupViewModel : ObservableObject
{
    private readonly CacheCleaner _cache;
    private readonly RecycleBinCleaner _recycleBin;
    private readonly HistoryRecorder _history;
    private readonly IDialogService _dialogs;

    public CleanupViewModel(CacheCleaner cache, RecycleBinCleaner recycleBin, HistoryRecorder history, IDialogService dialogs)
    {
        _cache = cache;
        _recycleBin = recycleBin;
        _history = history;
        _dialogs = dialogs;
    }

    public ObservableCollection<SelectableItem> Items { get; } = new();

    [ObservableProperty] private bool _hasScanned;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private long _totalBytes;
    [ObservableProperty] private string _selectionSummary = "Nothing selected";
    [ObservableProperty] private string _lastReport = string.Empty;

    public async Task ScanAsync(CancellationToken ct)
    {
        var cache = await _cache.ScanAsync(ct);
        var bin = await _recycleBin.ScanAsync(ct);
        Items.Clear();
        foreach (var item in cache.Items.Concat(bin.Items).OrderByDescending(i => i.SizeBytes))
            Items.Add(new SelectableItem(item, OnSelectionChanged));
        TotalBytes = Items.Sum(i => i.SizeBytes);
        HasScanned = true;
        if (cache.Errors.Count > 0)
            LastReport = "Some locations could not be read: " + string.Join("; ", cache.Errors);
        OnSelectionChanged();
    }

    [RelayCommand]
    private Task RescanAsync(CancellationToken ct) => RunBusy(() => ScanAsync(ct));

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var item in Items.Where(i => i.Item.Risk == RiskLevel.Low))
            item.IsSelected = true;
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (var item in Items)
            item.IsSelected = false;
    }

    private bool CanApply() => !IsBusy && Items.Any(i => i.IsSelected);

    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task ApplyAsync(CancellationToken ct)
    {
        var selected = Items.Where(i => i.IsSelected).Select(i => i.Item).ToList();
        var bytes = selected.Sum(i => i.SizeBytes);
        var message = new StringBuilder()
            .AppendLine($"Clean {selected.Count} selected categor{(selected.Count == 1 ? "y" : "ies")} (about {ByteFormatter.Format(bytes)})?")
            .AppendLine()
            .AppendLine("Files that are in use are skipped. Only the listed cache folders are touched.");
        if (selected.Any(i => i.Id == RecycleBinCleaner.ItemId))
            message.AppendLine().AppendLine("Emptying the Recycle Bin is permanent and cannot be undone.");
        if (selected.Any(i => i.Id == "windows-update-cache"))
            message.AppendLine().AppendLine("The Windows Update service will be stopped briefly and restarted.");

        if (!_dialogs.Confirm("Confirm cleanup", message.ToString(), warning: true))
            return;

        await RunBusy(async () =>
        {
            var report = await _cache.ApplyAsync(selected, ct);
            report.Merge(await _recycleBin.ApplyAsync(selected, ct));

            var summary = $"Freed {ByteFormatter.Format(report.BytesFreed)} — {report.ItemsApplied} file(s) removed, {report.ItemsSkipped} skipped.";
            _history.Record(new HistoryEntry(DateTime.UtcNow, "Cache cleanup", report.BytesFreed, report.ItemsApplied, report.ItemsSkipped, null,
                string.Join(", ", selected.Select(s => s.Title))));
            LastReport = report.Messages.Count == 0 ? summary : summary + Environment.NewLine + string.Join(Environment.NewLine, report.Messages.Distinct());
            await ScanAsync(ct);
        });
    }

    private void OnSelectionChanged()
    {
        var selected = Items.Where(i => i.IsSelected).ToList();
        SelectionSummary = selected.Count == 0
            ? "Nothing selected"
            : $"{selected.Count} selected · {ByteFormatter.Format(selected.Sum(i => i.SizeBytes))}";
        ApplyCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsBusyChanged(bool value) => ApplyCommand.NotifyCanExecuteChanged();

    private async Task RunBusy(Func<Task> action)
    {
        IsBusy = true;
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            LastReport = "Cancelled.";
        }
        catch (Exception ex)
        {
            _dialogs.Error("Cleanup", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }
}
