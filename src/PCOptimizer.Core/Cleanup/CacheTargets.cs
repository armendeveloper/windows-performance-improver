using PCOptimizer.Core.Abstractions;
using PCOptimizer.Core.Models;
using PCOptimizer.Core.Safety;

namespace PCOptimizer.Core.Cleanup;

/// <summary>A hardcoded cache location the app is allowed to clean.</summary>
/// <param name="RootPatterns">Directory roots (may contain whole-segment '*' wildcards). These are also the deletion allowlist.</param>
/// <param name="FilePattern">File name filter applied inside the roots.</param>
/// <param name="MinAge">Only files whose last write is older than this are cleaned.</param>
/// <param name="BlockingProcesses">If any of these processes is running the target is skipped.</param>
/// <param name="ServiceToStop">Windows service stopped while cleaning, restarted afterwards if it was running.</param>
public sealed record CacheTarget(
    string Id,
    string Name,
    string Description,
    IReadOnlyList<string> RootPatterns,
    string FilePattern,
    bool Recursive,
    TimeSpan MinAge,
    IReadOnlyList<string> BlockingProcesses,
    string? ServiceToStop,
    RiskLevel Risk,
    bool RemoveEmptyFolders = true);

public static class CacheTargets
{
    public static IReadOnlyList<CacheTarget> All(KnownFolders f)
    {
        var none = Array.Empty<string>();
        var local = f.LocalAppData;

        return new List<CacheTarget>
        {
            new("user-temp", "User temp files", "Files in %TEMP% older than 24 hours",
                new[] { f.Temp }, "*", true, TimeSpan.FromHours(24), none, null, RiskLevel.Low),

            new("windows-temp", "Windows temp files", @"Files in C:\Windows\Temp older than 24 hours",
                new[] { Path.Combine(f.Windows, "Temp") }, "*", true, TimeSpan.FromHours(24), none, null, RiskLevel.Low),

            new("thumbnail-cache", "Thumbnail cache", "Explorer thumbcache_*.db (rebuilt automatically; files in use are skipped)",
                new[] { Path.Combine(local, "Microsoft", "Windows", "Explorer") }, "thumbcache_*.db", false, TimeSpan.Zero, none, null, RiskLevel.Low,
                RemoveEmptyFolders: false),

            new("chrome-cache", "Google Chrome cache", "Cache, Code Cache and GPUCache for every Chrome profile",
                BrowserRoots(Path.Combine(local, "Google", "Chrome", "User Data")), "*", true, TimeSpan.Zero, new[] { "chrome" }, null, RiskLevel.Low),

            new("edge-cache", "Microsoft Edge cache", "Cache, Code Cache and GPUCache for every Edge profile",
                BrowserRoots(Path.Combine(local, "Microsoft", "Edge", "User Data")), "*", true, TimeSpan.Zero, new[] { "msedge" }, null, RiskLevel.Low),

            new("firefox-cache", "Mozilla Firefox cache", "cache2 folder for every Firefox profile",
                new[] { Path.Combine(local, "Mozilla", "Firefox", "Profiles", "*", "cache2") }, "*", true, TimeSpan.Zero, new[] { "firefox" }, null, RiskLevel.Low),

            new("windows-update-cache", "Windows Update download cache", "SoftwareDistribution\\Download (Windows Update service is stopped while cleaning, then restarted)",
                new[] { Path.Combine(f.Windows, "SoftwareDistribution", "Download") }, "*", true, TimeSpan.Zero, none, "wuauserv", RiskLevel.Medium),

            new("error-reports", "Windows Error Reporting files", "Archived and queued crash reports",
                new[]
                {
                    Path.Combine(f.ProgramData, "Microsoft", "Windows", "WER", "ReportArchive"),
                    Path.Combine(f.ProgramData, "Microsoft", "Windows", "WER", "ReportQueue"),
                    Path.Combine(local, "Microsoft", "Windows", "WER", "ReportArchive"),
                    Path.Combine(local, "Microsoft", "Windows", "WER", "ReportQueue"),
                },
                "*", true, TimeSpan.Zero, none, null, RiskLevel.Low),

            new("directx-shader-cache", "DirectX shader cache", "D3DSCache (rebuilt by games and apps when needed)",
                new[] { Path.Combine(local, "D3DSCache") }, "*", true, TimeSpan.Zero, none, null, RiskLevel.Low),
        };
    }

    private static string[] BrowserRoots(string userData) => new[]
    {
        Path.Combine(userData, "*", "Cache"),
        Path.Combine(userData, "*", "Code Cache"),
        Path.Combine(userData, "*", "GPUCache"),
    };

    /// <summary>The deletion allowlist is exactly the union of every target's roots.</summary>
    public static PathAllowlist CreateAllowlist(IFileSystem fileSystem, KnownFolders folders) =>
        new(fileSystem, All(folders).SelectMany(t => t.RootPatterns), folders.ForbiddenRoots());
}
