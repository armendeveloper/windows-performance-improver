using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using PCOptimizer.Core.History;
using PCOptimizer.Core.Performance;

namespace PCOptimizer.App.ViewModels;

public sealed record DriveViewModel(string Name, string Label, double UsedPercent, string Text);

public sealed partial class DashboardViewModel : ObservableObject
{
    private readonly SystemMonitor _monitor;
    private readonly DispatcherTimer _timer;

    public DashboardViewModel(SystemMonitor monitor)
    {
        _monitor = monitor;
        OsName = SystemMonitor.OsName();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => Refresh();
    }

    public string OsName { get; }
    public ObservableCollection<DriveViewModel> Drives { get; } = new();

    [ObservableProperty] private double _cpuPercent;
    [ObservableProperty] private double _memoryPercent;
    [ObservableProperty] private string _memoryText = string.Empty;
    [ObservableProperty] private string _uptimeText = string.Empty;

    public void Start()
    {
        Refresh();
        _timer.Start();
    }

    public void Stop() => _timer.Stop();

    private void Refresh()
    {
        var s = _monitor.Snapshot();
        CpuPercent = Math.Round(s.CpuPercent);
        MemoryPercent = Math.Round(s.MemoryPercent);
        MemoryText = $"{ByteFormatter.Format(s.UsedMemoryBytes)} of {ByteFormatter.Format(s.TotalMemoryBytes)} in use";
        UptimeText = s.Uptime.TotalDays >= 1
            ? $"{(int)s.Uptime.TotalDays}d {s.Uptime.Hours}h {s.Uptime.Minutes}m"
            : $"{s.Uptime.Hours}h {s.Uptime.Minutes}m";

        // Update in place to avoid flicker.
        var drives = s.Drives.Select(d => new DriveViewModel(
            d.Name.TrimEnd('\\'),
            string.IsNullOrEmpty(d.Label) ? "Local Disk" : d.Label,
            Math.Round(d.UsedPercent),
            $"{ByteFormatter.Format(d.FreeBytes)} free of {ByteFormatter.Format(d.TotalBytes)}")).ToList();
        if (!drives.SequenceEqual(Drives))
        {
            Drives.Clear();
            foreach (var d in drives)
                Drives.Add(d);
        }
    }
}
