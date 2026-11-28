using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PCOptimizer.Core.Performance;

public sealed record DriveSnapshot(string Name, string Label, long TotalBytes, long FreeBytes)
{
    public long UsedBytes => TotalBytes - FreeBytes;
    public double UsedPercent => TotalBytes == 0 ? 0 : 100.0 * UsedBytes / TotalBytes;
}

public sealed record SystemSnapshot(
    double CpuPercent,
    long TotalMemoryBytes,
    long AvailableMemoryBytes,
    IReadOnlyList<DriveSnapshot> Drives,
    string OsName,
    TimeSpan Uptime)
{
    public long UsedMemoryBytes => TotalMemoryBytes - AvailableMemoryBytes;
    public double MemoryPercent => TotalMemoryBytes == 0 ? 0 : 100.0 * UsedMemoryBytes / TotalMemoryBytes;
}

/// <summary>Read-only live system statistics (CPU via GetSystemTimes deltas, RAM via GlobalMemoryStatusEx).</summary>
public sealed class SystemMonitor
{
    private ulong _lastIdle;
    private ulong _lastTotal;

    public SystemSnapshot Snapshot()
    {
        var cpu = SampleCpu();
        var mem = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        GlobalMemoryStatusEx(ref mem);

        var drives = DriveInfo.GetDrives()
            .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
            .Select(d => new DriveSnapshot(d.Name, SafeLabel(d), d.TotalSize, d.TotalFreeSpace))
            .ToList();

        return new SystemSnapshot(cpu, (long)mem.ullTotalPhys, (long)mem.ullAvailPhys, drives, OsName(), TimeSpan.FromMilliseconds(Environment.TickCount64));
    }

    private double SampleCpu()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
            return 0;
        var idleTicks = idle.ToUInt64();
        var total = kernel.ToUInt64() + user.ToUInt64(); // kernel time includes idle time
        var deltaTotal = total - _lastTotal;
        var deltaIdle = idleTicks - _lastIdle;
        var first = _lastTotal == 0;
        _lastIdle = idleTicks;
        _lastTotal = total;
        if (first || deltaTotal == 0)
            return 0;
        return Math.Clamp(100.0 * (deltaTotal - deltaIdle) / deltaTotal, 0, 100);
    }

    private static string SafeLabel(DriveInfo d)
    {
        try
        {
            return d.VolumeLabel;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    public static string OsName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var build = Environment.OSVersion.Version.Build;
            var product = key?.GetValue("ProductName") as string ?? "Windows";
            // ProductName still says "Windows 10" on Windows 11; the build number is authoritative.
            if (build >= 22000)
                product = product.Replace("Windows 10", "Windows 11");
            var display = key?.GetValue("DisplayVersion") as string;
            var ubr = key?.GetValue("UBR");
            return $"{product} {display} (build {build}{(ubr is null ? "" : "." + ubr)})".Replace("  ", " ");
        }
        catch
        {
            return RuntimeInformation.OSDescription;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;
        public ulong ToUInt64() => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}

public sealed record ProcessUsage(string Name, int Id, long WorkingSetBytes, double CpuPercent);

/// <summary>View-only process statistics. Never terminates or modifies processes.</summary>
public sealed class ProcessMonitor
{
    public async Task<(IReadOnlyList<ProcessUsage> ByMemory, IReadOnlyList<ProcessUsage> ByCpu)> GetTopAsync(
        int count = 10, TimeSpan? sampleWindow = null, CancellationToken cancellationToken = default)
    {
        var window = sampleWindow ?? TimeSpan.FromSeconds(1);
        var first = Sample();
        var sw = Stopwatch.StartNew();
        await Task.Delay(window, cancellationToken).ConfigureAwait(false);
        var second = Sample();
        var elapsedMs = sw.Elapsed.TotalMilliseconds * Environment.ProcessorCount;

        var usage = second.Values
            .Select(s =>
            {
                var cpu = first.TryGetValue(s.Id, out var before) && s.CpuMs.HasValue && before.CpuMs.HasValue
                    ? Math.Clamp(100.0 * (s.CpuMs.Value - before.CpuMs.Value) / elapsedMs, 0, 100)
                    : 0;
                return new ProcessUsage(s.Name, s.Id, s.WorkingSet, cpu);
            })
            .ToList();

        return (usage.OrderByDescending(u => u.WorkingSetBytes).Take(count).ToList(),
                usage.OrderByDescending(u => u.CpuPercent).Take(count).ToList());
    }

    private sealed record Sample1(int Id, string Name, long WorkingSet, double? CpuMs);

    private static Dictionary<int, Sample1> Sample()
    {
        var result = new Dictionary<int, Sample1>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                if (p.Id == 0)
                    continue; // System Idle Process
                double? cpu = null;
                long ws = 0;
                try
                {
                    ws = p.WorkingSet64;
                    cpu = p.TotalProcessorTime.TotalMilliseconds;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // Protected process: report memory if available, CPU unknown.
                }
                result[p.Id] = new Sample1(p.Id, p.ProcessName, ws, cpu);
            }
        }
        return result;
    }
}
