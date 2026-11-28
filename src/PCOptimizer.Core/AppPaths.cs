namespace PCOptimizer.Core;

/// <summary>Well-known locations, injectable so tests can point everything at a temp directory.</summary>
public sealed record KnownFolders(
    string LocalAppData,
    string Temp,
    string Windows,
    string ProgramData,
    string UserProfile,
    string ProgramFiles,
    string ProgramFilesX86,
    string Documents,
    string Desktop,
    string UserStartup,
    string CommonStartup)
{
    public static KnownFolders FromEnvironment()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new KnownFolders(
            LocalAppData: Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Temp: Path.GetTempPath(),
            Windows: Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            ProgramData: Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            UserProfile: userProfile,
            ProgramFiles: Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            ProgramFilesX86: Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Documents: Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Desktop: Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            UserStartup: Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            CommonStartup: Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup));
    }

    public string Downloads => Path.Combine(UserProfile, "Downloads");

    /// <summary>Locations that must never be deleted from, regardless of the allowlist.</summary>
    public IEnumerable<string> ForbiddenRoots()
    {
        yield return Path.Combine(Windows, "System32");
        yield return Path.Combine(Windows, "SysWOW64");
        yield return Path.Combine(Windows, "WinSxS");
        yield return ProgramFiles;
        yield return ProgramFilesX86;
        yield return Documents;
        yield return Desktop;
        yield return Downloads;
    }
}

public sealed record AppPaths(string Root)
{
    public static AppPaths Default() =>
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCOptimizer"));

    public string Backups => Path.Combine(Root, "Backups");
    public string Logs => Path.Combine(Root, "Logs");
    public string HistoryFile => Path.Combine(Root, "history.json");
}
