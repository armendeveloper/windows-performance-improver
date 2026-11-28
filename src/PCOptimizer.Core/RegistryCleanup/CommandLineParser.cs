namespace PCOptimizer.Core.RegistryCleanup;

public static class CommandLineParser
{
    private static readonly string[] Extensions = { ".exe", ".com", ".bat", ".cmd" };

    /// <summary>
    /// Extracts the executable from a command line such as <c>"C:\A B\x.exe" /arg</c>, <c>C:\A B\x.exe /arg</c>
    /// or <c>%windir%\x.exe</c>. Environment variables are expanded. Returns null when nothing sensible can be extracted.
    /// </summary>
    public static string? ExtractExecutable(string? commandLine, Func<string, string>? expand = null)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return null;

        expand ??= Environment.ExpandEnvironmentVariables;
        var cmd = expand(commandLine.Trim());

        if (cmd.StartsWith('"'))
        {
            var end = cmd.IndexOf('"', 1);
            if (end <= 1)
                return null;
            return cmd[1..end].Trim();
        }

        // Unquoted: the executable ends at the first known extension followed by end-of-string, space or comma.
        foreach (var ext in Extensions)
        {
            var index = 0;
            while ((index = cmd.IndexOf(ext, index, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                var after = index + ext.Length;
                if (after == cmd.Length || cmd[after] == ' ' || cmd[after] == ',')
                    return cmd[..after].Trim();
                index = after;
            }
        }

        // No known extension: first whitespace-delimited token.
        var space = cmd.IndexOf(' ');
        return space < 0 ? cmd : cmd[..space];
    }
}
