namespace MacRunner.Agent;

public sealed class AgentOptions
{
    public const string SectionName = "Agent";
    public const int DefaultPort = 7444;

    public int Port { get; set; } = DefaultPort;
    /// <summary>Folder for the agent's certificate, allow-list and job logs. Empty means a folder in the account's home.</summary>
    public string DataPath { get; set; } = "";
    /// <summary>Folder that holds one sub-folder per project sent to this machine. Empty means "workspaces" in the data folder.</summary>
    public string WorkspaceRoot { get; set; } = "";
    /// <summary>
    /// How Claude Code is started for a delegated task. The task text arrives on standard input. It may edit files
    /// and run commands in the workspace without asking, because nobody is at this machine to answer.
    /// </summary>
    public string ClaudeCommand { get; set; } = "claude -p --permission-mode acceptEdits --allowedTools \"Bash,Read,Edit,Write,Glob,Grep\"";
    public int MaxRunningJobs { get; set; } = 3;
    /// <summary>
    /// Folder for the project backups other computers send here. Empty means a folder beside the workspace root,
    /// named after it with "-backups" added, so backups land on the same disk as the workspaces.
    /// </summary>
    public string BackupRoot { get; set; } = "";
    /// <summary>How many backups of each project to keep; a new one beyond that deletes the oldest. Zero keeps them all.</summary>
    public int BackupsKept { get; set; } = 5;
    /// <summary>
    /// What callers may do on App Store Connect with the key kept here, as a comma-separated list. "GET" alone makes
    /// it read-only; add DELETE to let them remove things such as certificates, profiles and testers.
    /// </summary>
    public string AppStoreConnectMethods { get; set; } = "GET,POST,PATCH";
    public string AppStoreConnectUrl { get; set; } = "https://api.appstoreconnect.apple.com";

    public string ResolveDataPath() => DataPath.Length > 0
        ? Path.GetFullPath(DataPath)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".macrunner");

    public string ResolveWorkspaceRoot() => WorkspaceRoot.Length > 0
        ? Path.GetFullPath(WorkspaceRoot)
        : Path.Combine(ResolveDataPath(), "workspaces");

    public string ResolveBackupRoot() => BackupRoot.Length > 0
        ? Path.GetFullPath(BackupRoot)
        : ResolveWorkspaceRoot().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + "-backups";
}
