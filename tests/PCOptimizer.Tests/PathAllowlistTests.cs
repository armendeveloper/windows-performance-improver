using System.Diagnostics;
using PCOptimizer.Core.Logging;
using PCOptimizer.Core.Platform;
using PCOptimizer.Core.Safety;
using PCOptimizer.Tests.Fakes;

namespace PCOptimizer.Tests;

public sealed class PathAllowlistTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly WindowsFileSystem _fs = new();

    public void Dispose() => _tmp.Dispose();

    private PathAllowlist Create(params string[] roots) =>
        new(_fs, roots, new[] { @"C:\Windows\System32", @"C:\Windows\WinSxS", @"C:\Program Files", _tmp.Path("Documents") });

    [Fact]
    public void Allows_file_strictly_inside_root()
    {
        var root = _tmp.CreateDir("cache");
        var file = _tmp.CreateFile(@"cache\sub\a.tmp");
        Assert.True(Create(root).IsAllowed(file));
    }

    [Fact]
    public void Rejects_the_root_itself()
    {
        var root = _tmp.CreateDir("cache");
        Assert.False(Create(root).IsAllowed(root));
        Assert.False(Create(root).IsAllowed(root + "\\"));
    }

    [Fact]
    public void Rejects_path_outside_root()
    {
        var root = _tmp.CreateDir("cache");
        var other = _tmp.CreateFile(@"other\a.tmp");
        Assert.False(Create(root).IsAllowed(other));
    }

    [Fact]
    public void Rejects_sibling_with_common_prefix()
    {
        var root = _tmp.CreateDir("cache");
        var sibling = _tmp.CreateFile(@"cache2\a.tmp");
        Assert.False(Create(root).IsAllowed(sibling));
    }

    [Theory]
    [InlineData(@"cache\..\secret.txt")]
    [InlineData(@"cache\sub\..\..\secret.txt")]
    [InlineData(@"cache\.\..\secret.txt")]
    public void Rejects_traversal_out_of_root(string relative)
    {
        var root = _tmp.CreateDir("cache");
        _tmp.CreateFile("secret.txt");
        Assert.False(Create(root).IsAllowed(_tmp.Root + "\\" + relative, out var reason));
        Assert.NotEmpty(reason);
    }

    [Fact]
    public void Allows_traversal_that_stays_inside_root()
    {
        var root = _tmp.CreateDir("cache");
        var file = _tmp.CreateFile(@"cache\b.tmp");
        Assert.True(Create(root).IsAllowed(root + @"\sub\..\b.tmp"));
        Assert.True(File.Exists(file));
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\kernel32.dll")]
    [InlineData(@"C:\Windows\System32\drivers\etc\hosts")]
    [InlineData(@"C:\WINDOWS\SYSTEM32\config\SAM")]
    [InlineData(@"C:\Windows\WinSxS\x.dll")]
    [InlineData(@"C:\Program Files\App\app.exe")]
    public void Rejects_protected_locations_even_if_a_root_covers_them(string path)
    {
        // A dangerously broad root must still not allow protected locations.
        var allowlist = Create(@"C:\Windows", @"C:\Program Files");
        Assert.False(allowlist.IsAllowed(path, out var reason));
        Assert.Contains("protected", reason);
    }

    [Fact]
    public void Rejects_system32_via_traversal_from_allowed_root()
    {
        var allowlist = Create(@"C:\Windows\Temp");
        Assert.False(allowlist.IsAllowed(@"C:\Windows\Temp\..\System32\kernel32.dll"));
    }

    [Fact]
    public void Rejects_user_documents_inside_allowed_root()
    {
        // Documents was configured as forbidden; even an overlapping root may not reach it.
        var allowlist = Create(_tmp.Root);
        Assert.False(allowlist.IsAllowed(_tmp.Path("Documents", "cv.docx")));
    }

    [Theory]
    [InlineData(@"\\server\share\cache\a.tmp")]
    [InlineData(@"\\?\C:\cache\a.tmp")]
    [InlineData(@"\\.\C:\cache\a.tmp")]
    [InlineData(@"cache\a.tmp")]
    [InlineData("")]
    [InlineData("   ")]
    public void Rejects_unc_device_relative_and_empty_paths(string path)
    {
        var allowlist = Create(@"C:\cache");
        Assert.False(allowlist.IsAllowed(path));
    }

    [Fact]
    public void Rejects_alternate_data_stream()
    {
        var root = _tmp.CreateDir("cache");
        var file = _tmp.CreateFile(@"cache\a.tmp");
        Assert.False(Create(root).IsAllowed(file + ":hidden"));
    }

    [Fact]
    public void Rejects_paths_through_a_junction_inside_root()
    {
        var root = _tmp.CreateDir("cache");
        var target = _tmp.CreateDir("precious");
        var preciousFile = _tmp.CreateFile(@"precious\photo.jpg");
        var junction = Path.Combine(root, "link");
        CreateJunction(junction, target);

        var allowlist = Create(root);
        Assert.False(allowlist.IsAllowed(Path.Combine(junction, "photo.jpg"), out var reason));
        Assert.Contains("reparse", reason);
        Assert.False(allowlist.IsAllowed(junction));
        Assert.True(File.Exists(preciousFile));
    }

    [Fact]
    public void Rejects_when_the_root_itself_is_a_junction()
    {
        var target = _tmp.CreateDir("precious");
        _tmp.CreateFile(@"precious\photo.jpg");
        var junctionRoot = _tmp.Path("cache");
        CreateJunction(junctionRoot, target);

        Assert.False(Create(junctionRoot).IsAllowed(Path.Combine(junctionRoot, "photo.jpg")));
    }

    [Fact]
    public void Wildcard_segment_matches_single_profile_directory()
    {
        var pattern = _tmp.Path("User Data", "*", "Cache");
        var allowlist = Create(pattern);

        Assert.True(allowlist.IsAllowed(_tmp.Path("User Data", "Default", "Cache", "f_0001")));
        Assert.True(allowlist.IsAllowed(_tmp.Path("User Data", "Profile 2", "Cache", "Cache_Data", "data_1")));
        // Wildcard never crosses a separator and the rest of the profile is off limits.
        Assert.False(allowlist.IsAllowed(_tmp.Path("User Data", "Default", "Login Data")));
        Assert.False(allowlist.IsAllowed(_tmp.Path("User Data", "Default", "Sub", "Cache", "x")));
        Assert.False(allowlist.IsAllowed(_tmp.Path("User Data", "Default", "Cache")));
    }

    [Fact]
    public void Prefix_wildcard_segment()
    {
        var allowlist = Create(_tmp.Path("Explorer", "thumbcache_*.db"));
        // A file pattern root is a directory-style root: files must be beneath it, so it never matches the file itself.
        Assert.False(allowlist.IsAllowed(_tmp.Path("Explorer", "thumbcache_32.db")));
    }

    [Fact]
    public void Matching_is_case_insensitive()
    {
        var root = _tmp.CreateDir("Cache");
        _tmp.CreateFile(@"Cache\a.tmp");
        Assert.True(Create(root).IsAllowed(root.ToUpperInvariant() + @"\A.TMP"));
    }

    [Theory]
    [InlineData(@"C:")]
    [InlineData(@"*\Temp")]
    [InlineData(@"C:\cache\..\x")]
    public void Constructor_rejects_dangerous_root_patterns(string pattern)
    {
        Assert.Throws<ArgumentException>(() => Create(pattern));
    }

    [Fact]
    public void Deleter_never_deletes_rejected_paths_and_logs_them()
    {
        var root = _tmp.CreateDir("cache");
        var outside = _tmp.CreateFile("keep.txt");
        var inside = _tmp.CreateFile(@"cache\junk.tmp", 100);
        var log = new FakeLog();
        var deleter = new SafeFileDeleter(_fs, Create(root), log);

        var rejected = deleter.TryDeleteFile(outside, "Test");
        var deleted = deleter.TryDeleteFile(inside, "Test");

        Assert.Equal(DeleteStatus.Rejected, rejected.Status);
        Assert.True(File.Exists(outside));
        Assert.Equal(DeleteStatus.Deleted, deleted.Status);
        Assert.Equal(100, deleted.BytesFreed);
        Assert.False(File.Exists(inside));
        Assert.Contains(log.Entries, e => e.Kind == Core.Abstractions.LogKind.Skipped && e.Message.Contains("keep.txt"));
        Assert.Contains(log.Entries, e => e.Kind == Core.Abstractions.LogKind.Applied && e.Message.Contains("junk.tmp"));
    }

    [Fact]
    public void Deleter_skips_locked_files_without_retrying()
    {
        var root = _tmp.CreateDir("cache");
        var locked = _tmp.CreateFile(@"cache\locked.tmp");
        var deleter = new SafeFileDeleter(_fs, Create(root), new FakeLog());

        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var outcome = deleter.TryDeleteFile(locked, "Test");
            Assert.Equal(DeleteStatus.InUse, outcome.Status);
        }

        Assert.True(File.Exists(locked));
    }

    [Fact]
    public void Deleter_removes_read_only_file_inside_root()
    {
        var root = _tmp.CreateDir("cache");
        var file = _tmp.CreateFile(@"cache\ro.tmp");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        var deleter = new SafeFileDeleter(_fs, Create(root), new FakeLog());

        Assert.Equal(DeleteStatus.Deleted, deleter.TryDeleteFile(file, "Test").Status);
    }

    [Fact]
    public void Deleter_does_not_remove_root_or_non_empty_directories()
    {
        var root = _tmp.CreateDir("cache");
        var empty = _tmp.CreateDir(@"cache\empty");
        _tmp.CreateFile(@"cache\full\a.tmp");
        var deleter = new SafeFileDeleter(_fs, Create(root), new FakeLog());

        Assert.False(deleter.TryDeleteEmptyDirectory(root, "Test"));
        Assert.False(deleter.TryDeleteEmptyDirectory(_tmp.Path("cache", "full"), "Test"));
        Assert.True(deleter.TryDeleteEmptyDirectory(empty, "Test"));
        Assert.True(Directory.Exists(root));
    }

    [Fact]
    public void FileActionLog_writes_buffered_lines_on_flush()
    {
        var dir = _tmp.Path("logs");
        var clock = new FakeClock();
        var log = new FileActionLog(dir, clock);
        log.Write(Core.Abstractions.LogKind.Applied, "Cache", "deleted x");
        Assert.False(File.Exists(log.CurrentLogFile));
        log.Flush();
        var text = File.ReadAllText(log.CurrentLogFile);
        Assert.Contains("[APPLIED] Cache: deleted x", text);
    }

    private static void CreateJunction(string link, string target)
    {
        var psi = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("mklink");
        psi.ArgumentList.Add("/J");
        psi.ArgumentList.Add(link);
        psi.ArgumentList.Add(target);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, "mklink /J failed: " + p.StandardError.ReadToEnd());
        Assert.True(new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint));
    }
}
