using System.Text.RegularExpressions;
using PCOptimizer.Core.Abstractions;

namespace PCOptimizer.Core.Safety;

/// <summary>
/// Decides whether a file or directory may be deleted. A path is allowed only when it is strictly inside one of the
/// allowed roots, is not inside any forbidden root, and no path component from the matched root down to the target
/// is a reparse point (junction / symlink).
/// Root patterns may contain whole-segment wildcards such as <c>C:\Users\a\AppData\Local\Google\Chrome\User Data\*\Cache</c>
/// or <c>...\Profile *</c>; '*' never crosses a path separator.
/// </summary>
public sealed class PathAllowlist
{
    private readonly IFileSystem _fileSystem;
    private readonly List<Regex[]> _roots = new();
    private readonly List<string> _forbidden = new();

    public PathAllowlist(IFileSystem fileSystem, IEnumerable<string> allowedRootPatterns, IEnumerable<string> forbiddenRoots)
    {
        _fileSystem = fileSystem;

        foreach (var pattern in allowedRootPatterns)
        {
            if (string.IsNullOrWhiteSpace(pattern))
                continue;
            var segments = SplitSegments(pattern);
            if (segments.Length < 2 || segments.Any(s => s is "." or ".." || s.Length == 0))
                throw new ArgumentException($"Invalid allowlist root pattern: '{pattern}'", nameof(allowedRootPatterns));
            if (segments[0].Contains('*'))
                throw new ArgumentException($"Drive segment may not be a wildcard: '{pattern}'", nameof(allowedRootPatterns));
            _roots.Add(segments.Select(SegmentToRegex).ToArray());
        }

        foreach (var root in forbiddenRoots)
        {
            if (!string.IsNullOrWhiteSpace(root))
                _forbidden.Add(Normalize(root));
        }
    }

    public IReadOnlyList<string> ForbiddenRoots => _forbidden;

    public bool IsAllowed(string path) => IsAllowed(path, out _);

    public bool IsAllowed(string path, out string reason)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            reason = "empty path";
            return false;
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
        {
            reason = "UNC and device paths are not allowed";
            return false;
        }

        string full;
        try
        {
            if (!Path.IsPathFullyQualified(path))
            {
                reason = "path must be fully qualified";
                return false;
            }
            full = Normalize(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            reason = "invalid path";
            return false;
        }

        // Alternate data streams ("file.txt:stream") or other colons beyond the drive letter.
        if (full.IndexOf(':', 2) >= 0)
        {
            reason = "alternate data streams are not allowed";
            return false;
        }

        foreach (var forbidden in _forbidden)
        {
            if (IsSameOrUnder(full, forbidden))
            {
                reason = $"inside protected location {forbidden}";
                return false;
            }
        }

        var segments = SplitSegments(full);
        var matchedDepth = -1;
        foreach (var root in _roots)
        {
            if (segments.Length <= root.Length)
                continue; // must be strictly inside the root, never the root itself

            var match = true;
            for (var i = 0; i < root.Length; i++)
            {
                if (!root[i].IsMatch(segments[i]))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                matchedDepth = root.Length;
                break;
            }
        }

        if (matchedDepth < 0)
        {
            reason = "not inside an allowed cache location";
            return false;
        }

        // Reject if the matched root itself or anything between it and the target is a reparse point.
        for (var depth = matchedDepth; depth <= segments.Length; depth++)
        {
            var prefix = JoinSegments(segments, depth);
            if (_fileSystem.IsReparsePoint(prefix))
            {
                reason = $"reparse point (junction/symlink) at {prefix}";
                return false;
            }
        }

        reason = string.Empty;
        return true;
    }

    private static string Normalize(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static string[] SplitSegments(string path) =>
        path.Replace('/', '\\').TrimEnd('\\').Split('\\');

    private static string JoinSegments(string[] segments, int count)
    {
        var joined = string.Join('\\', segments, 0, count);
        return count == 1 ? joined + "\\" : joined;
    }

    private static bool IsSameOrUnder(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);

    private static Regex SegmentToRegex(string segment)
    {
        var escaped = Regex.Escape(segment).Replace(@"\*", @"[^\\]*");
        return new Regex("^" + escaped + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
