using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using MacRunner.Core;

namespace MacRunner.Agent;

/// <summary>
/// Runs commands as jobs. Every job writes its output to a log file, so a long build can be started, left alone
/// and looked at later, and a short command can simply be waited for.
/// </summary>
public sealed class JobManager(AgentOptions options, Workspaces workspaces, AppStoreConnectKeyStore appStoreConnectKeys, string dataPath, ILogger<JobManager> log) : IDisposable
{
    public const int MaxWaitSeconds = 110;
    public const int MaxTailLines = 2000;
    private const int DefaultTailLines = 60;
    private const int MaxTailBytes = 512 * 1024;
    private const int MaxCommandLength = 16_000;
    private const int MaxPromptLength = 200_000;
    private const int SummaryLength = 120;
    private const int KeptJobs = 50;

    /// <summary>
    /// Added to a delegated task that asked for the App Store Connect key. Claude on this machine knows nothing of
    /// the caller's conversation, so without it it asks for IDs it already has.
    /// </summary>
    public const string KeyNote = "\n\nApp Store Connect: this machine keeps an API key, and this task may use it. It is already in your"
        + " environment: $" + AppStoreConnectVariables.KeyId + " (key ID), $" + AppStoreConnectVariables.IssuerId + " (issuer ID), $"
        + AppStoreConnectVariables.KeyPath + " (the .p8 file) and $" + AppStoreConnectVariables.KeyFolder + " (its folder, where altool looks)."
        + " Use those variables as they are, for example: xcodebuild -allowProvisioningUpdates -authenticationKeyPath \"$"
        + AppStoreConnectVariables.KeyPath + "\" -authenticationKeyID \"$" + AppStoreConnectVariables.KeyId + "\" -authenticationKeyIssuerID \"$"
        + AppStoreConnectVariables.IssuerId + "\". Do not ask anyone for the key ID or the issuer ID, and never print, copy or move the key file.";

    private sealed class Job
    {
        public required string Id { get; init; }
        public required string Workspace { get; init; }
        public required string Summary { get; init; }
        public required string LogPath { get; init; }
        public required Process Process { get; init; }
        public DateTimeOffset Started { get; } = DateTimeOffset.Now;
        public DateTimeOffset? Ended { get; set; }
        public JobState State { get; set; } = JobState.Running;
        public int? ExitCode { get; set; }
        public Task Finished { get; set; } = Task.CompletedTask;
        public Lock LogGate { get; } = new();
        /// <summary>Text that is cut out of the output before it is kept.</summary>
        public IReadOnlyList<string> Secrets { get; init; } = [];
    }

    private readonly ConcurrentDictionary<string, Job> _jobs = new();
    private readonly string _jobFolder = Directory.CreateDirectory(Path.Combine(dataPath, "jobs")).FullName;

    public async Task<JobView> StartAsync(JobRequest request, CancellationToken cancel)
    {
        bool isClaude = !string.IsNullOrWhiteSpace(request.ClaudePrompt);
        if (isClaude == !string.IsNullOrWhiteSpace(request.Command))
            throw new InvalidRequestException("Give either a command or a task for Claude, not both and not neither.");
        if (request.Command is { Length: > MaxCommandLength }) throw new InvalidRequestException("The command is too long.");
        if (request.ClaudePrompt is { Length: > MaxPromptLength }) throw new InvalidRequestException("The task text is too long.");

        string folder = workspaces.Resolve(request.Workspace, request.Subfolder);
        if (!Directory.Exists(folder)) throw new NotFoundException("The folder " + folder + " does not exist on this machine. Push the project first.");
        if (_jobs.Values.Count(j => j.State == JobState.Running) >= options.MaxRunningJobs)
            throw new InvalidRequestException($"{options.MaxRunningJobs} jobs are already running on this machine. Wait for one or stop it.");

        // Every job is watched for the key, asked for or not: any command can read the account's files.
        var key = request.UseAppStoreConnectKey ? appStoreConnectKeys.Require() : appStoreConnectKeys.Read();

        string id = Guid.NewGuid().ToString("N")[..8];
        string command = request.Command ?? "";
        if (isClaude)
        {
            string promptPath = Path.Combine(_jobFolder, id + ".prompt");
            await File.WriteAllTextAsync(promptPath, request.ClaudePrompt + (request.UseAppStoreConnectKey ? KeyNote : ""), cancel);
            command = Shell.FeedFile(options.ClaudeCommand, promptPath);
        }

        string text = (isClaude ? "claude: " + request.ClaudePrompt : command).ReplaceLineEndings(" ").Trim();
        var job = new Job
        {
            Id = id, Workspace = request.Workspace, LogPath = Path.Combine(_jobFolder, id + ".log"),
            Summary = text.Length > SummaryLength ? text[..SummaryLength] + "..." : text,
            Process = new Process { StartInfo = Shell.StartInfo(command, folder), EnableRaisingEvents = true },
            Secrets = key is null ? [] : AppStoreConnectKeyStore.SecretLines(key),
        };
        if (request.UseAppStoreConnectKey && key is not null)
        {
            var environment = job.Process.StartInfo.Environment;
            environment[AppStoreConnectVariables.KeyId] = key.KeyId;
            environment[AppStoreConnectVariables.IssuerId] = key.IssuerId;
            environment[AppStoreConnectVariables.KeyPath] = key.KeyPath;
            environment[AppStoreConnectVariables.KeyFolder] = key.Folder;
        }
        Start(job);
        log.LogInformation("Job {Id} started in {Folder}: {Summary}", id, folder, job.Summary);
        Trim();

        int wait = Math.Clamp(request.WaitSeconds, 0, MaxWaitSeconds);
        if (wait > 0) await Task.WhenAny(job.Finished, Task.Delay(TimeSpan.FromSeconds(wait), cancel));
        return View(job, DefaultTailLines);
    }

    private void Start(Job job)
    {
        void Write(string? line)
        {
            if (line is null) return;
            if (job.Secrets.Any(secret => line.Contains(secret, StringComparison.Ordinal))) line = AppStoreConnectKeyStore.RemovedMark;
            lock (job.LogGate) File.AppendAllText(job.LogPath, line + Environment.NewLine);
        }
        File.WriteAllText(job.LogPath, "");
        job.Process.OutputDataReceived += (_, e) => Write(e.Data);
        job.Process.ErrorDataReceived += (_, e) => Write(e.Data);
        try { job.Process.Start(); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            job.Process.Dispose();
            throw new InvalidRequestException("The command could not be started: " + e.Message);
        }
        job.Process.StandardInput.Close();
        job.Process.BeginOutputReadLine();
        job.Process.BeginErrorReadLine();
        _jobs[job.Id] = job;
        job.Finished = FinishAsync(job);
    }

    private async Task FinishAsync(Job job)
    {
        try
        {
            await job.Process.WaitForExitAsync();
            job.ExitCode = job.Process.ExitCode;
            if (job.State == JobState.Running) job.State = JobState.Exited;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            log.LogError(e, "Job {Id} could not be followed to its end", job.Id);
            job.State = JobState.Failed;
        }
        job.Ended = DateTimeOffset.Now;
        log.LogInformation("Job {Id} ended: {State}, exit code {ExitCode}", job.Id, job.State, job.ExitCode);
    }

    public JobView Get(string id, int? tailLines) => View(Find(id), Math.Clamp(tailLines ?? DefaultTailLines, 0, MaxTailLines));

    public IReadOnlyList<JobView> List() => _jobs.Values.OrderByDescending(j => j.Started).Select(j => View(j, 0)).ToList();

    public async Task<JobView> StopAsync(string id)
    {
        var job = Find(id);
        if (job.State == JobState.Running)
        {
            job.State = JobState.Stopped;
            try { job.Process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* It ended by itself in the meantime. */ }
            await Task.WhenAny(job.Finished, Task.Delay(TimeSpan.FromSeconds(10)));
            log.LogInformation("Job {Id} stopped on request", id);
        }
        return View(job, DefaultTailLines);
    }

    private Job Find(string id) => _jobs.TryGetValue(id, out var job) ? job : throw new NotFoundException("There is no job " + id + " on this machine.");

    private static JobView View(Job job, int tailLines) =>
        new(job.Id, job.State, job.ExitCode, job.Workspace, job.Summary, job.Started, job.Ended, Tail(job, tailLines));

    private static string Tail(Job job, int lines)
    {
        if (lines <= 0 || !File.Exists(job.LogPath)) return "";
        byte[] bytes;
        lock (job.LogGate)
        {
            using var file = new FileStream(job.LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            file.Seek(-Math.Min(file.Length, MaxTailBytes), SeekOrigin.End);
            bytes = new byte[file.Length - file.Position];
            file.ReadExactly(bytes);
        }
        string[] all = Encoding.UTF8.GetString(bytes).TrimEnd().Split('\n');
        return string.Join('\n', all.Skip(Math.Max(0, all.Length - lines))).Replace("\r", "");
    }

    /// <summary>Forgets the oldest finished jobs and their files.</summary>
    private void Trim()
    {
        foreach (var old in _jobs.Values.Where(j => j.State != JobState.Running).OrderByDescending(j => j.Started).Skip(KeptJobs))
        {
            if (!_jobs.TryRemove(old.Id, out _)) continue;
            old.Process.Dispose();
            File.Delete(old.LogPath);
            File.Delete(Path.ChangeExtension(old.LogPath, ".prompt"));
        }
    }

    public void Dispose()
    {
        foreach (var job in _jobs.Values)
        {
            if (job.State == JobState.Running)
            {
                try { job.Process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
            job.Process.Dispose();
        }
    }
}

/// <summary>How a command line is handed to this machine's shell.</summary>
internal static class Shell
{
    public static ProcessStartInfo StartInfo(string command, string folder)
    {
        var info = new ProcessStartInfo
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        if (OperatingSystem.IsWindows())
        {
            info.FileName = "powershell.exe";
            foreach (string a in new[] { "-NoProfile", "-NonInteractive", "-Command", command }) info.ArgumentList.Add(a);
        }
        else
        {
            // A login shell, so tools the account installed for itself (Xcode, claude) are on the path.
            info.FileName = File.Exists("/bin/zsh") ? "/bin/zsh" : "/bin/sh";
            foreach (string a in new[] { "-l", "-c", command }) info.ArgumentList.Add(a);
        }
        return info;
    }

    /// <summary>The command with the file's contents as its standard input.</summary>
    public static string FeedFile(string command, string path) => OperatingSystem.IsWindows()
        ? $"Get-Content -Raw -LiteralPath '{path.Replace("'", "''")}' | {command}"
        : $"{command} < '{path.Replace("'", "'\\''")}'";
}
