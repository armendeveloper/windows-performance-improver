using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PCOptimizer.App.Services;
using PCOptimizer.Core.History;
using PCOptimizer.Core.Performance;
using PCOptimizer.Core.Safety;

namespace PCOptimizer.App.ViewModels;

public sealed partial class StartupItemViewModel : ObservableObject
{
    private readonly Action _changed;

    public StartupItemViewModel(StartupEntry entry, Action changed)
    {
        Entry = entry;
        _changed = changed;
        _isEnabled = entry.Enabled;
    }

    public StartupEntry Entry { get; }
    public string Name => Entry.Name;
    public string Command => Entry.Command;
    public string Location => Entry.Location;
    public bool IsChanged => IsEnabled != Entry.Enabled;
    public string Status => IsChanged ? (IsEnabled ? "will be enabled" : "will be disabled") : (Entry.Enabled ? "Enabled" : "Disabled");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged), nameof(Status))]
    private bool _isEnabled;

    partial void OnIsEnabledChanged(bool value) => _changed();
}

public sealed partial class PerformanceViewModel : ObservableObject
{
    private readonly StartupManager _startup;
    private readonly RegistryChangeGuard _guard;
    private readonly PowerPlanService _power;
    private readonly ProcessMonitor _processes;
    private readonly HistoryRecorder _history;
    private readonly IDialogService _dialogs;

    public PerformanceViewModel(StartupManager startup, RegistryChangeGuard guard, PowerPlanService power, ProcessMonitor processes,
        HistoryRecorder history, IDialogService dialogs)
    {
        _startup = startup;
        _guard = guard;
        _power = power;
        _processes = processes;
        _history = history;
        _dialogs = dialogs;
    }

    public ObservableCollection<StartupItemViewModel> StartupItems { get; } = new();
    public ObservableCollection<ProcessUsage> TopByMemory { get; } = new();
    public ObservableCollection<ProcessUsage> TopByCpu { get; } = new();

    [ObservableProperty] private bool _hasScanned;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _startupSummary = string.Empty;
    [ObservableProperty] private string _lastReport = string.Empty;
    [ObservableProperty] private string _activePlanName = "Unknown";
    [ObservableProperty] private bool _highPerformanceAvailable;
    [ObservableProperty] private bool _isBalancedActive;
    [ObservableProperty] private bool _isHighPerformanceActive;

    public int EnabledStartupCount => StartupItems.Count(i => i.Entry.Enabled);

    public async Task ScanAsync(CancellationToken ct)
    {
        await LoadStartupAsync(ct);
        await LoadPowerPlansAsync(ct);
        await LoadProcessesAsync(ct);
        HasScanned = true;
    }

    private async Task LoadStartupAsync(CancellationToken ct)
    {
        var entries = await _startup.ScanAsync(ct);
        StartupItems.Clear();
        foreach (var entry in entries)
            StartupItems.Add(new StartupItemViewModel(entry, OnStartupChanged));
        OnPropertyChanged(nameof(EnabledStartupCount));
        OnStartupChanged();
    }

    private async Task LoadPowerPlansAsync(CancellationToken ct)
    {
        var plans = await _power.GetPlansAsync(ct);
        var active = plans.FirstOrDefault(p => p.IsActive);
        ActivePlanName = active?.Name ?? "Unknown";
        HighPerformanceAvailable = plans.Any(p => p.Id == PowerPlanService.HighPerformance);
        IsBalancedActive = active?.Id == PowerPlanService.Balanced;
        IsHighPerformanceActive = active?.Id == PowerPlanService.HighPerformance;
        SetBalancedCommand.NotifyCanExecuteChanged();
        SetHighPerformanceCommand.NotifyCanExecuteChanged();
    }

    private async Task LoadProcessesAsync(CancellationToken ct)
    {
        var (byMemory, byCpu) = await _processes.GetTopAsync(10, TimeSpan.FromSeconds(1), ct);
        TopByMemory.Clear();
        foreach (var p in byMemory)
            TopByMemory.Add(p);
        TopByCpu.Clear();
        foreach (var p in byCpu)
            TopByCpu.Add(p);
    }

    [RelayCommand]
    private Task RescanAsync(CancellationToken ct) => RunBusy(() => ScanAsync(ct));

    [RelayCommand]
    private Task RefreshProcessesAsync(CancellationToken ct) => RunBusy(() => LoadProcessesAsync(ct));

    private bool CanApplyStartup() => !IsBusy && StartupItems.Any(i => i.IsChanged);

    [RelayCommand(CanExecute = nameof(CanApplyStartup))]
    private async Task ApplyStartupChangesAsync(CancellationToken ct)
    {
        var changes = StartupItems.Where(i => i.IsChanged).Select(i => new StartupChange(i.Entry, i.IsEnabled)).ToList();
        var list = string.Join("\n", changes.Take(15).Select(c => $"  • {(c.Enable ? "Enable" : "Disable")} {c.Entry.Name}"));
        if (!_dialogs.Confirm("Confirm startup changes",
                $"Apply {changes.Count} startup change(s)?\n\n{list}\n\nThe same switch as Task Manager is used; entries are not deleted. " +
                "The StartupApproved keys are backed up and a restore point is created first."))
            return;

        await RunBusy(async () =>
        {
            LastReport = "Backing up and creating a restore point…";
            var guard = await _guard.PrepareAsync(StartupManager.KeysToBackUp(changes), $"Startup changes ({changes.Count})", ct);
            if (!guard.BackupSucceeded)
            {
                LastReport = "Nothing was changed.";
                _dialogs.Error("Backup failed", $"The registry backup failed, so nothing was changed.\n\n{guard.BackupError}");
                return;
            }

            if (!guard.RestorePointCreated &&
                !_dialogs.Confirm("Restore point not created",
                    $"A System Restore point could not be created:\n{guard.RestorePointError}\n\nThe .reg backup was saved to:\n{guard.Token!.Folder}\n\nContinue?",
                    warning: true))
            {
                LastReport = "Cancelled — nothing was changed.";
                return;
            }

            var report = await _startup.ApplyAsync(changes, guard.Token!, ct);
            _history.Record(new HistoryEntry(DateTime.UtcNow, "Startup apps", 0, report.ItemsApplied, report.ItemsSkipped, guard.Token!.Folder,
                string.Join(", ", changes.Select(c => $"{(c.Enable ? "+" : "-")}{c.Entry.Name}"))));
            LastReport = $"Applied {report.ItemsApplied} change(s). Takes effect at next sign-in."
                         + (report.Messages.Count > 0 ? Environment.NewLine + string.Join(Environment.NewLine, report.Messages) : string.Empty);
            await LoadStartupAsync(ct);
        });
    }

    [RelayCommand]
    private void RevertStartupChanges()
    {
        foreach (var item in StartupItems)
            item.IsEnabled = item.Entry.Enabled;
    }

    private bool CanSetBalanced() => !IsBusy && !IsBalancedActive;
    private bool CanSetHighPerformance() => !IsBusy && HighPerformanceAvailable && !IsHighPerformanceActive;

    [RelayCommand(CanExecute = nameof(CanSetBalanced))]
    private Task SetBalancedAsync(CancellationToken ct) => SetPlanAsync(PowerPlanService.Balanced, "Balanced", ct);

    [RelayCommand(CanExecute = nameof(CanSetHighPerformance))]
    private Task SetHighPerformanceAsync(CancellationToken ct) => SetPlanAsync(PowerPlanService.HighPerformance, "High performance", ct);

    private Task SetPlanAsync(Guid plan, string name, CancellationToken ct) => RunBusy(async () =>
    {
        var error = await _power.SetActiveAsync(plan, ct);
        if (error is null)
        {
            _history.Record(new HistoryEntry(DateTime.UtcNow, "Power plan", 0, 1, 0, null, $"Switched to {name}"));
            LastReport = $"Power plan switched to {name}.";
        }
        else
        {
            _dialogs.Error("Power plan", $"Could not switch to {name}: {error}");
        }
        await LoadPowerPlansAsync(ct);
    });

    private void OnStartupChanged()
    {
        var changed = StartupItems.Count(i => i.IsChanged);
        StartupSummary = $"{StartupItems.Count} startup apps, {EnabledStartupCount} enabled" + (changed > 0 ? $" · {changed} pending change(s)" : string.Empty);
        ApplyStartupChangesCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsBusyChanged(bool value)
    {
        ApplyStartupChangesCommand.NotifyCanExecuteChanged();
        SetBalancedCommand.NotifyCanExecuteChanged();
        SetHighPerformanceCommand.NotifyCanExecuteChanged();
    }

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
            _dialogs.Error("Performance", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }
}
