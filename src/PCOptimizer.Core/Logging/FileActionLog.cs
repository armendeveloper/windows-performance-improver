using System.Globalization;
using PCOptimizer.Core.Abstractions;

namespace PCOptimizer.Core.Logging;

/// <summary>Buffered, thread-safe action log. One file per day under the given directory.</summary>
public sealed class FileActionLog : IActionLog, IDisposable
{
    private const int FlushThreshold = 500;
    private readonly string _directory;
    private readonly IClock _clock;
    private readonly List<string> _buffer = new();
    private readonly object _gate = new();

    public FileActionLog(string directory, IClock? clock = null)
    {
        _directory = directory;
        _clock = clock ?? new SystemClock();
    }

    public string CurrentLogFile => Path.Combine(_directory, $"{_clock.UtcNow.ToLocalTime():yyyy-MM-dd}.log");

    public void Write(LogKind kind, string category, string message)
    {
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{_clock.UtcNow.ToLocalTime():yyyy-MM-ddTHH:mm:ss} [{kind.ToString().ToUpperInvariant()}] {category}: {message}");
        bool flush;
        lock (_gate)
        {
            _buffer.Add(line);
            flush = _buffer.Count >= FlushThreshold;
        }
        if (flush)
            Flush();
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (_buffer.Count == 0)
                return;
            try
            {
                Directory.CreateDirectory(_directory);
                File.AppendAllLines(CurrentLogFile, _buffer);
                _buffer.Clear();
            }
            catch (IOException)
            {
                // Keep lines buffered; next flush retries.
            }
        }
    }

    public void Dispose() => Flush();
}
