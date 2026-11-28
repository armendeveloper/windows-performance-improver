using PCOptimizer.Core;
using PCOptimizer.Core.Cleanup;
using PCOptimizer.Core.Models;
using PCOptimizer.Core.Platform;
using PCOptimizer.Core.Safety;
using PCOptimizer.Tests.Fakes;

namespace PCOptimizer.Tests;

public sealed class CacheCleanerTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly FakeClock _clock = new();
    private readonly FakeProcessInfo _processes = new();
    private readonly FakeServiceControl _services = new();
    private readonly FakeLog _log = new();
    private readonly WindowsFileSystem _fs = new();
    private readonly KnownFolders _folders;

    public CacheCleanerTests()
    {
        string D(string name) => _tmp.CreateDir(name);
        _folders = new KnownFolders(
            LocalAppData: D("Local"),
            Temp: D("Temp"),
            Windows: D("Windows"),
            ProgramData: D("ProgramData"),
            UserProfile: D("User"),
            ProgramFiles: D("ProgramFiles"),
            ProgramFilesX86: D("ProgramFilesX86"),
            Documents: D(@"User\Documents"),
            Desktop: D(@"User\Desktop"),
            UserStartup: D("Startup"),
            CommonStartup: D("CommonStartup"));
    }

    public void Dispose() => _tmp.Dispose();

    private DateTime Old => _clock.UtcNow.AddDays(-3);
    private DateTime Fresh => _clock.UtcNow.AddHours(-1);

    private CacheCleaner Create()
    {
        var allowlist = CacheTargets.CreateAllowlist(_fs, _folders);
        var deleter = new SafeFileDeleter(_fs, allowlist, _log);
        return new CacheCleaner(CacheTargets.All(_folders), _fs, deleter, _processes, _services, _clock, _log);
    }

    private static ScanItem Item(ScanResult result, string id) => result.Items.Single(i => i.Id == id);

    [Fact]
    public async Task Scan_reports_sizes_and_never_deletes()
    {
        var oldFile = _tmp.CreateFile(@"Temp\a.tmp", 1000, Old);
        var newFile = _tmp.CreateFile(@"Temp\sub\b.tmp", 500, Fresh);
        var result = await Create().ScanAsync();

        var temp = Item(result, "user-temp");
        Assert.Equal(1000, temp.SizeBytes);
        Assert.Equal(1, temp.Count);
        Assert.True(File.Exists(oldFile));
        Assert.True(File.Exists(newFile));
        Assert.Empty(result.Errors);
    }

    [Fact]
    public async Task Clean_deletes_only_old_temp_files_and_empty_folders()
    {
        var oldFile = _tmp.CreateFile(@"Temp\old\a.tmp", 1000, Old);
        var newFile = _tmp.CreateFile(@"Temp\b.tmp", 500, Fresh);
        var cleaner = Create();
        var result = await cleaner.ScanAsync();

        var report = await cleaner.ApplyAsync(new[] { Item(result, "user-temp") });

        Assert.Equal(1, report.ItemsApplied);
        Assert.Equal(1000, report.BytesFreed);
        Assert.False(File.Exists(oldFile));
        Assert.False(Directory.Exists(_tmp.Path("Temp", "old")));
        Assert.True(File.Exists(newFile));
        Assert.True(Directory.Exists(_folders.Temp));
    }

    [Fact]
    public async Task Only_selected_items_are_cleaned()
    {
        var temp = _tmp.CreateFile(@"Temp\a.tmp", 10, Old);
        var shader = _tmp.CreateFile(@"Local\D3DSCache\x\shader.bin", 10);
        var cleaner = Create();
        var result = await cleaner.ScanAsync();

        await cleaner.ApplyAsync(new[] { Item(result, "directx-shader-cache") });

        Assert.True(File.Exists(temp));
        Assert.False(File.Exists(shader));
    }

    [Fact]
    public async Task Browser_cache_covers_all_profiles_but_not_profile_data()
    {
        var userData = @"Local\Google\Chrome\User Data";
        var defaultCache = _tmp.CreateFile($@"{userData}\Default\Cache\Cache_Data\data_1", 100);
        var profileCode = _tmp.CreateFile($@"{userData}\Profile 1\Code Cache\js\index", 50);
        var gpu = _tmp.CreateFile($@"{userData}\Default\GPUCache\data_0", 25);
        var cookies = _tmp.CreateFile($@"{userData}\Default\Network\Cookies", 999);
        var logins = _tmp.CreateFile($@"{userData}\Default\Login Data", 999);
        var cleaner = Create();
        var result = await cleaner.ScanAsync();
        var chrome = Item(result, "chrome-cache");
        Assert.Equal(175, chrome.SizeBytes);

        await cleaner.ApplyAsync(new[] { chrome });

        Assert.False(File.Exists(defaultCache));
        Assert.False(File.Exists(profileCode));
        Assert.False(File.Exists(gpu));
        Assert.True(File.Exists(cookies));
        Assert.True(File.Exists(logins));
        Assert.True(Directory.Exists(_tmp.Path("Local", "Google", "Chrome", "User Data", "Default", "Cache")));
    }

    [Fact]
    public async Task Firefox_profiles_are_resolved()
    {
        var file = _tmp.CreateFile(@"Local\Mozilla\Firefox\Profiles\abc.default-release\cache2\entries\X", 70);
        var cleaner = Create();
        var result = await cleaner.ScanAsync();
        Assert.Equal(70, Item(result, "firefox-cache").SizeBytes);
        await cleaner.ApplyAsync(new[] { Item(result, "firefox-cache") });
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task Running_browser_is_skipped_with_message()
    {
        var file = _tmp.CreateFile(@"Local\Microsoft\Edge\User Data\Default\Cache\f_000001", 100);
        _processes.Running.Add("msedge");
        var cleaner = Create();
        var result = await cleaner.ScanAsync();
        var edge = Item(result, "edge-cache");
        Assert.NotNull(edge.Note);

        var report = await cleaner.ApplyAsync(new[] { edge });

        Assert.True(File.Exists(file));
        Assert.Equal(0, report.ItemsApplied);
        Assert.Contains(report.Messages, m => m.Contains("msedge.exe is running"));
    }

    [Fact]
    public async Task Windows_update_cache_stops_and_restarts_service()
    {
        var file = _tmp.CreateFile(@"Windows\SoftwareDistribution\Download\abc\update.cab", 300);
        _services.Running.Add("wuauserv");
        var cleaner = Create();
        var result = await cleaner.ScanAsync();

        var report = await cleaner.ApplyAsync(new[] { Item(result, "windows-update-cache") });

        Assert.False(File.Exists(file));
        Assert.Equal(300, report.BytesFreed);
        Assert.Equal(new[] { "stop wuauserv", "start wuauserv" }, _services.Calls);
        Assert.True(_services.IsRunning("wuauserv"));
    }

    [Fact]
    public async Task Windows_update_cache_is_skipped_when_service_will_not_stop()
    {
        var file = _tmp.CreateFile(@"Windows\SoftwareDistribution\Download\update.cab", 300);
        _services.Running.Add("wuauserv");
        _services.FailStop = true;
        var cleaner = Create();
        var result = await cleaner.ScanAsync();

        var report = await cleaner.ApplyAsync(new[] { Item(result, "windows-update-cache") });

        Assert.True(File.Exists(file));
        Assert.Contains(report.Messages, m => m.Contains("could not be stopped"));
    }

    [Fact]
    public async Task Stopped_service_is_not_started_after_cleaning()
    {
        _tmp.CreateFile(@"Windows\SoftwareDistribution\Download\update.cab", 300);
        var cleaner = Create();
        var result = await cleaner.ScanAsync();
        await cleaner.ApplyAsync(new[] { Item(result, "windows-update-cache") });
        Assert.Empty(_services.Calls);
    }

    [Fact]
    public async Task Thumbnail_cache_only_touches_thumbcache_files()
    {
        var thumb = _tmp.CreateFile(@"Local\Microsoft\Windows\Explorer\thumbcache_256.db", 40);
        var other = _tmp.CreateFile(@"Local\Microsoft\Windows\Explorer\iconcache_16.db", 40);
        var cleaner = Create();
        var result = await cleaner.ScanAsync();

        await cleaner.ApplyAsync(new[] { Item(result, "thumbnail-cache") });

        Assert.False(File.Exists(thumb));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public async Task Junction_inside_temp_is_not_followed()
    {
        var precious = _tmp.CreateFile(@"User\Documents\thesis.docx", 10, Old);
        var outsideTarget = _tmp.CreateDir("Elsewhere");
        var elsewhereFile = _tmp.CreateFile(@"Elsewhere\keep.txt", 10, Old);
        RunMklink(_tmp.Path("Temp", "docs-link"), _folders.Documents);
        RunMklink(_tmp.Path("Temp", "other-link"), outsideTarget);
        var cleaner = Create();
        var result = await cleaner.ScanAsync();

        await cleaner.ApplyAsync(new[] { Item(result, "user-temp") });

        Assert.True(File.Exists(precious));
        Assert.True(File.Exists(elsewhereFile));
    }

    [Fact]
    public async Task Tampered_payload_outside_allowlist_is_rejected()
    {
        var precious = _tmp.CreateFile(@"User\Documents\thesis.docx", 10, Old);
        var cleaner = Create();
        var target = CacheTargets.All(_folders).Single(t => t.Id == "user-temp");
        var forged = new ScanItem("user-temp", "Cache", "x", "x", 10, 1, RiskLevel.Low, null,
            new CacheScanPayload(target, new[] { new Core.Abstractions.FileEntry(precious, 10, Old) }, Array.Empty<string>()));

        var report = await cleaner.ApplyAsync(new[] { forged });

        Assert.True(File.Exists(precious));
        Assert.Equal(1, report.ItemsSkipped);
    }

    [Fact]
    public async Task Recycle_bin_uses_shell_api()
    {
        var bin = new FakeRecycleBin { Size = 5000, Count = 3 };
        var cleaner = new RecycleBinCleaner(bin, _log);
        var result = await cleaner.ScanAsync();
        Assert.Equal(5000, result.TotalBytes);

        var report = await cleaner.ApplyAsync(result.Items);

        Assert.Equal(1, bin.EmptyCalls);
        Assert.Equal(5000, report.BytesFreed);
    }

    [Fact]
    public async Task Recycle_bin_not_emptied_when_not_selected()
    {
        var bin = new FakeRecycleBin { Size = 5000, Count = 3 };
        await new RecycleBinCleaner(bin, _log).ApplyAsync(Array.Empty<ScanItem>());
        Assert.Equal(0, bin.EmptyCalls);
    }

    [Fact]
    public void Real_allowlist_rejects_system_paths()
    {
        var real = KnownFolders.FromEnvironment();
        var allowlist = CacheTargets.CreateAllowlist(_fs, real);
        Assert.False(allowlist.IsAllowed(Path.Combine(real.Windows, "System32", "kernel32.dll")));
        Assert.False(allowlist.IsAllowed(Path.Combine(real.Windows, "Temp", "..", "System32", "ntdll.dll")));
        Assert.False(allowlist.IsAllowed(Path.Combine(real.Documents, "a.txt")));
        Assert.False(allowlist.IsAllowed(Path.Combine(real.Downloads, "setup.exe")));
        Assert.False(allowlist.IsAllowed(Path.Combine(real.LocalAppData, "Google", "Chrome", "User Data", "Default", "Login Data")));
        Assert.True(allowlist.IsAllowed(Path.Combine(real.Windows, "Temp", "nonexistent-file.tmp")));
    }

    private static void RunMklink(string link, string target)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("mklink");
        psi.ArgumentList.Add("/J");
        psi.ArgumentList.Add(link);
        psi.ArgumentList.Add(target);
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }
}
