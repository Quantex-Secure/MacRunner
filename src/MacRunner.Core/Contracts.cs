using System.Text.Json;
using System.Text.Json.Serialization;

namespace MacRunner.Core;

public enum JobState { Running, Exited, Stopped, Failed }

/// <summary>What to run on the agent. Exactly one of <see cref="Command"/> and <see cref="ClaudePrompt"/> is given.</summary>
/// <param name="Workspace">The project folder under the agent's workspace root.</param>
/// <param name="Subfolder">Folder inside the workspace to run in; empty for the workspace itself.</param>
/// <param name="Command">A shell command line.</param>
/// <param name="ClaudePrompt">A task for Claude Code to carry out on the agent's machine, in that folder.</param>
/// <param name="WaitSeconds">How long the request waits for the job to finish before returning it still running.</param>
/// <param name="UseAppStoreConnectKey">
/// True to tell the job where the agent's App Store Connect key is, through the environment variables named in
/// <see cref="AppStoreConnectVariables"/>.
/// </param>
public sealed record JobRequest(string Workspace, string? Subfolder, string? Command, string? ClaudePrompt, int WaitSeconds = 0,
    bool UseAppStoreConnectKey = false);

/// <summary>The environment variables a job gets when it asks for the App Store Connect key.</summary>
public static class AppStoreConnectVariables
{
    public const string KeyId = "ASC_KEY_ID";
    public const string IssuerId = "ASC_ISSUER_ID";
    /// <summary>Full path of the private .p8 file.</summary>
    public const string KeyPath = "ASC_KEY_PATH";
    /// <summary>Where altool looks for AuthKey_&lt;key id&gt;.p8.</summary>
    public const string KeyFolder = "API_PRIVATE_KEYS_DIR";
}

/// <summary>A call to the App Store Connect API that the agent signs and passes on.</summary>
/// <param name="Path">Path and query below the API's address, starting with the version: /v1/apps?limit=5.</param>
public sealed record AppStoreConnectRequest(string Method, string Path, string? Body = null);

public sealed record AppStoreConnectAnswer(int Status, string Body);

public sealed record JobView(
    string Id, JobState State, int? ExitCode, string Workspace, string Summary,
    DateTimeOffset Started, DateTimeOffset? Ended, string LogTail);

/// <param name="AppStoreConnectKeyId">The ID of the App Store Connect key kept on the agent; empty when there is none.</param>
/// <param name="AppStoreConnectIssuerId">The issuer ID that goes with that key. Neither ID is a secret; the .p8 file is.</param>
/// <param name="BackupRoot">Where the agent keeps project backups; empty on an agent from before backups.</param>
public sealed record AgentInfo(string Machine, string System, string WorkspaceRoot, string Version, string? AppStoreConnectKeyId = null,
    string? AppStoreConnectIssuerId = null, string? BackupRoot = null);

/// <summary>One dated copy of a project folder kept on the agent.</summary>
/// <param name="Name">The project the copy belongs to.</param>
/// <param name="Version">When it was saved, as yyyyMMdd-HHmmss in UTC. Together with the name it identifies the copy.</param>
/// <param name="Bytes">Size of the stored zip.</param>
public sealed record BackupView(string Name, string Version, DateTimeOffset Saved, long Bytes);

/// <summary>What sending a backup did.</summary>
/// <param name="Files">How many files the copy holds.</param>
/// <param name="LeftOut">Folders that were not sent because a build or a package restore brings them back.</param>
public sealed record BackupResult(BackupView Backup, int Files, IReadOnlyList<string> LeftOut);

public sealed record ApiResponse<T>(bool Success, T? Data = default, string? Error = null);

public static class RunnerJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };
}

/// <summary>A request the agent refuses because of what it asks for.</summary>
public sealed class InvalidRequestException(string message) : Exception(message);

public sealed class NotFoundException(string message) : Exception(message);

/// <summary>The agent could not be reached, refused the caller, or reported an error.</summary>
public sealed class RunnerException(string message, Exception? inner = null) : Exception(message, inner);
