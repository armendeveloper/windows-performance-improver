using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PCOptimizer.App.Services;
using PCOptimizer.Core.History;

namespace PCOptimizer.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly IDialogService _dialogs;

    public MainViewModel(
        DashboardViewModel dashboard,
        CleanupViewModel cleanup,
        PerformanceViewModel performance,
        RegistryViewModel registry,
        HistoryViewModel history,
        IDialogService dialogs)
    {
        Dashboard = dashboard;
        Cleanup = cleanup;
        Performance = performance;
        Registry = registry;
        History = history;
        _dialogs = dialogs;
    }

    public DashboardViewModel Dashboard { get; }
    public CleanupViewModel Cleanup { get; }
    public PerformanceViewModel Performance { get; }
    public RegistryViewModel Registry { get; }
    public HistoryViewModel History { get; }

    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private bool _hasScanned;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _status = "Ready. Scanning is read-only — nothing changes until you pick items and click Apply.";
    [ObservableProperty] private string _cacheSummary = "—";
    [ObservableProperty] private string _registrySummary = "—";
    [ObservableProperty] private string _startupSummary = "—";
    [ObservableProperty] private int _selectedTab;

    [RelayCommand]
    private void Navigate(string tabIndex)
    {
        if (int.TryParse(tabIndex, out var index))
            SelectedTab = index;
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task ScanAllAsync(CancellationToken ct)
    {
        if (Cleanup.IsBusy || Registry.IsBusy || Performance.IsBusy)
        {
            Status = "Another operation is still running. Wait for it to finish, then scan again.";
            return;
        }

        // Block Apply buttons while the lists are being replaced.
        Cleanup.IsBusy = Registry.IsBusy = Performance.IsBusy = true;
        IsScanning = true;
        Progress = 0;
        var steps = new (string Label, Func<CancellationToken, Task> Run)[]
        {
            ("Scanning cache folders…", Cleanup.ScanAsync),
            ("Scanning registry…", Registry.ScanAsync),
            ("Checking startup apps, power plan and processes…", Performance.ScanAsync),
        };

        try
        {
            for (var i = 0; i < steps.Length; i++)
            {
                Status = steps[i].Label;
                await steps[i].Run(ct);
                Progress = 100.0 * (i + 1) / steps.Length;
            }

            CacheSummary = $"{ByteFormatter.Format(Cleanup.TotalBytes)} reclaimable";
            RegistrySummary = $"{Registry.Items.Count} issue(s) found";
            StartupSummary = $"{Performance.EnabledStartupCount} of {Performance.StartupItems.Count} enabled";
            HasScanned = true;
            Status = $"Scan complete at {DateTime.Now:t}. Nothing was changed. Review the tabs and select what to fix.";
        }
        catch (OperationCanceledException)
        {
            Status = "Scan cancelled. Nothing was changed.";
        }
        catch (Exception ex)
        {
            Status = "Scan failed.";
            _dialogs.Error("Scan", ex.Message);
        }
        finally
        {
            IsScanning = false;
            Cleanup.IsBusy = Registry.IsBusy = Performance.IsBusy = false;
        }
    }
}
