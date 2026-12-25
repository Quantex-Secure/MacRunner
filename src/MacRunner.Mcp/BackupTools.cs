using System.ComponentModel;
using MacRunner.Core;
using ModelContextProtocol.Server;

namespace MacRunner.Mcp;

/// <summary>Whole project folders kept on another machine as dated copies, for projects that are not being worked on.</summary>
[McpServerToolType]
public sealed class BackupTools(HostStore hosts)
{
    private const string HostHelp = "Host name from list_hosts. May be left empty when only one host is set up.";
    private const string NameHelp = "Name the backup is kept under on the host, e.g. 'my-app'. Letters, digits, dots, dashes, underscores.";
    private const double BytesPerMegabyte = 1024 * 1024;
    private const int MaxLeftOutShown = 30;

    private static async Task<string> Guard(Func<Task<string>> action)
    {
        try { return await action(); }
        catch (RunnerException e) { return "ERROR: " + e.Message; }
        catch (InvalidRequestException e) { return "ERROR: " + e.Message; }
        catch (IOException e) { return "ERROR: " + e.Message; }
        catch (UnauthorizedAccessException e) { return "ERROR: " + e.Message; }
    }

    private static string Size(long bytes) => (bytes / BytesPerMegabyte).ToString("0.0") + " MB";

    private static string When(BackupView backup) => backup.Saved.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    [McpServerTool(Name = "backup_folder"), Description("Saves a whole local project folder on the host as a dated backup copy, for safe keeping while the project is not being worked on. Unlike push_folder it includes .git and everything else, leaving out only what a build or package restore brings back (bin, obj, node_modules, DerivedData, .build, Pods, .vs), and it does not touch any workspace. The answer names every folder it left out; tell the user if one of them holds source. Earlier copies are kept; the host deletes the oldest beyond its limit (5 unless its owner changed it).")]
    public Task<string> BackupFolder(
        [Description("Absolute path of the local project folder to back up.")] string localPath,
        [Description(NameHelp + " Empty uses the folder's own name.")] string? name = null,
        [Description("True to leave nothing out, not even build output and package folders.")] bool everything = false,
        [Description(HostHelp)] string? host = null) => Guard(async () =>
    {
        string kept = string.IsNullOrWhiteSpace(name) ? Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(localPath))) : name;
        var result = await hosts.Client(host).BackupAsync(localPath, kept, everything);
        string leftOut = result.LeftOut.Count == 0 ? "Nothing was left out."
            : $"Left out as rebuildable ({result.LeftOut.Count} folders): {string.Join(", ", result.LeftOut.Take(MaxLeftOutShown))}"
              + (result.LeftOut.Count > MaxLeftOutShown ? ", ..." : "") + ". If any of these holds source, run again with everything set to true.";
        return $"Backed up {result.Files} files from {localPath} as '{result.Backup.Name}', version {result.Backup.Version} ({Size(result.Backup.Bytes)}). {leftOut}";
    });

    [McpServerTool(Name = "list_backups"), Description("Lists the project backups kept on the host: name, version, when each was saved and its size, newest first within each project.")]
    public Task<string> ListBackups([Description(HostHelp)] string? host = null) => Guard(async () =>
    {
        var client = hosts.Client(host);
        var backups = await client.BackupsAsync();
        if (backups.Count == 0) return "No backups on the host.";
        string where = (await client.InfoAsync()).BackupRoot ?? "";
        return $"Backups in {where}:{Environment.NewLine}" + string.Join(Environment.NewLine,
            backups.Select(b => $"{b.Name}  {b.Version}  saved {When(b)}  {Size(b.Bytes)}"));
    });

    [McpServerTool(Name = "restore_backup"), Description("Unpacks a backup from the host into a local folder. The folder must be empty or not exist yet, so a restore never overwrites newer work; restore beside the project and move what is needed.")]
    public Task<string> RestoreBackup(
        [Description(NameHelp)] string name,
        [Description("Absolute path of a new or empty local folder to unpack into.")] string localPath,
        [Description("Version from list_backups, e.g. '20261208-141500'. Empty restores the newest.")] string? version = null,
        [Description(HostHelp)] string? host = null) => Guard(async () =>
    {
        int files = await hosts.Client(host).RestoreAsync(name, version, localPath);
        return $"Restored {files} files from backup '{name}'{(string.IsNullOrWhiteSpace(version) ? " (newest)" : " version " + version)} into {localPath}.";
    });
}
