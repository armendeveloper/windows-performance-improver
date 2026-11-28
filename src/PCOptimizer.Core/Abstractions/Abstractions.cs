namespace PCOptimizer.Core.Abstractions;

/// <summary>File system access used by scanners and the safe deleter. Only <see cref="Safety.SafeFileDeleter"/> may call the Delete* members.</summary>
public interface IFileSystem
{
    bool DirectoryExists(string path);
    bool FileExists(string path);

    /// <summary>Returns true if the path is a reparse point (junction, symlink, mount point). Returns true on error so callers fail safe.</summary>
    bool IsReparsePoint(string path);

    /// <summary>Immediate child directories, excluding reparse points. Inaccessible directories yield nothing.</summary>
    IEnumerable<string> EnumerateDirectories(string path);

    /// <summary>Files in a directory (optionally recursive) without descending into reparse-point directories.</summary>
    IEnumerable<FileEntry> EnumerateFiles(string path, string searchPattern, bool recursive);

    long GetFileLength(string path);

    void DeleteFile(string path);

    /// <summary>Deletes a directory only if it is empty. Returns false if it is not empty or cannot be removed.</summary>
    bool DeleteEmptyDirectory(string path);
}

public sealed record FileEntry(string FullPath, long Length, DateTime LastWriteTimeUtc);

public enum RegHive
{
    CurrentUser,
    LocalMachine,
}

/// <summary>Registry access over the 64-bit view. 32-bit keys are addressed explicitly via WOW6432Node.</summary>
public interface IRegistry
{
    bool KeyExists(RegHive hive, string path);
    IReadOnlyList<string> GetSubKeyNames(RegHive hive, string path);
    IReadOnlyList<string> GetValueNames(RegHive hive, string path);
    object? GetValue(RegHive hive, string path, string name);
    void SetBinaryValue(RegHive hive, string path, string name, byte[] data);
    void DeleteValue(RegHive hive, string path, string name);
    void DeleteKeyTree(RegHive hive, string path);
    void CreateKey(RegHive hive, string path);
}

public sealed record CommandResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Success => ExitCode == 0;
}

public interface ICommandRunner
{
    Task<CommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default);
}

public interface IServiceControl
{
    bool IsRunning(string serviceName);
    /// <summary>Stops the service and waits until it is stopped. Returns false on failure or timeout.</summary>
    Task<bool> StopAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken = default);
    Task<bool> StartAsync(string serviceName, CancellationToken cancellationToken = default);
}

public interface IProcessInfo
{
    bool IsRunning(string processName);
}

public sealed record RestorePointResult(bool Success, string? Error);

public interface IRestorePointService
{
    Task<RestorePointResult> CreateAsync(string description, CancellationToken cancellationToken = default);
}

public interface IRecycleBin
{
    (long SizeBytes, long ItemCount) Query();
    /// <summary>Empties the Recycle Bin on all drives. Returns an HRESULT-style message on failure, or null on success.</summary>
    string? Empty();
}

public enum LogKind
{
    Info,
    Applied,
    Skipped,
    Error,
}

public interface IActionLog
{
    void Write(LogKind kind, string category, string message);
    void Flush();
}

public interface IClock
{
    DateTime UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTime UtcNow => DateTime.UtcNow;
}
