using PCOptimizer.Core.Abstractions;

namespace PCOptimizer.Core.Platform;

public sealed class WindowsFileSystem : IFileSystem
{
    public bool DirectoryExists(string path) => Directory.Exists(path);

    public bool FileExists(string path) => File.Exists(path);

    public bool IsReparsePoint(string path)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path))
                return false;
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch
        {
            return true; // fail safe
        }
    }

    public IEnumerable<string> EnumerateDirectories(string path)
    {
        DirectoryInfo[] dirs;
        try
        {
            dirs = new DirectoryInfo(path).GetDirectories();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            yield break;
        }

        foreach (var dir in dirs)
        {
            if (!dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                yield return dir.FullName;
        }
    }

    public IEnumerable<FileEntry> EnumerateFiles(string path, string searchPattern, bool recursive)
    {
        var pending = new Stack<string>();
        pending.Push(path);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            FileInfo[] files;
            DirectoryInfo[] subDirs;
            try
            {
                var info = new DirectoryInfo(current);
                files = info.GetFiles(searchPattern);
                subDirs = recursive ? info.GetDirectories() : Array.Empty<DirectoryInfo>();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                continue;
            }

            foreach (var file in files)
            {
                if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                long length;
                DateTime lastWrite;
                try
                {
                    length = file.Length;
                    lastWrite = file.LastWriteTimeUtc;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                yield return new FileEntry(file.FullName, length, lastWrite);
            }

            foreach (var dir in subDirs)
            {
                if (!dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    pending.Push(dir.FullName);
            }
        }
    }

    public long GetFileLength(string path) => new FileInfo(path).Length;

    public void DeleteFile(string path)
    {
        var attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Refusing to delete a reparse point.");
        if (attributes.HasFlag(FileAttributes.ReadOnly))
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        File.Delete(path);
    }

    public bool DeleteEmptyDirectory(string path)
    {
        var info = new DirectoryInfo(path);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return false;
        if (info.EnumerateFileSystemInfos().Any())
            return false;
        info.Delete(recursive: false);
        return true;
    }
}
