using PCOptimizer.Core;
using PCOptimizer.Core.Abstractions;
using PCOptimizer.Core.Models;
using PCOptimizer.Core.RegistryCleanup;
using PCOptimizer.Core.Safety;
using PCOptimizer.Tests.Fakes;

namespace PCOptimizer.Tests;

/// <summary>Existence-only fake file system for registry tests (no real paths are touched).</summary>
internal sealed class ExistenceFileSystem : IFileSystem
{
    public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Dirs { get; } = new(StringComparer.OrdinalIgnoreCase) { @"C:\", @"C:\Windows", @"C:\Windows\System32" };

    public bool DirectoryExists(string path) => Dirs.Contains(path.TrimEnd('\\')) || Dirs.Contains(path);
    public bool FileExists(string path) => Files.Contains(path);
    public bool IsReparsePoint(string path) => false;
    public IEnumerable<string> EnumerateDirectories(string path) => Array.Empty<string>();
    public IEnumerable<FileEntry> EnumerateFiles(string path, string searchPattern, bool recursive) => Array.Empty<FileEntry>();
    public long GetFileLength(string path) => 0;
    public void DeleteFile(string path) => throw new InvalidOperationException("must not delete in registry tests");
    public bool DeleteEmptyDirectory(string path) => throw new InvalidOperationException("must not delete in registry tests");
}

public sealed class RegistryCleanerTests : IDisposable
{
    private const string Uninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Uninstall32 = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Explorer = @"Software\Microsoft\Windows\CurrentVersion\Explorer";

    private readonly TempDir _tmp = new();
    private readonly FakeRegistry _reg = new();
    private readonly ExistenceFileSystem _fs = new();
    private readonly FakeLog _log = new();
    private readonly FakeCommandRunner _cmd = new();
    private readonly FakeRestorePoint _rp = new();
    private readonly FakeClock _clock = new();

    public void Dispose() => _tmp.Dispose();

    private static readonly KnownFolders Folders = new(
        @"C:\Users\u\AppData\Local", @"C:\Users\u\AppData\Local\Temp", @"C:\Windows", @"C:\ProgramData", @"C:\Users\u",
        @"C:\Program Files", @"C:\Program Files (x86)", @"C:\Users\u\Documents", @"C:\Users\u\Desktop", "", "");

    private RegistryCleaner Create() => new(_reg, _fs, Folders, _log, s => s.Replace("%windir%", @"C:\Windows", StringComparison.OrdinalIgnoreCase));

    private RegistryChangeGuard Guard() => new(_reg, _cmd, _rp, _log, _clock, _tmp.Path("Backups"), "reg.exe");

    private void AddUninstall(RegHive hive, string root, string id, string? name, string? uninstall, string? location = null, int? systemComponent = null, int? msi = null)
    {
        var path = $@"{root}\{id}";
        _reg.AddKey(hive, path);
        if (name is not null) _reg.AddValue(hive, path, "DisplayName", name);
        if (uninstall is not null) _reg.AddValue(hive, path, "UninstallString", uninstall);
        if (location is not null) _reg.AddValue(hive, path, "InstallLocation", location);
        if (systemComponent is not null) _reg.AddValue(hive, path, "SystemComponent", systemComponent.Value);
        if (msi is not null) _reg.AddValue(hive, path, "WindowsInstaller", msi.Value);
    }

    private static RegistryIssue Issue(ScanItem item) => (RegistryIssue)item.Payload!;

    [Theory]
    [InlineData(@"""C:\Program Files\App\unins000.exe"" /SILENT", @"C:\Program Files\App\unins000.exe")]
    [InlineData(@"C:\Program Files\App\uninstall.exe /S", @"C:\Program Files\App\uninstall.exe")]
    [InlineData(@"C:\Program Files\App\uninstall.exe", @"C:\Program Files\App\uninstall.exe")]
    [InlineData(@"%windir%\system32\SecurityHealthSystray.exe", @"C:\Windows\system32\SecurityHealthSystray.exe")]
    [InlineData(@"MsiExec.exe /X{1234}", @"MsiExec.exe")]
    [InlineData(@"rundll32.exe shell32.dll,Control_RunDLL", @"rundll32.exe")]
    [InlineData(@"C:\tools\run.cmd arg", @"C:\tools\run.cmd")]
    [InlineData(@"C:\a\b.exe,0", @"C:\a\b.exe")]
    [InlineData(@"""""", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Command_line_parsing(string? input, string? expected)
    {
        Assert.Equal(expected, CommandLineParser.ExtractExecutable(input, s => s.Replace("%windir%", @"C:\Windows")));
    }

    [Fact]
    public async Task Flags_uninstall_entry_when_uninstaller_and_folder_are_gone()
    {
        AddUninstall(RegHive.LocalMachine, Uninstall, "OldApp", "Old App", @"""C:\Program Files\OldApp\unins000.exe""", @"C:\Program Files\OldApp");
        var result = await Create().ScanAsync();

        var item = Assert.Single(result.Items);
        Assert.Equal(RegistryIssueKind.OrphanedUninstallEntry, Issue(item).Kind);
        Assert.Equal("Old App", item.Title);
        Assert.Equal($@"HKLM\{Uninstall}\OldApp", item.Detail);
        Assert.Contains("Uninstaller not found", item.Note);
    }

    [Fact]
    public async Task Keeps_uninstall_entries_that_are_valid_or_unjudgeable()
    {
        _fs.Files.Add(@"C:\Program Files\Good\unins000.exe");
        _fs.Dirs.Add(@"C:\Program Files\HasFolder");
        AddUninstall(RegHive.LocalMachine, Uninstall, "Good", "Good", @"C:\Program Files\Good\unins000.exe");
        AddUninstall(RegHive.LocalMachine, Uninstall, "FolderStillThere", "Folder", @"C:\Program Files\HasFolder\gone.exe", @"C:\Program Files\HasFolder");
        AddUninstall(RegHive.LocalMachine, Uninstall, "{MSI-GUID}", "Msi product", "MsiExec.exe /X{MSI-GUID}");
        AddUninstall(RegHive.LocalMachine, Uninstall, "MsiFlag", "Msi flagged", @"C:\gone\x.exe", msi: 1);
        AddUninstall(RegHive.LocalMachine, Uninstall, "SysComp", "System component", @"C:\gone\x.exe", systemComponent: 1);
        AddUninstall(RegHive.LocalMachine, Uninstall, "NoName", null, @"C:\gone\x.exe");
        AddUninstall(RegHive.LocalMachine, Uninstall, "Rundll", "Rundll", @"rundll32.exe C:\gone\x.dll,Uninstall");
        AddUninstall(RegHive.LocalMachine, Uninstall, "Relative", "Relative", @"uninstall.exe");
        AddUninstall(RegHive.LocalMachine, Uninstall, "OtherDrive", "On USB disk", @"Q:\Apps\X\unins000.exe");
        AddUninstall(RegHive.LocalMachine, Uninstall, "NoUninstall", "No uninstall string", null);

        var result = await Create().ScanAsync();

        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task Scans_32bit_and_per_user_uninstall_keys()
    {
        AddUninstall(RegHive.LocalMachine, Uninstall32, "Old32", "Old 32-bit", @"C:\Program Files (x86)\Old\u.exe");
        AddUninstall(RegHive.CurrentUser, Uninstall, "OldUser", "Old user app", @"C:\Users\u\AppData\Local\Old\u.exe");
        var result = await Create().ScanAsync();
        Assert.Equal(2, result.Items.Count);
    }

    [Fact]
    public async Task Flags_broken_run_entries_only()
    {
        _fs.Files.Add(@"C:\Apps\ok.exe");
        _fs.Files.Add(@"C:\Windows\System32\ctfmon.exe");
        _reg.AddValue(RegHive.CurrentUser, Run, "Broken", @"""C:\Apps\deleted.exe"" --tray");
        _reg.AddValue(RegHive.CurrentUser, Run, "Ok", @"C:\Apps\ok.exe -min");
        _reg.AddValue(RegHive.CurrentUser, Run, "Bare", "ctfmon.exe");
        _reg.AddValue(RegHive.CurrentUser, Run, "UnknownBare", "someapp.exe");
        _reg.AddValue(RegHive.CurrentUser, Run, "Rundll", @"rundll32.exe C:\gone.dll,Entry");
        _reg.AddValue(RegHive.CurrentUser, Run, "UsbDrive", @"Q:\tool.exe");

        var result = await Create().ScanAsync();

        var item = Assert.Single(result.Items);
        Assert.Equal("Broken", Issue(item).ValueName);
        Assert.Equal($@"HKCU\{Run}\Broken", item.Detail);
    }

    [Fact]
    public async Task Reports_mru_lists_with_counts()
    {
        _reg.AddValue(RegHive.CurrentUser, $@"{Explorer}\RecentDocs", "0", new byte[] { 1 });
        _reg.AddValue(RegHive.CurrentUser, $@"{Explorer}\RecentDocs", "MRUListEx", new byte[] { 1 });
        _reg.AddValue(RegHive.CurrentUser, $@"{Explorer}\RecentDocs\.txt", "0", new byte[] { 1 });
        _reg.AddValue(RegHive.CurrentUser, $@"{Explorer}\RunMRU", "a", "notepad\\1");
        _reg.AddKey(RegHive.CurrentUser, $@"{Explorer}\TypedPaths"); // empty → not reported

        var result = await Create().ScanAsync();

        Assert.Equal(2, result.Items.Count);
        Assert.Equal(3, result.Items.Single(i => i.Title == "Recent documents").Count);
    }

    [Fact]
    public async Task Scan_does_not_write_to_registry()
    {
        AddUninstall(RegHive.LocalMachine, Uninstall, "OldApp", "Old App", @"C:\gone\u.exe");
        _reg.AddValue(RegHive.CurrentUser, Run, "Broken", @"C:\gone\x.exe");
        _reg.AddValue(RegHive.CurrentUser, $@"{Explorer}\RunMRU", "a", "x");
        await Create().ScanAsync();
        Assert.Empty(_reg.Writes);
    }

    [Fact]
    public async Task Fix_backs_up_then_applies_each_kind()
    {
        AddUninstall(RegHive.LocalMachine, Uninstall, "OldApp", "Old App", @"C:\gone\u.exe");
        _reg.AddValue(RegHive.CurrentUser, Run, "Broken", @"C:\gone\x.exe");
        _reg.AddValue(RegHive.CurrentUser, Run, "Keep", @"C:\still\here.exe");
        _fs.Files.Add(@"C:\still\here.exe");
        _reg.AddValue(RegHive.CurrentUser, $@"{Explorer}\RecentDocs", "0", new byte[] { 1 });
        _reg.AddValue(RegHive.CurrentUser, $@"{Explorer}\RecentDocs\.txt", "0", new byte[] { 1 });
        var cleaner = Create();
        var items = (await cleaner.ScanAsync()).Items;
        Assert.Equal(3, items.Count);

        var guard = await Guard().PrepareAsync(RegistryCleaner.KeysToBackUp(items), "registry");
        // HKLM uninstall subkey + HKCU Run + RecentDocs → 3 exports, all before any change.
        Assert.Equal(3, _cmd.Calls.Count(c => c.Args[0] == "export"));
        Assert.Empty(_reg.Writes);

        var report = await cleaner.ApplyAsync(items, guard.Token!);

        Assert.Equal(3, report.ItemsApplied);
        Assert.False(_reg.KeyExists(RegHive.LocalMachine, $@"{Uninstall}\OldApp"));
        Assert.Null(_reg.GetValue(RegHive.CurrentUser, Run, "Broken"));
        Assert.NotNull(_reg.GetValue(RegHive.CurrentUser, Run, "Keep"));
        Assert.Empty(_reg.GetValueNames(RegHive.CurrentUser, $@"{Explorer}\RecentDocs\.txt"));
        Assert.True(_reg.KeyExists(RegHive.CurrentUser, $@"{Explorer}\RecentDocs\.txt"));
    }

    [Fact]
    public async Task Fix_refuses_items_not_covered_by_backup()
    {
        AddUninstall(RegHive.LocalMachine, Uninstall, "OldApp", "Old App", @"C:\gone\u.exe");
        _reg.AddValue(RegHive.CurrentUser, Run, "Broken", @"C:\gone\x.exe");
        var cleaner = Create();
        var items = (await cleaner.ScanAsync()).Items;
        var runOnly = items.Where(i => Issue(i).Kind == RegistryIssueKind.BrokenRunEntry);
        var guard = await Guard().PrepareAsync(RegistryCleaner.KeysToBackUp(runOnly), "partial");

        var report = await cleaner.ApplyAsync(items, guard.Token!);

        Assert.Equal(1, report.ItemsApplied);
        Assert.Equal(1, report.ItemsSkipped);
        Assert.True(_reg.KeyExists(RegHive.LocalMachine, $@"{Uninstall}\OldApp"));
        Assert.Contains(_log.Entries, e => e.Kind == LogKind.Skipped && e.Message.Contains("no backup"));
    }

    [Fact]
    public async Task Fix_requires_a_token()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => Create().ApplyAsync(Array.Empty<ScanItem>(), null!));
    }
}
