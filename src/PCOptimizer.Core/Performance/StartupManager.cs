using PCOptimizer.Core.Abstractions;
using PCOptimizer.Core.Models;
using PCOptimizer.Core.Safety;

namespace PCOptimizer.Core.Performance;

public enum StartupSource
{
    CurrentUserRun,
    LocalMachineRun,
    LocalMachineRun32,
    UserStartupFolder,
    CommonStartupFolder,
}

/// <summary>A startup entry. <see cref="ApprovedKey"/>/<see cref="ApprovedValueName"/> point at the StartupApproved value Task Manager uses.</summary>
public sealed record StartupEntry(
    string Name,
    string Command,
    StartupSource Source,
    string Location,
    bool Enabled,
    RegistryKeyRef ApprovedKey,
    string ApprovedValueName);

public sealed record StartupChange(StartupEntry Entry, bool Enable);

/// <summary>
/// Lists startup apps and enables/disables them via the Explorer\StartupApproved keys (the Task Manager mechanism).
/// The Run entries and shortcuts themselves are never deleted or modified.
/// </summary>
public sealed class StartupManager
{
    public const string Category = "Startup";
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunPath32 = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedBase = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";

    private readonly IRegistry _registry;
    private readonly IFileSystem _fileSystem;
    private readonly KnownFolders _folders;
    private readonly IClock _clock;
    private readonly IActionLog _log;

    public StartupManager(IRegistry registry, IFileSystem fileSystem, KnownFolders folders, IClock clock, IActionLog log)
    {
        _registry = registry;
        _fileSystem = fileSystem;
        _folders = folders;
        _clock = clock;
        _log = log;
    }

    public Task<IReadOnlyList<StartupEntry>> ScanAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<StartupEntry>>(() =>
        {
            var entries = new List<StartupEntry>();
            AddRunEntries(entries, RegHive.CurrentUser, RunPath, StartupSource.CurrentUserRun, "Run");
            AddRunEntries(entries, RegHive.LocalMachine, RunPath, StartupSource.LocalMachineRun, "Run");
            AddRunEntries(entries, RegHive.LocalMachine, RunPath32, StartupSource.LocalMachineRun32, "Run32");
            AddFolderEntries(entries, _folders.UserStartup, RegHive.CurrentUser, StartupSource.UserStartupFolder);
            AddFolderEntries(entries, _folders.CommonStartup, RegHive.LocalMachine, StartupSource.CommonStartupFolder);
            return entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }, cancellationToken);

    private void AddRunEntries(List<StartupEntry> entries, RegHive hive, string runPath, StartupSource source, string approvedSubKey)
    {
        var approved = new RegistryKeyRef(hive, $@"{ApprovedBase}\{approvedSubKey}");
        foreach (var name in _registry.GetValueNames(hive, runPath))
        {
            if (string.IsNullOrEmpty(name))
                continue; // the (Default) value is not a startup entry
            var command = _registry.GetValue(hive, runPath, name)?.ToString() ?? string.Empty;
            entries.Add(new StartupEntry(name, command, source, $@"{(hive == RegHive.CurrentUser ? "HKCU" : "HKLM")}\{runPath}",
                IsEnabled(approved, name), approved, name));
        }
    }

    private void AddFolderEntries(List<StartupEntry> entries, string folder, RegHive hive, StartupSource source)
    {
        if (string.IsNullOrEmpty(folder) || !_fileSystem.DirectoryExists(folder))
            return;
        var approved = new RegistryKeyRef(hive, $@"{ApprovedBase}\StartupFolder");
        foreach (var file in _fileSystem.EnumerateFiles(folder, "*", recursive: false))
        {
            var fileName = Path.GetFileName(file.FullPath);
            if (fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                continue;
            entries.Add(new StartupEntry(Path.GetFileNameWithoutExtension(fileName), file.FullPath, source, folder,
                IsEnabled(approved, fileName), approved, fileName));
        }
    }

    private bool IsEnabled(RegistryKeyRef approved, string valueName)
    {
        // Missing value = enabled. First byte even (0x02, 0x06) = enabled, odd (0x03, 0x07...) = disabled.
        return _registry.GetValue(approved.Hive, approved.Path, valueName) is not byte[] { Length: > 0 } data || (data[0] & 1) == 0;
    }

    public static IEnumerable<RegistryKeyRef> KeysToBackUp(IEnumerable<StartupChange> changes) =>
        changes.Select(c => c.Entry.ApprovedKey).Distinct();

    public Task<CleanReport> ApplyAsync(IReadOnlyList<StartupChange> changes, BackupToken backup, CancellationToken cancellationToken = default)
    {
        var report = new CleanReport(Category);
        foreach (var change in changes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = change.Entry;
            if (!backup.Covers(entry.ApprovedKey))
            {
                report.ItemsSkipped++;
                report.Messages.Add($"{entry.Name}: skipped, its key was not backed up.");
                _log.Write(LogKind.Skipped, Category, $"{entry.Name}: no backup for {entry.ApprovedKey}");
                continue;
            }

            try
            {
                _registry.SetBinaryValue(entry.ApprovedKey.Hive, entry.ApprovedKey.Path, entry.ApprovedValueName, Encode(change.Enable, _clock.UtcNow));
                report.ItemsApplied++;
                _log.Write(LogKind.Applied, Category, $"{(change.Enable ? "enabled" : "disabled")} {entry.Name} ({entry.ApprovedKey}\\{entry.ApprovedValueName})");
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                report.ItemsSkipped++;
                report.Messages.Add($"{entry.Name}: {ex.Message}");
                _log.Write(LogKind.Skipped, Category, $"{entry.Name}: {ex.Message}");
            }
        }
        _log.Flush();
        return Task.FromResult(report);
    }

    /// <summary>12-byte StartupApproved value: 02 + zeros when enabled; 03 00 00 00 + FILETIME when disabled.</summary>
    public static byte[] Encode(bool enabled, DateTime utcNow)
    {
        var data = new byte[12];
        if (enabled)
        {
            data[0] = 0x02;
        }
        else
        {
            data[0] = 0x03;
            BitConverter.GetBytes(utcNow.ToFileTimeUtc()).CopyTo(data, 4);
        }
        return data;
    }
}
