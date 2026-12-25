using System.IO.Compression;

namespace MacRunner.Core;

/// <summary>Packs a project folder for the trip between machines, leaving out what each side rebuilds for itself.</summary>
public static class FolderZip
{
    // The zip format cannot hold a time outside these years.
    private static readonly DateTime EarliestTime = new(1980, 1, 1), LatestTime = new(2107, 12, 31);
    private const int UnixModeShift = 16;

    /// <summary>Folder names never sent: build output, package caches and version-control data.</summary>
    public static readonly IReadOnlySet<string> SkippedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", "bin", "obj", "node_modules", "DerivedData", ".build", "build", "Pods", "xcuserdata", ".swiftpm",
    };

    /// <summary>
    /// Folder names left out of a backup: only what a build or a package restore brings back. Version-control data
    /// and editor settings stay in, and so does anything merely named "build".
    /// </summary>
    public static readonly IReadOnlySet<string> RebuiltFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".vs", "bin", "obj", "node_modules", "DerivedData", ".build", "Pods",
    };

    /// <summary>Nothing left out.</summary>
    public static readonly IReadOnlySet<string> NoFolders = new HashSet<string>();

    /// <summary>Writes the folder to the stream as a zip and returns how many files went in.</summary>
    /// <param name="skipped">Folder names to leave out; <see cref="SkippedFolders"/> when not given.</param>
    /// <param name="leftOut">When given, receives the path of every folder that was left out, relative to the folder.</param>
    public static int Create(string folder, Stream destination, IReadOnlySet<string>? skipped = null, ICollection<string>? leftOut = null)
    {
        string root = Path.GetFullPath(folder);
        if (!Directory.Exists(root)) throw new InvalidRequestException("The folder " + root + " does not exist.");

        int count = 0;
        using var zip = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var (path, isFolder) in Entries(root, root, skipped ?? SkippedFolders, leftOut))
        {
            string name = Path.GetRelativePath(root, path).Replace('\\', '/');
            // Folders are written too, so empty ones survive: git, for one, needs its empty folders to exist.
            if (isFolder) { zip.CreateEntry(name + "/"); continue; }
            AddFile(zip, path, name);
            count++;
        }
        return count;
    }

    private static void AddFile(ZipArchive zip, string path, string name)
    {
        // Opened for sharing, so a file another program holds open is still copied instead of stopping the whole trip.
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
        var written = File.GetLastWriteTime(path);
        entry.LastWriteTime = written < EarliestTime ? EarliestTime : written > LatestTime ? LatestTime : written;
        // Keeps the executable bit of a script that comes from a Mac or Linux machine.
        if (!OperatingSystem.IsWindows()) entry.ExternalAttributes = (int)File.GetUnixFileMode(path) << UnixModeShift;
        using var target = entry.Open();
        source.CopyTo(target);
    }

    private static IEnumerable<(string Path, bool IsFolder)> Entries(string root, string folder, IReadOnlySet<string> skipped, ICollection<string>? leftOut)
    {
        foreach (string file in Directory.EnumerateFiles(folder))
            if (!Path.GetFileName(file).Equals(".DS_Store", StringComparison.Ordinal)) yield return (file, false);
        foreach (string child in Directory.EnumerateDirectories(folder))
        {
            if (skipped.Contains(Path.GetFileName(child)))
            {
                leftOut?.Add(Path.GetRelativePath(root, child).Replace('\\', '/'));
                continue;
            }
            // A link could lead outside the project.
            if (new DirectoryInfo(child).LinkTarget is not null) continue;
            yield return (child, true);
            foreach (var entry in Entries(root, child, skipped, leftOut)) yield return entry;
        }
    }

    /// <summary>Unpacks a zip into the folder, overwriting files of the same name, and returns how many files came out.</summary>
    public static int Extract(Stream source, string folder)
    {
        string root = Path.GetFullPath(folder);
        Directory.CreateDirectory(root);
        string prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;

        int count = 0;
        using var zip = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var entry in zip.Entries)
        {
            string target = Path.GetFullPath(Path.Combine(root, entry.FullName));
            if (!target.StartsWith(prefix, StringComparison.Ordinal))
                throw new InvalidRequestException("The archive holds a path outside the folder: " + entry.FullName);
            if (entry.FullName.EndsWith('/')) { Directory.CreateDirectory(target); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
            count++;
        }
        return count;
    }
}
