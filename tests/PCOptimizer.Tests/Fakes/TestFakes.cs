using PCOptimizer.Core.Abstractions;

namespace PCOptimizer.Tests.Fakes;

/// <summary>Creates and removes an isolated temp directory per test.</summary>
public sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCOptimizerTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string Path(params string[] parts) => System.IO.Path.Combine(new[] { Root }.Concat(parts).ToArray());

    public string CreateFile(string relativePath, int sizeBytes = 10, DateTime? lastWriteUtc = null)
    {
        var full = System.IO.Path.Combine(Root, relativePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, new byte[sizeBytes]);
        if (lastWriteUtc is { } time)
            File.SetLastWriteTimeUtc(full, time);
        return full;
    }

    public string CreateDir(string relativePath)
    {
        var full = System.IO.Path.Combine(Root, relativePath);
        Directory.CreateDirectory(full);
        return full;
    }

    public void Dispose()
    {
        try
        {
            // Remove junctions first without following them.
            foreach (var dir in Directory.EnumerateDirectories(Root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
            {
                if (new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint))
                    Directory.Delete(dir);
            }
        }
        catch
        {
            // best effort
        }

        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch
        {
            // best effort
        }
    }
}

public sealed class FakeLog : IActionLog
{
    public List<(LogKind Kind, string Category, string Message)> Entries { get; } = new();
    public void Write(LogKind kind, string category, string message) => Entries.Add((kind, category, message));
    public void Flush() { }
}

public sealed class FakeClock : IClock
{
    public DateTime UtcNow { get; set; } = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
}

/// <summary>In-memory registry. Keys are case-insensitive "HIVE\path".</summary>
public sealed class FakeRegistry : IRegistry
{
    private readonly Dictionary<string, Dictionary<string, object>> _keys = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Writes { get; } = new();

    private static string K(RegHive hive, string path) => $"{hive}\\{path.Trim('\\')}";

    public FakeRegistry AddKey(RegHive hive, string path)
    {
        var parts = path.Trim('\\').Split('\\');
        for (var i = 1; i <= parts.Length; i++)
        {
            var k = K(hive, string.Join('\\', parts.Take(i)));
            if (!_keys.ContainsKey(k))
                _keys[k] = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        }
        return this;
    }

    public FakeRegistry AddValue(RegHive hive, string path, string name, object value)
    {
        AddKey(hive, path);
        _keys[K(hive, path)][name] = value;
        return this;
    }

    public bool KeyExists(RegHive hive, string path) => _keys.ContainsKey(K(hive, path));

    public IReadOnlyList<string> GetSubKeyNames(RegHive hive, string path)
    {
        var prefix = K(hive, path) + "\\";
        return _keys.Keys
            .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(k => k[prefix.Length..])
            .Where(rest => !rest.Contains('\\'))
            .ToList();
    }

    public IReadOnlyList<string> GetValueNames(RegHive hive, string path) =>
        _keys.TryGetValue(K(hive, path), out var values) ? values.Keys.ToList() : new List<string>();

    public object? GetValue(RegHive hive, string path, string name) =>
        _keys.TryGetValue(K(hive, path), out var values) && values.TryGetValue(name, out var v) ? v : null;

    public void SetBinaryValue(RegHive hive, string path, string name, byte[] data)
    {
        Writes.Add($"SET {K(hive, path)}\\{name}");
        AddValue(hive, path, name, data);
    }

    public void DeleteValue(RegHive hive, string path, string name)
    {
        Writes.Add($"DELVAL {K(hive, path)}\\{name}");
        if (_keys.TryGetValue(K(hive, path), out var values))
            values.Remove(name);
    }

    public void DeleteKeyTree(RegHive hive, string path)
    {
        Writes.Add($"DELKEY {K(hive, path)}");
        var key = K(hive, path);
        foreach (var k in _keys.Keys.Where(k => k.Equals(key, StringComparison.OrdinalIgnoreCase) || k.StartsWith(key + "\\", StringComparison.OrdinalIgnoreCase)).ToList())
            _keys.Remove(k);
    }

    public void CreateKey(RegHive hive, string path)
    {
        Writes.Add($"CREATE {K(hive, path)}");
        AddKey(hive, path);
    }
}

public sealed class FakeCommandRunner : ICommandRunner
{
    public List<(string Exe, IReadOnlyList<string> Args)> Calls { get; } = new();
    public Func<string, IReadOnlyList<string>, CommandResult> Handler { get; set; } = (_, _) => new CommandResult(0, "", "");

    public Task<CommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
    {
        Calls.Add((executable, arguments));
        return Task.FromResult(Handler(executable, arguments));
    }
}

public sealed class FakeRestorePoint : IRestorePointService
{
    public bool Succeed { get; set; } = true;
    public int Calls { get; private set; }

    public Task<RestorePointResult> CreateAsync(string description, CancellationToken cancellationToken = default)
    {
        Calls++;
        return Task.FromResult(Succeed ? new RestorePointResult(true, null) : new RestorePointResult(false, "System Protection is off"));
    }
}

public sealed class FakeProcessInfo : IProcessInfo
{
    public HashSet<string> Running { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool IsRunning(string processName) => Running.Contains(processName);
}

public sealed class FakeServiceControl : IServiceControl
{
    public HashSet<string> Running { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Calls { get; } = new();
    public bool FailStop { get; set; }

    public bool IsRunning(string serviceName) => Running.Contains(serviceName);

    public Task<bool> StopAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Calls.Add("stop " + serviceName);
        if (FailStop)
            return Task.FromResult(false);
        Running.Remove(serviceName);
        return Task.FromResult(true);
    }

    public Task<bool> StartAsync(string serviceName, CancellationToken cancellationToken = default)
    {
        Calls.Add("start " + serviceName);
        Running.Add(serviceName);
        return Task.FromResult(true);
    }
}

public sealed class FakeRecycleBin : IRecycleBin
{
    public long Size { get; set; }
    public long Count { get; set; }
    public int EmptyCalls { get; private set; }

    public (long SizeBytes, long ItemCount) Query() => (Size, Count);

    public string? Empty()
    {
        EmptyCalls++;
        Size = 0;
        Count = 0;
        return null;
    }
}
