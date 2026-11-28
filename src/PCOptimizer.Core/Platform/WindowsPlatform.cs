using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using PCOptimizer.Core.Abstractions;

namespace PCOptimizer.Core.Platform;

public sealed class WindowsRegistry : IRegistry
{
    private static RegistryKey Base(RegHive hive) => hive switch
    {
        RegHive.CurrentUser => RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64),
        RegHive.LocalMachine => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64),
        _ => throw new ArgumentOutOfRangeException(nameof(hive)),
    };

    private static RegistryKey? Open(RegHive hive, string path, bool writable = false)
    {
        using var root = Base(hive);
        try
        {
            return root.OpenSubKey(path, writable);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    public bool KeyExists(RegHive hive, string path)
    {
        using var key = Open(hive, path);
        return key is not null;
    }

    public IReadOnlyList<string> GetSubKeyNames(RegHive hive, string path)
    {
        using var key = Open(hive, path);
        return key?.GetSubKeyNames() ?? Array.Empty<string>();
    }

    public IReadOnlyList<string> GetValueNames(RegHive hive, string path)
    {
        using var key = Open(hive, path);
        return key?.GetValueNames() ?? Array.Empty<string>();
    }

    public object? GetValue(RegHive hive, string path, string name)
    {
        using var key = Open(hive, path);
        return key?.GetValue(name, null, RegistryValueOptions.None);
    }

    public void SetBinaryValue(RegHive hive, string path, string name, byte[] data)
    {
        using var root = Base(hive);
        using var key = root.CreateSubKey(path, writable: true);
        key.SetValue(name, data, RegistryValueKind.Binary);
    }

    public void DeleteValue(RegHive hive, string path, string name)
    {
        using var key = Open(hive, path, writable: true) ?? throw new IOException($"Key not found: {path}");
        key.DeleteValue(name, throwOnMissingValue: false);
    }

    public void DeleteKeyTree(RegHive hive, string path)
    {
        using var root = Base(hive);
        root.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
    }

    public void CreateKey(RegHive hive, string path)
    {
        using var root = Base(hive);
        using var _ = root.CreateSubKey(path, writable: true);
    }
}

public sealed class ProcessCommandRunner : ICommandRunner
{
    public async Task<CommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return new CommandResult(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }

    /// <summary>Absolute path inside System32 so PATH can never redirect a system tool.</summary>
    public static string SystemTool(string exeName) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), exeName);
}

public sealed class SystemProcessInfo : IProcessInfo
{
    public bool IsRunning(string processName)
    {
        var processes = Process.GetProcessesByName(processName);
        try
        {
            return processes.Length > 0;
        }
        finally
        {
            foreach (var p in processes)
                p.Dispose();
        }
    }
}

/// <summary>Service control through WMI Win32_Service (no extra NuGet package needed).</summary>
public sealed class WmiServiceControl : IServiceControl
{
    public bool IsRunning(string serviceName) =>
        string.Equals(GetState(serviceName), "Running", StringComparison.OrdinalIgnoreCase);

    public async Task<bool> StopAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!Invoke(serviceName, "StopService"))
            return false;
        return await WaitForStateAsync(serviceName, "Stopped", timeout, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> StartAsync(string serviceName, CancellationToken cancellationToken = default)
    {
        if (!Invoke(serviceName, "StartService"))
            return false;
        return await WaitForStateAsync(serviceName, "Running", TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
    }

    private static string? GetState(string serviceName)
    {
        using var service = Find(serviceName);
        return service?["State"] as string;
    }

    private static bool Invoke(string serviceName, string method)
    {
        using var service = Find(serviceName);
        if (service is null)
            return false;
        var result = service.InvokeMethod(method, null);
        var code = Convert.ToUInt32(result ?? 1u);
        // 0 = success, 5 = already stopped (StopService) / 10 = already running (StartService).
        return code is 0 or 5 or 10;
    }

    private static async Task<bool> WaitForStateAsync(string serviceName, string state, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (string.Equals(GetState(serviceName), state, StringComparison.OrdinalIgnoreCase))
                return true;
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        return false;
    }

    private static ManagementObject? Find(string serviceName)
    {
        if (serviceName.Any(c => !char.IsLetterOrDigit(c) && c != '_' && c != '-'))
            throw new ArgumentException("Invalid service name", nameof(serviceName));
        using var searcher = new ManagementObjectSearcher($"SELECT * FROM Win32_Service WHERE Name = '{serviceName}'");
        using var results = searcher.Get();
        return results.OfType<ManagementObject>().FirstOrDefault();
    }
}

/// <summary>Creates restore points through WMI root\default:SystemRestore.CreateRestorePoint.</summary>
public sealed class WmiRestorePointService : IRestorePointService
{
    private const uint ModifySettings = 12;
    private const uint BeginSystemChange = 100;

    public Task<RestorePointResult> CreateAsync(string description, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            try
            {
                var scope = new ManagementScope(@"\\localhost\root\default");
                using var restoreClass = new ManagementClass(scope, new ManagementPath("SystemRestore"), null);
                using var inParams = restoreClass.GetMethodParameters("CreateRestorePoint");
                inParams["Description"] = description.Length > 64 ? description[..64] : description;
                inParams["RestorePointType"] = ModifySettings;
                inParams["EventType"] = BeginSystemChange;
                using var outParams = restoreClass.InvokeMethod("CreateRestorePoint", inParams, null);
                var code = Convert.ToUInt32(outParams?["ReturnValue"] ?? 1u);
                return code == 0
                    ? new RestorePointResult(true, null)
                    : new RestorePointResult(false, code == 1058
                        ? "System Protection is turned off for the system drive."
                        : $"CreateRestorePoint returned error {code}. System Protection may be disabled.");
            }
            catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException)
            {
                var detail = ex is ManagementException me ? $"WMI error {me.ErrorCode}" : $"{ex.GetType().Name} 0x{ex.HResult:X8}";
                var message = string.IsNullOrWhiteSpace(ex.Message) ? detail : $"{ex.Message.Trim()} ({detail})";
                return new RestorePointResult(false,
                    $"{message}. System Protection may be turned off for drive C: (Start → \"Create a restore point\" → Configure).");
            }
        }, cancellationToken);
}

public sealed partial class ShellRecycleBin : IRecycleBin
{
    private const uint SherbNoConfirmation = 0x1;
    private const uint SherbNoProgressUi = 0x2;
    private const uint SherbNoSound = 0x4;

    // x64 layout (natural alignment, 24 bytes). The app is built for x64 only.
    [StructLayout(LayoutKind.Sequential)]
    private struct ShQueryRbInfo
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string? pszRootPath, ref ShQueryRbInfo pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    public (long SizeBytes, long ItemCount) Query()
    {
        var info = new ShQueryRbInfo { cbSize = Marshal.SizeOf<ShQueryRbInfo>() };
        var hr = SHQueryRecycleBinW(null, ref info);
        return hr == 0 ? (info.i64Size, info.i64NumItems) : (0, 0);
    }

    public string? Empty()
    {
        var hr = SHEmptyRecycleBinW(IntPtr.Zero, null, SherbNoConfirmation | SherbNoProgressUi | SherbNoSound);
        // S_OK, or E_UNEXPECTED (0x8000FFFF) which the shell returns when the bin is already empty.
        return hr is 0 or unchecked((int)0x8000FFFF) ? null : $"HRESULT 0x{hr:X8}";
    }
}
