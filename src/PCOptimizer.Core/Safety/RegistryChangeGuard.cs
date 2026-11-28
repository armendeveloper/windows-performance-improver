using System.Text;
using PCOptimizer.Core.Abstractions;

namespace PCOptimizer.Core.Safety;

public sealed record RegistryKeyRef(RegHive Hive, string Path)
{
    public string HiveShortName => Hive == RegHive.CurrentUser ? "HKCU" : "HKLM";
    public string HiveLongName => Hive == RegHive.CurrentUser ? "HKEY_CURRENT_USER" : "HKEY_LOCAL_MACHINE";

    /// <summary>Format accepted by reg.exe, e.g. HKCU\Software\X.</summary>
    public string RegExePath => $"{HiveShortName}\\{Path.Trim('\\')}";

    public override string ToString() => RegExePath;

    public bool IsSameOrAncestorOf(RegistryKeyRef other)
    {
        if (Hive != other.Hive)
            return false;
        var mine = Path.Trim('\\');
        var theirs = other.Path.Trim('\\');
        return theirs.Equals(mine, StringComparison.OrdinalIgnoreCase)
               || theirs.StartsWith(mine + "\\", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Proof that the listed keys were exported to .reg files before a change. Only <see cref="RegistryChangeGuard"/>
/// can create one, and every registry writer requires one that covers the key it is about to change.
/// </summary>
public sealed class BackupToken
{
    private readonly IReadOnlyList<RegistryKeyRef> _keys;

    internal BackupToken(string folder, IReadOnlyList<RegistryKeyRef> keys, bool restorePointCreated)
    {
        Folder = folder;
        _keys = keys;
        RestorePointCreated = restorePointCreated;
    }

    public string Folder { get; }
    public bool RestorePointCreated { get; }
    public IReadOnlyList<RegistryKeyRef> Keys => _keys;

    public bool Covers(RegistryKeyRef key) => _keys.Any(k => k.IsSameOrAncestorOf(key));
}

public sealed record GuardResult(BackupToken? Token, bool RestorePointCreated, string? RestorePointError, string? BackupError)
{
    public bool BackupSucceeded => Token is not null;
}

/// <summary>Exports keys to .reg files and creates a System Restore point before any registry change.</summary>
public sealed class RegistryChangeGuard
{
    private readonly IRegistry _registry;
    private readonly ICommandRunner _commands;
    private readonly IRestorePointService _restorePoints;
    private readonly IActionLog _log;
    private readonly IClock _clock;
    private readonly string _backupRoot;
    private readonly string _regExe;

    public RegistryChangeGuard(
        IRegistry registry,
        ICommandRunner commands,
        IRestorePointService restorePoints,
        IActionLog log,
        IClock clock,
        string backupRoot,
        string regExePath)
    {
        _registry = registry;
        _commands = commands;
        _restorePoints = restorePoints;
        _log = log;
        _clock = clock;
        _backupRoot = backupRoot;
        _regExe = regExePath;
    }

    public string BackupRoot => _backupRoot;

    public async Task<GuardResult> PrepareAsync(IEnumerable<RegistryKeyRef> keys, string description, CancellationToken cancellationToken = default)
    {
        var distinct = Collapse(keys);
        if (distinct.Count == 0)
            return new GuardResult(null, false, null, "Nothing to back up.");

        var stamp = _clock.UtcNow.ToLocalTime().ToString("yyyy-MM-dd_HH-mm-ss");
        var folder = Path.Combine(_backupRoot, stamp);
        var suffix = 1;
        while (Directory.Exists(folder))
            folder = Path.Combine(_backupRoot, $"{stamp}_{++suffix}");
        Directory.CreateDirectory(folder);

        var manifest = new StringBuilder();
        manifest.AppendLine($"Description: {description}");
        var index = 0;
        foreach (var key in distinct)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = Path.Combine(folder, $"{++index:D3}_{Sanitize(key)}.reg");

            if (_registry.KeyExists(key.Hive, key.Path))
            {
                var result = await _commands.RunAsync(_regExe, new[] { "export", key.RegExePath, file, "/y", "/reg:64" }, cancellationToken)
                    .ConfigureAwait(false);
                if (!result.Success)
                {
                    var error = $"Backup of {key} failed: {result.StdErr.Trim()} {result.StdOut.Trim()}".Trim();
                    _log.Write(LogKind.Error, "Backup", error);
                    _log.Flush();
                    return new GuardResult(null, false, null, error);
                }
            }
            else
            {
                // Key does not exist yet: restoring means deleting whatever the change created.
                File.WriteAllText(file, $"Windows Registry Editor Version 5.00\r\n\r\n[-{key.HiveLongName}\\{key.Path.Trim('\\')}]\r\n", Encoding.Unicode);
            }

            manifest.AppendLine($"{Path.GetFileName(file)}\t{key}");
            _log.Write(LogKind.Info, "Backup", $"exported {key} -> {file}");
        }
        File.WriteAllText(Path.Combine(folder, "manifest.txt"), manifest.ToString());

        var restorePoint = await _restorePoints.CreateAsync($"PC Optimizer: {description}", cancellationToken).ConfigureAwait(false);
        _log.Write(restorePoint.Success ? LogKind.Info : LogKind.Error, "Backup",
            restorePoint.Success ? "restore point created" : $"restore point failed: {restorePoint.Error}");
        _log.Flush();

        return new GuardResult(new BackupToken(folder, distinct, restorePoint.Success), restorePoint.Success, restorePoint.Error, null);
    }

    public async Task<CommandResult> RestoreAsync(string regFile, CancellationToken cancellationToken = default)
    {
        var result = await _commands.RunAsync(_regExe, new[] { "import", regFile, "/reg:64" }, cancellationToken).ConfigureAwait(false);
        _log.Write(result.Success ? LogKind.Applied : LogKind.Error, "Restore", $"reg import {regFile}: exit {result.ExitCode} {result.StdErr.Trim()}");
        _log.Flush();
        return result;
    }

    /// <summary>Drops keys already covered by an ancestor in the same set.</summary>
    private static List<RegistryKeyRef> Collapse(IEnumerable<RegistryKeyRef> keys)
    {
        var list = keys.Distinct().OrderBy(k => k.Path.Length).ToList();
        var result = new List<RegistryKeyRef>();
        foreach (var key in list)
        {
            if (!result.Any(r => r.IsSameOrAncestorOf(key)))
                result.Add(key);
        }
        return result;
    }

    private static string Sanitize(RegistryKeyRef key)
    {
        var name = $"{key.HiveShortName}_{key.Path}".Replace('\\', '_');
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) || c == ' ' ? '_' : c).ToArray());
        return clean.Length > 80 ? clean[^80..] : clean;
    }
}
