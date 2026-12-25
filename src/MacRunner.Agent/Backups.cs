using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using MacRunner.Core;

namespace MacRunner.Agent;

/// <summary>
/// Keeps dated copies of whole project folders that another computer sent here for safe keeping. Each copy is one
/// zip file, stored as it arrived and never unpacked on this machine.
/// </summary>
public sealed partial class Backups
{
    public const string Latest = "latest";
    private const string VersionFormat = "yyyyMMdd-HHmmss";
    private const string Extension = ".zip";
    private const string PartExtension = ".part";
    private const int CopyBufferBytes = 81920;
    private static readonly TimeSpan AbandonedAfter = TimeSpan.FromDays(1);

    [GeneratedRegex(@"^\d{8}-\d{6}\z")]
    private static partial Regex ValidVersion();

    private readonly int _kept;
    private readonly Lock _gate = new();

    /// <param name="kept">How many copies of each project to keep; older ones are deleted. Zero keeps them all.</param>
    public Backups(string root, int kept)
    {
        Root = Path.GetFullPath(root);
        _kept = Math.Max(0, kept);
    }

    public string Root { get; }

    private string Folder(string name)
    {
        if (!Workspaces.IsValidName(name)) throw new InvalidRequestException("A backup name is 1 to 64 letters, digits, dots, dashes or underscores.");
        return Path.Combine(Root, name);
    }

    /// <summary>Stores the uploaded zip as the newest copy of the named project.</summary>
    public async Task<BackupView> SaveAsync(string name, Stream upload, CancellationToken cancel)
    {
        string folder = Folder(name);
        Directory.CreateDirectory(folder);
        RemoveAbandonedUploads(folder);
        // Written under another name first, so a broken upload never looks like a backup.
        string part = Path.Combine(folder, Guid.NewGuid().ToString("N") + PartExtension);
        try
        {
            await using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, CopyBufferBytes, useAsync: true))
            {
                await upload.CopyToAsync(file, cancel);
                file.Position = 0;
                using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
                if (zip.Entries.Count == 0) throw new InvalidRequestException("The backup holds no files.");
            }

            lock (_gate)
            {
                string saved = Path.Combine(folder, NewVersion(folder) + Extension);
                File.Move(part, saved);
                var view = View(name, saved);
                Prune(folder, saved);
                return view;
            }
        }
        finally { File.Delete(part); }
    }

    /// <summary>Every copy kept here, grouped by project, newest first.</summary>
    public IReadOnlyList<BackupView> List()
    {
        if (!Directory.Exists(Root)) return [];
        return Directory.EnumerateDirectories(Root)
            .Where(folder => Workspaces.IsValidName(Path.GetFileName(folder)))
            .OrderBy(folder => Path.GetFileName(folder), StringComparer.OrdinalIgnoreCase)
            .SelectMany(folder => Copies(folder).Select(file => TryView(Path.GetFileName(folder), file)))
            .OfType<BackupView>()
            .ToList();
    }

    /// <summary>The zip file of one copy. The version "latest", or none, means the newest.</summary>
    public string Find(string name, string? version)
    {
        string folder = Folder(name);
        bool newest = string.IsNullOrWhiteSpace(version) || version.Equals(Latest, StringComparison.OrdinalIgnoreCase);
        if (!newest && !ValidVersion().IsMatch(version!)) throw new InvalidRequestException("A backup version looks like 20261208-141500, or is 'latest'.");

        string? file = newest
            ? (Directory.Exists(folder) ? Copies(folder).FirstOrDefault() : null)
            : Path.Combine(folder, version + Extension);
        if (file is null || !File.Exists(file))
            throw new NotFoundException($"There is no backup '{name}'{(newest ? "" : " with version " + version)} on this machine.");
        return file;
    }

    /// <summary>The copies in a project's folder, newest first. The version is the file name, so names sort by age.</summary>
    private static IEnumerable<string> Copies(string folder) =>
        Directory.EnumerateFiles(folder, "*" + Extension)
            .Where(file => ValidVersion().IsMatch(Path.GetFileNameWithoutExtension(file)))
            .OrderByDescending(file => Path.GetFileName(file), StringComparer.Ordinal);

    /// <summary>The time now as a version, moved on a second at a time while a copy already has that name.</summary>
    private static string NewVersion(string folder)
    {
        var time = DateTime.UtcNow;
        while (File.Exists(Path.Combine(folder, Version(time) + Extension))) time = time.AddSeconds(1);
        return Version(time);
    }

    private static string Version(DateTime time) => time.ToString(VersionFormat, CultureInfo.InvariantCulture);

    /// <summary>Deletes the copies beyond the limit, oldest first, but never the one just saved.</summary>
    private void Prune(string folder, string justSaved)
    {
        if (_kept == 0) return;
        foreach (string old in Copies(folder).Where(file => file != justSaved).Skip(_kept - 1).ToList())
        {
            // Being downloaded this moment: it goes the next time a backup is saved.
            try { File.Delete(old); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Uploads cut short by a stopped agent leave their part file behind.</summary>
    private static void RemoveAbandonedUploads(string folder)
    {
        foreach (string part in Directory.EnumerateFiles(folder, "*" + PartExtension).ToList())
        {
            try { if (DateTime.UtcNow - File.GetLastWriteTimeUtc(part) > AbandonedAfter) File.Delete(part); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Nothing for a copy that was deleted between being found and being looked at.</summary>
    private static BackupView? TryView(string name, string file)
    {
        try { return View(name, file); }
        catch (FileNotFoundException) { return null; }
    }

    private static BackupView View(string name, string file)
    {
        string version = Path.GetFileNameWithoutExtension(file);
        var saved = DateTime.ParseExact(version, VersionFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        return new BackupView(name, version, new DateTimeOffset(saved, TimeSpan.Zero), new FileInfo(file).Length);
    }
}
