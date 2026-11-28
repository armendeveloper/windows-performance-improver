using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PCOptimizer.App.Services;
using PCOptimizer.Core.History;
using PCOptimizer.Core.RegistryCleanup;
using PCOptimizer.Core.Safety;

namespace PCOptimizer.App.ViewModels;

public sealed partial class RegistryViewModel : ObservableObject
{
    private readonly RegistryCleaner _cleaner;
    private readonly RegistryChangeGuard _guard;
    private readonly HistoryRecorder _history;
    private readonly IDialogService _dialogs;

    public RegistryViewModel(RegistryCleaner cleaner, RegistryChangeGuard guard, HistoryRecorder history, IDialogService dialogs)
    {
        _cleaner = cleaner;
        _guard = guard;
        _history = history;
        _dialogs = dialogs;
    }

    public ObservableCollection<SelectableItem> Items { get; } = new();

    [ObservableProperty] private bool _hasScanned;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _selectionSummary = "Nothing selected";
    [ObservableProperty] private string _lastReport = string.Empty;

    public async Task ScanAsync(CancellationToken ct)
    {
        var result = await _cleaner.ScanAsync(ct);
        Items.Clear();
        foreach (var item in result.Items.OrderBy(i => i.Category).ThenBy(i => i.Title))
            Items.Add(new SelectableItem(item, OnSelectionChanged));
        HasScanned = true;
        if (result.Errors.Count > 0)
            LastReport = "Some keys could not be read: " + string.Join("; ", result.Errors);
        OnSelectionChanged();
    }

    [RelayCommand]
    private Task RescanAsync(CancellationToken ct) => RunBusy(() => ScanAsync(ct));

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var item in Items)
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
        if (!_dialogs.Confirm("Confirm registry cleanup",
                $"Fix {selected.Count} registry item(s)?\n\nEach affected key is exported to a .reg backup and a System Restore point is created first. " +
                "You can restore a backup from the History tab.", warning: true))
            return;

        await RunBusy(async () =>
        {
            LastReport = "Backing up keys and creating a restore point… (this can take a minute)";
            var guard = await _guard.PrepareAsync(RegistryCleaner.KeysToBackUp(selected), $"Registry cleanup ({selected.Count} items)", ct);
            if (!guard.BackupSucceeded)
            {
                LastReport = "Nothing was changed.";
                _dialogs.Error("Backup failed", $"The registry backup failed, so nothing was changed.\n\n{guard.BackupError}");
                return;
            }

            if (!guard.RestorePointCreated &&
                !_dialogs.Confirm("Restore point not created",
                    $"A System Restore point could not be created:\n{guard.RestorePointError}\n\n" +
                    $"The .reg backup was saved to:\n{guard.Token!.Folder}\n\nContinue with only the .reg backup?", warning: true))
            {
                LastReport = "Cancelled — nothing was changed. The .reg backup was kept.";
                return;
            }

            var report = await _cleaner.ApplyAsync(selected, guard.Token!, ct);
            _history.Record(new HistoryEntry(DateTime.UtcNow, "Registry cleanup", 0, report.ItemsApplied, report.ItemsSkipped, guard.Token!.Folder,
                $"{report.ItemsApplied} fixed{(guard.RestorePointCreated ? ", restore point created" : ", no restore point")}"));
            LastReport = $"Fixed {report.ItemsApplied}, skipped {report.ItemsSkipped}. Backup: {guard.Token.Folder}"
                         + (report.Messages.Count > 0 ? Environment.NewLine + string.Join(Environment.NewLine, report.Messages) : string.Empty);
            await ScanAsync(ct);
        });
    }

    private void OnSelectionChanged()
    {
        var count = Items.Count(i => i.IsSelected);
        SelectionSummary = count == 0 ? "Nothing selected" : $"{count} selected";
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
            _dialogs.Error("Registry", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }
}
