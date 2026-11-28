using PCOptimizer.Core.Abstractions;
using PCOptimizer.Core.Models;
using PCOptimizer.Core.Safety;
using PCOptimizer.Core.Scanning;

namespace PCOptimizer.Core.RegistryCleanup;

public enum RegistryIssueKind
{
    OrphanedUninstallEntry,
    BrokenRunEntry,
    RecentItemsList,
}

/// <param name="Key">Key that is changed (deleted for uninstall entries, edited otherwise). Also the key that is backed up.</param>
/// <param name="ValueName">Value deleted for broken Run entries; null otherwise.</param>
public sealed record RegistryIssue(RegistryIssueKind Kind, RegistryKeyRef Key, string? ValueName, string Value, string Reason);

/// <summary>
/// Conservative registry scanner. Only flags entries whose targets are definitely gone on a present drive.
/// MSI-managed entries, system components, rundll32/msiexec commands and unresolvable commands are never flagged.
/// Driver, COM/ActiveX and file-association keys are never scanned.
/// </summary>
public sealed class RegistryCleaner : IScanner
{
    public const string Category = "Registry";
    private const string Uninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Uninstall32 = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Run32 = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string Explorer = @"Software\Microsoft\Windows\CurrentVersion\Explorer";

    private static readonly HashSet<string> UnjudgeableHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "msiexec.exe", "msiexec", "rundll32.exe", "rundll32", "cmd.exe", "cmd", "powershell.exe", "powershell", "wscript.exe", "cscript.exe",
    };

    private readonly IRegistry _registry;
    private readonly IFileSystem _fileSystem;
    private readonly KnownFolders _folders;
    private readonly IActionLog _log;
    private readonly Func<string, string> _expand;

    public RegistryCleaner(IRegistry registry, IFileSystem fileSystem, KnownFolders folders, IActionLog log, Func<string, string>? expandEnvironment = null)
    {
        _registry = registry;
        _fileSystem = fileSystem;
        _folders = folders;
        _log = log;
        _expand = expandEnvironment ?? Environment.ExpandEnvironmentVariables;
    }

    public string Name => "Registry";

    public Task<ScanResult> ScanAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var issues = new List<RegistryIssue>();
            var errors = new List<string>();
            void Try(Action action, string what)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    action();
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
                {
                    errors.Add($"{what}: {ex.Message}");
                }
            }

            Try(() => ScanUninstall(RegHive.LocalMachine, Uninstall, issues), "HKLM uninstall entries");
            Try(() => ScanUninstall(RegHive.LocalMachine, Uninstall32, issues), "HKLM 32-bit uninstall entries");
            Try(() => ScanUninstall(RegHive.CurrentUser, Uninstall, issues), "HKCU uninstall entries");
            Try(() => ScanRun(RegHive.CurrentUser, Run, issues), "HKCU Run");
            Try(() => ScanRun(RegHive.LocalMachine, Run, issues), "HKLM Run");
            Try(() => ScanRun(RegHive.LocalMachine, Run32, issues), "HKLM 32-bit Run");
            Try(() => ScanMru($@"{Explorer}\RecentDocs", "Recent documents", issues), "RecentDocs");
            Try(() => ScanMru($@"{Explorer}\RunMRU", "Run dialog history", issues), "RunMRU");
            Try(() => ScanMru($@"{Explorer}\TypedPaths", "Explorer address bar history", issues), "TypedPaths");

            var items = issues.Select(ToScanItem).ToList();
            return new ScanResult(Name, items, errors);
        }, cancellationToken);

    private static ScanItem ToScanItem(RegistryIssue issue)
    {
        var (category, title) = issue.Kind switch
        {
            RegistryIssueKind.OrphanedUninstallEntry => ("Orphaned uninstall entry", issue.Value),
            RegistryIssueKind.BrokenRunEntry => ("Broken startup entry", issue.ValueName ?? issue.Value),
            _ => ("Privacy: recent items", issue.Value),
        };
        var detail = issue.ValueName is null ? issue.Key.ToString() : $"{issue.Key}\\{issue.ValueName}";
        var id = $"{issue.Kind}|{detail}";
        var count = issue.Kind == RegistryIssueKind.RecentItemsList && int.TryParse(issue.Reason.Split(' ')[0], out var n) ? n : 1;
        return new ScanItem(id, category, title, detail, 0, count, RiskLevel.Low, issue.Reason, issue);
    }

    private void ScanUninstall(RegHive hive, string root, List<RegistryIssue> issues)
    {
        foreach (var sub in _registry.GetSubKeyNames(hive, root))
        {
            var path = $@"{root}\{sub}";
            var displayName = _registry.GetValue(hive, path, "DisplayName") as string;
            if (string.IsNullOrWhiteSpace(displayName))
                continue; // not shown in Apps & Features; leave alone
            if (IsDwordOne(hive, path, "SystemComponent") || IsDwordOne(hive, path, "WindowsInstaller"))
                continue;

            var uninstall = _registry.GetValue(hive, path, "UninstallString") as string;
            var exe = CommandLineParser.ExtractExecutable(uninstall, _expand);
            if (exe is null || UnjudgeableHosts.Contains(Path.GetFileName(exe)) || !Path.IsPathFullyQualified(exe))
                continue;
            if (!DrivePresent(exe) || _fileSystem.FileExists(exe))
                continue;

            var installLocation = (_registry.GetValue(hive, path, "InstallLocation") as string)?.Trim().Trim('"');
            if (!string.IsNullOrEmpty(installLocation))
            {
                installLocation = _expand(installLocation);
                if (!Path.IsPathFullyQualified(installLocation) || !DrivePresent(installLocation) || _fileSystem.DirectoryExists(installLocation))
                    continue;
            }

            var reason = string.IsNullOrEmpty(installLocation)
                ? $"Uninstaller not found: {exe}"
                : $"Uninstaller not found: {exe}; install folder missing: {installLocation}";
            issues.Add(new RegistryIssue(RegistryIssueKind.OrphanedUninstallEntry, new RegistryKeyRef(hive, path), null, displayName, reason));
        }
    }

    private void ScanRun(RegHive hive, string path, List<RegistryIssue> issues)
    {
        foreach (var name in _registry.GetValueNames(hive, path))
        {
            if (string.IsNullOrEmpty(name))
                continue;
            var command = _registry.GetValue(hive, path, name)?.ToString();
            var exe = CommandLineParser.ExtractExecutable(command, _expand);
            if (exe is null || UnjudgeableHosts.Contains(Path.GetFileName(exe)))
                continue;

            var resolved = Resolve(exe);
            if (resolved is null || !DrivePresent(resolved) || _fileSystem.FileExists(resolved))
                continue;

            issues.Add(new RegistryIssue(RegistryIssueKind.BrokenRunEntry, new RegistryKeyRef(hive, path), name, command ?? string.Empty,
                $"Program not found: {resolved}"));
        }
    }

    private void ScanMru(string path, string label, List<RegistryIssue> issues)
    {
        if (!_registry.KeyExists(RegHive.CurrentUser, path))
            return;
        var count = CountValues(RegHive.CurrentUser, path);
        if (count == 0)
            return;
        issues.Add(new RegistryIssue(RegistryIssueKind.RecentItemsList, new RegistryKeyRef(RegHive.CurrentUser, path), null, label,
            $"{count} entries (privacy cleanup — no performance effect)"));
    }

    private int CountValues(RegHive hive, string path) =>
        _registry.GetValueNames(hive, path).Count(n => n.Length > 0)
        + _registry.GetSubKeyNames(hive, path).Sum(s => CountValues(hive, $@"{path}\{s}"));

    /// <summary>Resolves bare names against Windows and System32 only; unknown bare names return null (never flagged).</summary>
    private string? Resolve(string exe)
    {
        if (Path.IsPathFullyQualified(exe))
            return exe;
        if (exe.Contains('\\') || exe.Contains('/'))
            return null;
        foreach (var dir in new[] { Path.Combine(_folders.Windows, "System32"), _folders.Windows })
        {
            var candidate = Path.Combine(dir, exe);
            if (_fileSystem.FileExists(candidate))
                return candidate;
        }
        return null;
    }

    /// <summary>Entries on a missing drive (unplugged USB disk, unmapped share) are never flagged.</summary>
    private bool DrivePresent(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            return false;
        var root = Path.GetPathRoot(path);
        return !string.IsNullOrEmpty(root) && _fileSystem.DirectoryExists(root);
    }

    private bool IsDwordOne(RegHive hive, string path, string name) =>
        _registry.GetValue(hive, path, name) is int i && i == 1;

    public static IEnumerable<RegistryKeyRef> KeysToBackUp(IEnumerable<ScanItem> items) =>
        items.Select(i => i.Payload).OfType<RegistryIssue>().Select(i => i.Key).Distinct();

    /// <summary>Applies the selected fixes. Every change must be covered by <paramref name="backup"/>.</summary>
    public Task<CleanReport> ApplyAsync(IReadOnlyList<ScanItem> selectedItems, BackupToken backup, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backup);
        var report = new CleanReport(Category);

        foreach (var item in selectedItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Payload is not RegistryIssue issue)
                continue;

            if (!backup.Covers(issue.Key))
            {
                report.ItemsSkipped++;
                report.Messages.Add($"{item.Title}: skipped, key was not backed up.");
                _log.Write(LogKind.Skipped, Category, $"no backup for {issue.Key}; not changed");
                continue;
            }

            try
            {
                switch (issue.Kind)
                {
                    case RegistryIssueKind.OrphanedUninstallEntry:
                        if (!_registry.KeyExists(issue.Key.Hive, issue.Key.Path))
                            continue;
                        _registry.DeleteKeyTree(issue.Key.Hive, issue.Key.Path);
                        _log.Write(LogKind.Applied, Category, $"deleted orphaned uninstall key {issue.Key} ({issue.Value})");
                        break;

                    case RegistryIssueKind.BrokenRunEntry:
                        _registry.DeleteValue(issue.Key.Hive, issue.Key.Path, issue.ValueName!);
                        _log.Write(LogKind.Applied, Category, $"deleted broken Run value {issue.Key}\\{issue.ValueName}");
                        break;

                    case RegistryIssueKind.RecentItemsList:
                        var cleared = ClearValues(issue.Key.Hive, issue.Key.Path);
                        _log.Write(LogKind.Applied, Category, $"cleared {cleared} values under {issue.Key}");
                        break;
                }
                report.ItemsApplied++;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or ArgumentException)
            {
                report.ItemsSkipped++;
                report.Messages.Add($"{item.Title}: {ex.Message}");
                _log.Write(LogKind.Skipped, Category, $"{issue.Key}: {ex.Message}");
            }
        }

        _log.Flush();
        return Task.FromResult(report);
    }

    /// <summary>Deletes every named value under the key and its subkeys; keys themselves are kept.</summary>
    private int ClearValues(RegHive hive, string path)
    {
        var count = 0;
        foreach (var name in _registry.GetValueNames(hive, path))
        {
            if (name.Length == 0)
                continue;
            _registry.DeleteValue(hive, path, name);
            count++;
        }
        foreach (var sub in _registry.GetSubKeyNames(hive, path))
            count += ClearValues(hive, $@"{path}\{sub}");
        return count;
    }
}
