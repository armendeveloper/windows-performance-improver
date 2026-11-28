using PCOptimizer.Core.Abstractions;

namespace PCOptimizer.Core.Safety;

public enum DeleteStatus
{
    Deleted,
    Rejected,
    InUse,
    Missing,
}

public sealed record DeleteOutcome(DeleteStatus Status, long BytesFreed, string? Reason);

/// <summary>
/// The only component allowed to delete files or directories. Every call re-validates the path against
/// the <see cref="PathAllowlist"/> immediately before deleting and never retries locked files.
/// </summary>
public sealed class SafeFileDeleter
{
    private readonly IFileSystem _fileSystem;
    private readonly PathAllowlist _allowlist;
    private readonly IActionLog _log;

    public SafeFileDeleter(IFileSystem fileSystem, PathAllowlist allowlist, IActionLog log)
    {
        _fileSystem = fileSystem;
        _allowlist = allowlist;
        _log = log;
    }

    public PathAllowlist Allowlist => _allowlist;

    public DeleteOutcome TryDeleteFile(string path, string category)
    {
        if (!_allowlist.IsAllowed(path, out var reason))
        {
            _log.Write(LogKind.Skipped, category, $"REJECTED {path}: {reason}");
            return new DeleteOutcome(DeleteStatus.Rejected, 0, reason);
        }

        if (!_fileSystem.FileExists(path))
            return new DeleteOutcome(DeleteStatus.Missing, 0, "already gone");

        try
        {
            var size = _fileSystem.GetFileLength(path);
            _fileSystem.DeleteFile(path);
            _log.Write(LogKind.Applied, category, $"deleted {path} ({size} bytes)");
            return new DeleteOutcome(DeleteStatus.Deleted, size, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Write(LogKind.Skipped, category, $"in use / access denied {path}: {ex.Message}");
            return new DeleteOutcome(DeleteStatus.InUse, 0, ex.Message);
        }
    }

    /// <summary>Removes a directory only if it is empty and allowlisted (never an allowlist root itself).</summary>
    public bool TryDeleteEmptyDirectory(string path, string category)
    {
        if (!_allowlist.IsAllowed(path, out _))
            return false;

        try
        {
            var removed = _fileSystem.DeleteEmptyDirectory(path);
            if (removed)
                _log.Write(LogKind.Applied, category, $"removed empty folder {path}");
            return removed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
