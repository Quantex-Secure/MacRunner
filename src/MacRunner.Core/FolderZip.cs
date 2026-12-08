using System.IO.Compression;

namespace MacRunner.Core;

/// <summary>Packs a project folder for the trip between machines, leaving out what each side rebuilds for itself.</summary>
public static class FolderZip
{
    /// <summary>Folder names never sent: build output, package caches and version-control data.</summary>
    public static readonly IReadOnlySet<string> SkippedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", "bin", "obj", "node_modules", "DerivedData", ".build", "build", "Pods", "xcuserdata", ".swiftpm",
    };

    /// <summary>Writes the folder to the stream as a zip and returns how many files went in.</summary>
    public static int Create(string folder, Stream destination)
    {
        string root = Path.GetFullPath(folder);
        if (!Directory.Exists(root)) throw new InvalidRequestException("The folder " + root + " does not exist.");

        int count = 0;
        using var zip = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        foreach (string file in Files(root))
        {
            string name = Path.GetRelativePath(root, file).Replace('\\', '/');
            zip.CreateEntryFromFile(file, name, CompressionLevel.Fastest);
            count++;
        }
        return count;
    }

    private static IEnumerable<string> Files(string folder)
    {
        foreach (string file in Directory.EnumerateFiles(folder))
            if (!Path.GetFileName(file).Equals(".DS_Store", StringComparison.Ordinal)) yield return file;
        foreach (string child in Directory.EnumerateDirectories(folder))
        {
            if (SkippedFolders.Contains(Path.GetFileName(child))) continue;
            // A link could lead outside the project.
            if (new DirectoryInfo(child).LinkTarget is not null) continue;
            foreach (string file in Files(child)) yield return file;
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
