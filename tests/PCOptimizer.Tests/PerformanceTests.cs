using PCOptimizer.Core;
using PCOptimizer.Core.Abstractions;
using PCOptimizer.Core.Performance;
using PCOptimizer.Core.Platform;
using PCOptimizer.Core.Safety;
using PCOptimizer.Tests.Fakes;

namespace PCOptimizer.Tests;

public sealed class PerformanceTests : IDisposable
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
    private readonly TempDir _tmp = new();
    private readonly FakeRegistry _reg = new();
    private readonly FakeClock _clock = new();
    private readonly FakeLog _log = new();
    private readonly FakeCommandRunner _cmd = new();
    private readonly FakeRestorePoint _rp = new();

    public void Dispose() => _tmp.Dispose();

    private KnownFolders Folders() => new(
        LocalAppData: _tmp.Root, Temp: _tmp.Root, Windows: _tmp.Root, ProgramData: _tmp.Root, UserProfile: _tmp.Root,
        ProgramFiles: _tmp.Root, ProgramFilesX86: _tmp.Root, Documents: _tmp.Root, Desktop: _tmp.Root,
        UserStartup: _tmp.CreateDir("Startup"), CommonStartup: _tmp.CreateDir("CommonStartup"));

    private StartupManager Manager() => new(_reg, new WindowsFileSystem(), Folders(), _clock, _log);

    private RegistryChangeGuard Guard() =>
        new(_reg, _cmd, _rp, _log, _clock, _tmp.Path("Backups"), @"C:\Windows\System32\reg.exe");

    [Fact]
    public async Task Startup_scan_reads_run_keys_folders_and_approval_state()
    {
        _reg.AddValue(RegHive.CurrentUser, Run, "Spotify", @"""C:\Users\a\Spotify.exe"" /minimized");
        _reg.AddValue(RegHive.CurrentUser, Run, "", "default value is ignored");
        _reg.AddValue(RegHive.LocalMachine, Run, "SecurityHealth", @"%windir%\system32\SecurityHealthSystray.exe");
        _reg.AddValue(RegHive.CurrentUser, Approved + @"\Run", "Spotify", new byte[] { 3, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8 });
        _tmp.CreateFile(@"Startup\Notes.lnk");
        _tmp.CreateFile(@"Startup\desktop.ini");

        var entries = await Manager().ScanAsync();

        Assert.Equal(3, entries.Count);
        Assert.False(entries.Single(e => e.Name == "Spotify").Enabled);
        Assert.True(entries.Single(e => e.Name == "SecurityHealth").Enabled);
        var notes = entries.Single(e => e.Name == "Notes");
        Assert.Equal(StartupSource.UserStartupFolder, notes.Source);
        Assert.Equal("Notes.lnk", notes.ApprovedValueName);
        Assert.Equal(Approved + @"\StartupFolder", notes.ApprovedKey.Path);
    }

    [Fact]
    public async Task Disabling_writes_StartupApproved_and_keeps_run_entry()
    {
        _reg.AddValue(RegHive.CurrentUser, Run, "Teams", @"C:\Teams.exe");
        var manager = Manager();
        var entry = (await manager.ScanAsync()).Single();
        var changes = new[] { new StartupChange(entry, Enable: false) };
        var guard = await Guard().PrepareAsync(StartupManager.KeysToBackUp(changes), "startup");

        var report = await manager.ApplyAsync(changes, guard.Token!);

        Assert.Equal(1, report.ItemsApplied);
        Assert.Equal(@"C:\Teams.exe", _reg.GetValue(RegHive.CurrentUser, Run, "Teams"));
        var data = (byte[])_reg.GetValue(RegHive.CurrentUser, Approved + @"\Run", "Teams")!;
        Assert.Equal(12, data.Length);
        Assert.Equal(0x03, data[0]);
        Assert.Equal(_clock.UtcNow.ToFileTimeUtc(), BitConverter.ToInt64(data, 4));
        Assert.DoesNotContain(_reg.Writes, w => w.StartsWith("DEL"));

        var rescanned = (await manager.ScanAsync()).Single();
        Assert.False(rescanned.Enabled);

        await manager.ApplyAsync(new[] { new StartupChange(rescanned, true) }, guard.Token!);
        Assert.True((await manager.ScanAsync()).Single().Enabled);
    }

    [Fact]
    public async Task Startup_change_without_matching_backup_is_refused()
    {
        _reg.AddValue(RegHive.CurrentUser, Run, "Teams", @"C:\Teams.exe");
        var manager = Manager();
        var entry = (await manager.ScanAsync()).Single();
        var unrelated = await Guard().PrepareAsync(new[] { new RegistryKeyRef(RegHive.LocalMachine, @"Software\Other") }, "x");

        var report = await manager.ApplyAsync(new[] { new StartupChange(entry, false) }, unrelated.Token!);

        Assert.Equal(0, report.ItemsApplied);
        Assert.Equal(1, report.ItemsSkipped);
        Assert.Empty(_reg.Writes);
    }

    [Theory]
    [InlineData(new byte[] { 2, 0, 0, 0 }, true)]
    [InlineData(new byte[] { 6, 0, 0, 0 }, true)]
    [InlineData(new byte[] { 3, 0, 0, 0 }, false)]
    [InlineData(new byte[] { 7, 0, 0, 0 }, false)]
    public async Task Approval_byte_parity_decides_state(byte[] value, bool enabled)
    {
        _reg.AddValue(RegHive.CurrentUser, Run, "App", "C:\\a.exe");
        _reg.AddValue(RegHive.CurrentUser, Approved + @"\Run", "App", value);
        Assert.Equal(enabled, (await Manager().ScanAsync()).Single().Enabled);
    }

    [Fact]
    public void Encode_enabled_is_02_followed_by_zeros()
    {
        Assert.Equal(new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, StartupManager.Encode(true, DateTime.UtcNow));
    }

    [Fact]
    public void Powercfg_list_is_parsed_including_active_marker()
    {
        const string output = """

            Existing Power Schemes (* Active)
            -----------------------------------
            Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced) *
            Power Scheme GUID: 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c  (High performance)
            Power Scheme GUID: a1841308-3541-4fab-bc81-f71556f20b4a  (Power saver)
            """;

        var plans = PowerPlanService.Parse(output.Replace("\n", "\r\n"));

        Assert.Equal(3, plans.Count);
        Assert.True(plans.Single(p => p.Id == PowerPlanService.Balanced).IsActive);
        Assert.False(plans.Single(p => p.Id == PowerPlanService.HighPerformance).IsActive);
        Assert.Equal("High performance", plans.Single(p => p.Id == PowerPlanService.HighPerformance).Name);
    }

    [Fact]
    public void Powercfg_parsing_works_for_localized_output()
    {
        var plans = PowerPlanService.Parse("GUID du mode de gestion de l'alimentation : 381b4222-f694-41f0-9685-ff5bb260df2e  (Utilisation normale) *");
        Assert.Single(plans);
        Assert.True(plans[0].IsActive);
    }

    [Fact]
    public async Task SetActive_calls_powercfg_and_reports_errors()
    {
        var service = new PowerPlanService(_cmd, "powercfg.exe", _log);
        Assert.Null(await service.SetActiveAsync(PowerPlanService.HighPerformance));
        Assert.Equal(new[] { "/setactive", PowerPlanService.HighPerformance.ToString() }, _cmd.Calls.Single().Args);

        _cmd.Handler = (_, _) => new CommandResult(1, "", "Invalid Parameters");
        Assert.Equal("Invalid Parameters", await service.SetActiveAsync(PowerPlanService.HighPerformance));
    }

    [Fact]
    public async Task Guard_exports_existing_keys_and_writes_delete_file_for_missing_keys()
    {
        _reg.AddKey(RegHive.CurrentUser, @"Software\Exists");
        var guard = Guard();

        var result = await guard.PrepareAsync(new[]
        {
            new RegistryKeyRef(RegHive.CurrentUser, @"Software\Exists"),
            new RegistryKeyRef(RegHive.CurrentUser, @"Software\Exists\Child"), // collapsed into its parent
            new RegistryKeyRef(RegHive.LocalMachine, @"Software\Missing"),
        }, "test");

        Assert.True(result.BackupSucceeded);
        Assert.True(result.RestorePointCreated);
        Assert.Equal(1, _rp.Calls);
        var export = _cmd.Calls.Single();
        Assert.EndsWith("reg.exe", export.Exe);
        Assert.Equal("export", export.Args[0]);
        Assert.Equal(@"HKCU\Software\Exists", export.Args[1]);
        var deleteFile = Directory.GetFiles(result.Token!.Folder, "*Missing*.reg").Single();
        Assert.Contains(@"[-HKEY_LOCAL_MACHINE\Software\Missing]", File.ReadAllText(deleteFile));
        Assert.True(File.Exists(Path.Combine(result.Token.Folder, "manifest.txt")));
        Assert.True(result.Token.Covers(new RegistryKeyRef(RegHive.CurrentUser, @"Software\Exists\Child\Deeper")));
        Assert.False(result.Token.Covers(new RegistryKeyRef(RegHive.CurrentUser, @"Software\ExistsNot")));
    }

    [Fact]
    public async Task Guard_aborts_when_export_fails()
    {
        _reg.AddKey(RegHive.CurrentUser, @"Software\Exists");
        _cmd.Handler = (_, _) => new CommandResult(1, "", "ERROR: Access is denied.");

        var result = await Guard().PrepareAsync(new[] { new RegistryKeyRef(RegHive.CurrentUser, @"Software\Exists") }, "test");

        Assert.False(result.BackupSucceeded);
        Assert.Null(result.Token);
        Assert.Contains("Access is denied", result.BackupError);
        Assert.Equal(0, _rp.Calls);
    }

    [Fact]
    public async Task Guard_reports_restore_point_failure_but_still_returns_backup()
    {
        _rp.Succeed = false;
        var result = await Guard().PrepareAsync(new[] { new RegistryKeyRef(RegHive.CurrentUser, @"Software\Missing") }, "test");

        Assert.True(result.BackupSucceeded);
        Assert.False(result.RestorePointCreated);
        Assert.False(result.Token!.RestorePointCreated);
        Assert.NotNull(result.RestorePointError);
    }

    [Fact]
    public async Task Guard_restore_runs_reg_import()
    {
        await Guard().RestoreAsync(@"C:\backup\001.reg");
        Assert.Equal(new[] { "import", @"C:\backup\001.reg", "/reg:64" }, _cmd.Calls.Single().Args);
    }
}
