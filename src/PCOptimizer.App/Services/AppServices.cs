using System.IO;
using System.Windows;
using Microsoft.Win32;
using PCOptimizer.Core.History;

namespace PCOptimizer.App.Services;

public interface IDialogService
{
    bool Confirm(string title, string message, bool warning = false);
    void Info(string title, string message);
    void Error(string title, string message);
    string? PickFile(string initialDirectory, string filter);
}

public sealed class DialogService : IDialogService
{
    private static Window? Owner => Application.Current?.MainWindow;

    public bool Confirm(string title, string message, bool warning = false) =>
        Show(message, title, MessageBoxButton.YesNo, warning ? MessageBoxImage.Warning : MessageBoxImage.Question) == MessageBoxResult.Yes;

    public void Info(string title, string message) => Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);

    public void Error(string title, string message) => Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error);

    public string? PickFile(string initialDirectory, string filter)
    {
        var dialog = new OpenFileDialog
        {
            InitialDirectory = initialDirectory,
            Filter = filter,
            CheckFileExists = true,
            Multiselect = false,
        };
        return dialog.ShowDialog(Owner) == true ? dialog.FileName : null;
    }

    private static MessageBoxResult Show(string message, string title, MessageBoxButton buttons, MessageBoxImage image) =>
        Owner is { } owner
            ? MessageBox.Show(owner, message, title, buttons, image, MessageBoxResult.No)
            : MessageBox.Show(message, title, buttons, image, MessageBoxResult.No);
}

/// <summary>Wraps the history store and notifies the History tab when something was applied.</summary>
public sealed class HistoryRecorder
{
    private readonly HistoryStore _store;

    public HistoryRecorder(HistoryStore store) => _store = store;

    public event EventHandler? Changed;

    public IReadOnlyList<HistoryEntry> Load() => _store.Load();

    public void Record(HistoryEntry entry)
    {
        try
        {
            _store.Add(entry);
        }
        catch (IOException)
        {
            // History is informational; the action log already has the details.
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
