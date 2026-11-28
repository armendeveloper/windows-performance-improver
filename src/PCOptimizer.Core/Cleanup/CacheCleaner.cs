using PCOptimizer.Core.Abstractions;
using PCOptimizer.Core.Models;
using PCOptimizer.Core.Safety;
using PCOptimizer.Core.Scanning;

namespace PCOptimizer.Core.Cleanup;

/// <summary>Files found for one cache target during the scan.</summary>
public sealed record CacheScanPayload(CacheTarget Target, IReadOnlyList<FileEntry> Files, IReadOnlyList<string> Directories);

/// <summary>Scans and cleans the hardcoded <see cref="CacheTargets"/>. Scanning is read-only.</summary>
public sealed class CacheCleaner : IScanner, ICleaner
{
    public const string Category = "Cache";
    private readonly IReadOnlyList<CacheTarget> _targets;
    private readonly IFileSystem _fileSystem;
    private readonly SafeFileDeleter _deleter;
    private readonly IProcessInfo _processes;
    private readonly IServiceControl _services;
    private readonly IClock _clock;
    private readonly IActionLog _log;

    public CacheCleaner(
        IReadOnlyList<CacheTarget> targets,
        IFileSystem fileSystem,
        SafeFileDeleter deleter,
        IProcessInfo processes,
        IServiceControl services,
        IClock clock,
        IActionLog log)
    {
        _targets = targets;
        _fileSystem = fileSystem;
        _deleter = deleter;
        _processes = processes;
        _services = services;
        _clock = clock;
        _log = log;
    }

    public string Name => "Cache files";

    public Task<ScanResult> ScanAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => Scan(cancellationToken), cancellationToken);

    private ScanResult Scan(CancellationToken ct)
    {
        var items = new List<ScanItem>();
        var errors = new List<string>();

        foreach (var target in _targets)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var payload = ScanTarget(target, ct);
                var blocking = target.BlockingProcesses.FirstOrDefault(_processes.IsRunning);
                var note = blocking is null ? null : $"{target.Name.Replace(" cache", "")} is running — close it to clean this cache.";
                items.Add(new ScanItem(
                    target.Id,
                    Category,
                    target.Name,
                    target.Description,
                    payload.Files.Sum(f => f.Length),
                    payload.Files.Count,
                    target.Risk,
                    note,
                    payload));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                errors.Add($"{target.Name}: {ex.Message}");
            }
        }

        return new ScanResult(Name, items, errors);
    }

    internal CacheScanPayload ScanTarget(CacheTarget target, CancellationToken ct)
    {
        var cutoff = _clock.UtcNow - target.MinAge;
        var files = new List<FileEntry>();
        var dirs = new List<string>();

        foreach (var root in ResolveRoots(target))
        {
            ct.ThrowIfCancellationRequested();
            dirs.Add(root);
            foreach (var file in _fileSystem.EnumerateFiles(root, target.FilePattern, target.Recursive))
            {
                ct.ThrowIfCancellationRequested();
                if (target.MinAge > TimeSpan.Zero && file.LastWriteTimeUtc > cutoff)
                    continue;
                files.Add(file);
            }
        }

        return new CacheScanPayload(target, files, dirs);
    }

    /// <summary>Expands '*' segments into existing directories, never through reparse points.</summary>
    internal IEnumerable<string> ResolveRoots(CacheTarget target)
    {
        foreach (var pattern in target.RootPatterns)
        {
            var segments = pattern.TrimEnd('\\').Split('\\');
            IEnumerable<string> current = new[] { segments[0] + "\\" };
            for (var i = 1; i < segments.Length; i++)
            {
                var segment = segments[i];
                if (segment.Contains('*'))
                {
                    var regex = new System.Text.RegularExpressions.Regex(
                        "^" + System.Text.RegularExpressions.Regex.Escape(segment).Replace(@"\*", ".*") + "$",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    current = current
                        .SelectMany(_fileSystem.EnumerateDirectories)
                        .Where(d => regex.IsMatch(Path.GetFileName(d)))
                        .ToList();
                }
                else
                {
                    current = current
                        .Select(c => Path.Combine(c, segment))
                        .Where(d => _fileSystem.DirectoryExists(d) && !_fileSystem.IsReparsePoint(d))
                        .ToList();
                }
            }

            foreach (var dir in current)
                yield return dir;
        }
    }

    public async Task<CleanReport> ApplyAsync(IReadOnlyList<ScanItem> selectedItems, CancellationToken cancellationToken = default)
    {
        var report = new CleanReport(Category);
        foreach (var item in selectedItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Payload is not CacheScanPayload payload)
                continue;
            report.Merge(await CleanTargetAsync(payload, cancellationToken).ConfigureAwait(false));
        }
        _log.Flush();
        return report;
    }

    private async Task<CleanReport> CleanTargetAsync(CacheScanPayload payload, CancellationToken ct)
    {
        var target = payload.Target;
        var report = new CleanReport(Category);

        var blocking = target.BlockingProcesses.FirstOrDefault(_processes.IsRunning);
        if (blocking is not null)
        {
            var msg = $"{target.Name}: skipped because {blocking}.exe is running. Close it and try again.";
            report.ItemsSkipped += payload.Files.Count;
            report.Messages.Add(msg);
            _log.Write(LogKind.Skipped, Category, msg);
            return report;
        }

        var restartService = false;
        if (target.ServiceToStop is { } service && _services.IsRunning(service))
        {
            _log.Write(LogKind.Info, Category, $"stopping service {service}");
            if (!await _services.StopAsync(service, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false))
            {
                var msg = $"{target.Name}: skipped because the {service} service could not be stopped.";
                report.ItemsSkipped += payload.Files.Count;
                report.Messages.Add(msg);
                _log.Write(LogKind.Skipped, Category, msg);
                return report;
            }
            restartService = true;
        }

        try
        {
            await Task.Run(() =>
            {
                foreach (var file in payload.Files)
                {
                    ct.ThrowIfCancellationRequested();
                    var outcome = _deleter.TryDeleteFile(file.FullPath, Category);
                    switch (outcome.Status)
                    {
                        case DeleteStatus.Deleted:
                            report.ItemsApplied++;
                            report.BytesFreed += outcome.BytesFreed;
                            break;
                        case DeleteStatus.Missing:
                            break;
                        default:
                            report.ItemsSkipped++;
                            break;
                    }
                }

                if (target.RemoveEmptyFolders)
                    RemoveEmptyFolders(payload.Directories, ct);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            if (restartService && target.ServiceToStop is { } stoppedService)
            {
                _log.Write(LogKind.Info, Category, $"restarting service {stoppedService}");
                if (!await _services.StartAsync(stoppedService, CancellationToken.None).ConfigureAwait(false))
                {
                    report.Messages.Add($"Warning: the {stoppedService} service could not be restarted. It will start again on demand or after a reboot.");
                    _log.Write(LogKind.Error, Category, $"failed to restart {stoppedService}");
                }
            }
        }

        if (report.ItemsSkipped > 0)
            report.Messages.Add($"{target.Name}: {report.ItemsSkipped} file(s) were in use or protected and were left alone.");
        return report;
    }

    private void RemoveEmptyFolders(IEnumerable<string> roots, CancellationToken ct)
    {
        foreach (var root in roots)
        {
            // Deepest first so parents become empty after their children are removed.
            var all = new List<string>();
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                foreach (var child in _fileSystem.EnumerateDirectories(dir))
                {
                    all.Add(child);
                    stack.Push(child);
                }
            }

            foreach (var dir in all.OrderByDescending(d => d.Length))
            {
                ct.ThrowIfCancellationRequested();
                _deleter.TryDeleteEmptyDirectory(dir, Category);
            }
        }
    }
}
