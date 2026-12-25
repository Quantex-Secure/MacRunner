using System.ComponentModel;
using System.Text;
using MacRunner.Core;
using ModelContextProtocol.Server;

namespace MacRunner.Mcp;

/// <summary>The tools a Claude session on this computer gets for sending work to another machine.</summary>
[McpServerToolType]
public sealed class RunnerTools(HostStore hosts)
{
    private const int InfoTimeoutSeconds = 5;
    private const string HostHelp = "Host name from list_hosts. May be left empty when only one host is set up.";
    private const string WorkspaceHelp = "Name of the project's folder on the host, e.g. 'my-app-ios'. Letters, digits, dots, dashes, underscores.";

    private const string KeyHelp = "True when the work needs the App Store Connect API key kept on the host (signing with automatic provisioning, uploading a build). The command then finds it in the environment: ASC_KEY_ID, ASC_ISSUER_ID, ASC_KEY_PATH (the .p8 file) and API_PRIVATE_KEYS_DIR (for altool). Pass those on to xcodebuild or altool; never print, copy or move the key file. The key ID and issuer ID are also shown by list_hosts, so never ask the user for them. For plain API calls use asc_request instead.";

    private static async Task<string> Guard(Func<Task<string>> action)
    {
        try { return await action(); }
        catch (RunnerException e) { return "ERROR: " + e.Message; }
        catch (InvalidRequestException e) { return "ERROR: " + e.Message; }
        catch (IOException e) { return "ERROR: " + e.Message; }
        catch (UnauthorizedAccessException e) { return "ERROR: " + e.Message; }
    }

    private static string Describe(JobView job)
    {
        var text = new StringBuilder();
        text.Append("job ").Append(job.Id).Append(": ").Append(job.State);
        if (job.ExitCode is { } code) text.Append(", exit code ").Append(code);
        text.Append(", started ").Append(job.Started.ToString("HH:mm:ss"));
        if (job.Ended is { } ended) text.Append(", ran ").Append((int)(ended - job.Started).TotalSeconds).Append(" s");
        text.AppendLine().Append("ran: ").AppendLine(job.Summary);
        if (job.State == JobState.Running) text.AppendLine("Still running. Call job_status with this job id to follow it.");
        if (job.LogTail.Length > 0) text.AppendLine("--- output (latest lines) ---").AppendLine(job.LogTail);
        return text.ToString();
    }

    [McpServerTool(Name = "list_hosts"), Description("Lists the machines work can be sent to (for example the Mac used for iOS builds), whether each is reachable, its system and workspace folder, and the key ID and issuer ID of the App Store Connect API key kept there. Never ask the user for those IDs: read them here.")]
    public async Task<string> ListHosts()
    {
        var saved = hosts.Read();
        if (saved.Count == 0) return $"No host is set up in {hosts.Folder}. The user must run: MacRunner.Mcp add-host <name> <https://address:7444> <agent fingerprint>";
        var lines = await Task.WhenAll(saved.Select(async host =>
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(InfoTimeoutSeconds));
            try
            {
                var info = await hosts.Client(host.Name).InfoAsync(limit.Token);
                string key = string.IsNullOrEmpty(info.AppStoreConnectKeyId) ? "no App Store Connect key" : "App Store Connect key " + info.AppStoreConnectKeyId
                    + (string.IsNullOrEmpty(info.AppStoreConnectIssuerId) ? "" : ", issuer " + info.AppStoreConnectIssuerId);
                string backups = string.IsNullOrEmpty(info.BackupRoot) ? "" : $", backups in {info.BackupRoot}";
                return $"{host.Name}: online, {info.Machine}, {info.System}, workspaces in {info.WorkspaceRoot}{backups}, {key}";
            }
            catch (RunnerException e) { return $"{host.Name}: NOT AVAILABLE. {e.Message}"; }
            catch (OperationCanceledException) { return $"{host.Name}: NOT AVAILABLE. No answer from {host.Url}."; }
        }));
        return string.Join(Environment.NewLine, lines);
    }

    [McpServerTool(Name = "push_folder"), Description("Copies a local project folder to a workspace on the host, overwriting files of the same name. Build output, .git, node_modules and similar folders are left out. Do this before running or delegating anything on a project the host does not have yet, and again after changing files locally.")]
    public Task<string> PushFolder(
        [Description("Absolute path of the local folder to send.")] string localPath,
        [Description(WorkspaceHelp)] string workspace,
        [Description("True to empty the workspace on the host first, so files deleted locally disappear there too.")] bool clean = false,
        [Description(HostHelp)] string? host = null) => Guard(async () =>
    {
        int files = await hosts.Client(host).PushAsync(localPath, workspace, clean);
        return $"Sent {files} files from {localPath} to workspace '{workspace}'.";
    });

    [McpServerTool(Name = "pull_folder"), Description("Copies a workspace (or one folder inside it) from the host back into a local folder, overwriting local files of the same name. It never deletes local files. Use it to bring back source the host changed, or build products.")]
    public Task<string> PullFolder(
        [Description(WorkspaceHelp)] string workspace,
        [Description("Absolute path of the local folder to copy into.")] string localPath,
        [Description("Folder inside the workspace to bring back; empty for the whole workspace.")] string? subfolder = null,
        [Description(HostHelp)] string? host = null) => Guard(async () =>
    {
        int files = await hosts.Client(host).PullAsync(workspace, subfolder, localPath);
        return $"Brought {files} files from workspace '{workspace}' into {localPath}.";
    });

    [McpServerTool(Name = "run_command"), Description("Runs a shell command on the host inside a workspace and waits up to about 100 seconds for it. On a Mac the shell is zsh. If the command is still running after the wait, the answer says so and gives a job id for job_status. For anything known to be long, such as xcodebuild, use start_job instead.")]
    public Task<string> RunCommand(
        [Description(WorkspaceHelp)] string workspace,
        [Description("The command line to run.")] string command,
        [Description("Folder inside the workspace to run in; empty for the workspace itself.")] string? subfolder = null,
        [Description("Seconds to wait for the command, 1 to 110.")] int waitSeconds = 100,
        [Description(HostHelp)] string? host = null,
        [Description(KeyHelp)] bool appStoreConnectKey = false) => Guard(async () =>
        Describe(await hosts.Client(host).StartJobAsync(new JobRequest(workspace, subfolder, command, null, Math.Max(1, waitSeconds), appStoreConnectKey))));

    [McpServerTool(Name = "start_job"), Description("Starts a long-running shell command on the host in the background (an Xcode build, tests, an archive) and returns at once with a job id. Follow it with job_status.")]
    public Task<string> StartJob(
        [Description(WorkspaceHelp)] string workspace,
        [Description("The command line to run.")] string command,
        [Description("Folder inside the workspace to run in; empty for the workspace itself.")] string? subfolder = null,
        [Description(HostHelp)] string? host = null,
        [Description(KeyHelp)] bool appStoreConnectKey = false) => Guard(async () =>
        Describe(await hosts.Client(host).StartJobAsync(new JobRequest(workspace, subfolder, command, null, UseAppStoreConnectKey: appStoreConnectKey))));

    [McpServerTool(Name = "delegate_task"), Description("Hands a development task to Claude Code running on the host itself, inside a workspace, as a background job. Use it for work that needs the host's own tools over many steps, such as getting an iOS app to compile with Xcode and fixing the errors. Claude there can edit files and run commands in the workspace without asking. Write the task as a complete brief: it knows nothing about this conversation. Returns a job id; follow it with job_status, then pull_folder to bring changed files back.")]
    public Task<string> DelegateTask(
        [Description(WorkspaceHelp)] string workspace,
        [Description("The full task for Claude on the host: goal, what is in the folder, what done looks like, what to report.")] string task,
        [Description("Folder inside the workspace to work in; empty for the workspace itself.")] string? subfolder = null,
        [Description(HostHelp)] string? host = null,
        [Description(KeyHelp)] bool appStoreConnectKey = false) => Guard(async () =>
        Describe(await hosts.Client(host).StartJobAsync(new JobRequest(workspace, subfolder, null, task, UseAppStoreConnectKey: appStoreConnectKey))));

    [McpServerTool(Name = "job_status"), Description("Shows whether a job on the host is still running, its exit code when finished, and the latest lines of its output. Builds take minutes: do not call this in a tight loop.")]
    public Task<string> JobStatus(
        [Description("Job id returned by run_command, start_job or delegate_task.")] string jobId,
        [Description("How many of the latest output lines to return, up to 2000.")] int tailLines = 80,
        [Description(HostHelp)] string? host = null) => Guard(async () =>
        Describe(await hosts.Client(host).JobAsync(jobId, tailLines)));

    [McpServerTool(Name = "list_jobs"), Description("Lists recent jobs on the host with their state, newest first.")]
    public Task<string> ListJobs([Description(HostHelp)] string? host = null) => Guard(async () =>
    {
        var jobs = await hosts.Client(host).JobsAsync();
        return jobs.Count == 0 ? "No jobs." : string.Join(Environment.NewLine,
            jobs.Select(j => $"{j.Id}  {j.State,-8} {j.Started:HH:mm:ss}  {j.Workspace}  {j.Summary}"));
    });

    [McpServerTool(Name = "stop_job"), Description("Stops a running job on the host, including everything it started.")]
    public Task<string> StopJob(
        [Description("Job id to stop.")] string jobId,
        [Description(HostHelp)] string? host = null) => Guard(async () =>
        Describe(await hosts.Client(host).StopJobAsync(jobId)));
}
