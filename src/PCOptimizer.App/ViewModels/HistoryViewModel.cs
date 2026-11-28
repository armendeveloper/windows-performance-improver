using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PCOptimizer.App.Services;
using PCOptimizer.Core.History;
using PCOptimizer.Core.Safety;

namespace PCOptimizer.App.ViewModels;

public sealed record HistoryRow(string When, string Category, string Freed, int Changed, int Skipped, string Summary, string Backup);

public sealed record BackupRow(string Name, string Folder, int FileCount, string Description);

public sealed partial class HistoryViewModel : ObservableObject
{
    private readonly HistoryRecorder _history;
    private readonly RegistryChangeGuard _guard;
    private readonly IDialogService _dialogs;

    public HistoryViewModel(HistoryRecorder history, RegistryChangeGuard guard, IDialogService dialogs)
    {
        _history = history;
        _guard = guard;
        _dialogs = dialogs;
        _history.Changed += (_, _) => Refresh();
        Refresh();
    }

    public ObservableCollection<HistoryRow> Entries { get; } = new();
    public ObservableCollection<BackupRow> Backups { get; } = new();

    [ObservableProperty] private string _totalFreedText = string.Empty;
    [ObservableProperty] private string _lastReport = string.Empty;
    [ObservableProperty] private bool _isBusy;

    public string BackupRoot => _guard.BackupRoot;

    [RelayCommand]
    private void Refresh()
    {
        var entries = _history.Load();
        Entries.Clear();
        foreach (var e in entries.OrderByDescending(e => e.TimestampUtc))
        {
            Entries.Add(new HistoryRow(
                e.TimestampUtc.ToLocalTime().ToString("g"),
                e.Category,
                e.BytesFreed > 0 ? ByteFormatter.Format(e.BytesFreed) : "—",
                e.ItemsChanged,
                e.ItemsSkipped,
                e.Summary,
                e.BackupFolder ?? string.Empty));
        }
        TotalFreedText = $"Total freed so far: {ByteFormatter.Format(entries.Sum(e => e.BytesFreed))}";

        Backups.Clear();
        if (Directory.Exists(_guard.BackupRoot))
        {
            foreach (var dir in Directory.GetDirectories(_guard.BackupRoot).OrderByDescending(d => d))
            {
                var manifest = Path.Combine(dir, "manifest.txt");
                var description = File.Exists(manifest)
                    ? File.ReadLines(manifest).FirstOrDefault()?.Replace("Description: ", string.Empty) ?? string.Empty
                    : string.Empty;
                Backups.Add(new BackupRow(Path.GetFileName(dir), dir, Directory.GetFiles(dir, "*.reg").Length, description));
            }
        }
    }

    [RelayCommand]
    private async Task RestoreBackupAsync()
    {
        Directory.CreateDirectory(_guard.BackupRoot);
        var file = _dialogs.PickFile(_guard.BackupRoot, "Registry backup (*.reg)|*.reg");
        if (file is null)
            return;

        if (!_dialogs.Confirm("Restore registry backup",
                $"Import this backup into the registry?\n\n{file}\n\nThe keys it contains are restored to the state they were in when the backup was taken.",
                warning: true))
            return;

        IsBusy = true;
        try
        {
            var result = await _guard.RestoreAsync(file);
            if (result.Success)
            {
                LastReport = $"Restored {Path.GetFileName(file)}.";
                _dialogs.Info("Restore registry backup", "The backup was imported. Some changes take effect after you sign out or restart.");
            }
            else
            {
                LastReport = $"Restore failed: {result.StdErr.Trim()}";
                _dialogs.Error("Restore registry backup", $"reg.exe import failed (exit code {result.ExitCode}).\n\n{result.StdErr.Trim()}");
            }
        }
        catch (Exception ex)
        {
            _dialogs.Error("Restore registry backup", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }
}
