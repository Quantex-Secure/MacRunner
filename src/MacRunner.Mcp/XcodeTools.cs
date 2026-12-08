using System.ComponentModel;
using System.Text.RegularExpressions;
using MacRunner.Core;
using ModelContextProtocol.Server;

namespace MacRunner.Mcp;

/// <summary>Xcode on the host, driven from this computer: what a project holds, building it, testing it, and reading the errors.</summary>
[McpServerToolType]
public sealed partial class XcodeTools(HostStore hosts)
{
    private const string HostHelp = "Host name from list_hosts. May be left empty when only one host is set up.";
    private const string WorkspaceHelp = "Name of the project's folder on the host, as used with push_folder.";
    private const string SubfolderHelp = "Folder inside the workspace that holds the .xcodeproj or .xcworkspace; empty for the workspace itself.";
    private const string SchemeHelp = "Scheme to use, from xcode_info.";
    private const string DestinationHelp = "xcodebuild destination. Default builds for any iOS simulator. For a named simulator use e.g. 'platform=iOS Simulator,name=iPhone 16'.";
    private const string DefaultDestination = "generic/platform=iOS Simulator";
    private const int InfoWaitSeconds = 100;
    private const int IssueScanLines = 2000;
    private const int MaxIssues = 80;

    // Names end up inside a single-quoted shell argument.
    [GeneratedRegex(@"^[\w .,=()+/-]{1,200}$")]
    private static partial Regex SafeArgument();

    [GeneratedRegex(@"(error:|warning:|fatal error|\*\* (BUILD|TEST|ARCHIVE|CLEAN) (SUCCEEDED|FAILED) \*\*|Testing failed|Test Suite .* (passed|failed)|Executed \d+ tests?)")]
    private static partial Regex Issue();

    private static string Quote(string value, string what)
    {
        if (!SafeArgument().IsMatch(value)) throw new InvalidRequestException($"The {what} holds characters that cannot be passed to xcodebuild.");
        return "'" + value + "'";
    }

    private static async Task<string> Guard(Func<Task<string>> action)
    {
        try { return await action(); }
        catch (RunnerException e) { return "ERROR: " + e.Message; }
        catch (InvalidRequestException e) { return "ERROR: " + e.Message; }
    }

    private static string Started(JobView job, string what) => job.State == JobState.Running
        ? $"{what} started as job {job.Id}. It takes minutes; check it with xcode_issues (errors only) or job_status (raw output)."
        : $"{what} ended at once: {job.State}, exit code {job.ExitCode}.\n{job.LogTail}";

    // The agent puts these variables in the job's environment; the key file itself stays on the host.
    private const string KeyArguments = " -allowProvisioningUpdates"
        + " -authenticationKeyPath \"$" + AppStoreConnectVariables.KeyPath + "\""
        + " -authenticationKeyID \"$" + AppStoreConnectVariables.KeyId + "\""
        + " -authenticationKeyIssuerID \"$" + AppStoreConnectVariables.IssuerId + "\"";

    private static string Build(string action, string scheme, string? destination, string configuration, bool signing) =>
        // Derived data stays in the workspace so builds do not fill the small internal disk.
        $"xcodebuild {action} -scheme {Quote(scheme, "scheme")} -configuration {Quote(configuration, "configuration")}"
        + $" -destination {Quote(string.IsNullOrWhiteSpace(destination) ? DefaultDestination : destination, "destination")}"
        + " -derivedDataPath ./DerivedData" + (signing ? "" : " CODE_SIGNING_ALLOWED=NO");

    [McpServerTool(Name = "xcode_info"), Description("Shows the Xcode version on the host, the schemes and targets of the Xcode project in a workspace, and the iOS simulators available. Call it before the first build to learn the scheme name.")]
    public Task<string> Info(
        [Description(WorkspaceHelp)] string workspace,
        [Description(SubfolderHelp)] string? subfolder = null,
        [Description(HostHelp)] string? host = null) => Guard(async () =>
    {
        const string command = "xcodebuild -version; echo; xcodebuild -list 2>&1; echo; echo 'Simulators:'; xcrun simctl list devices available 2>&1 | grep -E 'iOS|iPhone|iPad' | head -40";
        var job = await hosts.Client(host).StartJobAsync(new JobRequest(workspace, subfolder, command, null, InfoWaitSeconds));
        return job.LogTail.Length > 0 ? job.LogTail : $"No output; job {job.Id} is {job.State}.";
    });

    [McpServerTool(Name = "xcode_build"), Description("Builds a scheme with xcodebuild on the host as a background job and returns its job id. By default it builds for the iOS simulator without code signing, which is the quickest way to find compile errors. Push the latest files first with push_folder.")]
    public Task<string> BuildScheme(
        [Description(WorkspaceHelp)] string workspace,
        [Description(SchemeHelp)] string scheme,
        [Description(SubfolderHelp)] string? subfolder = null,
        [Description(DestinationHelp)] string? destination = null,
        [Description("Build configuration, Debug or Release.")] string configuration = "Debug",
        [Description("True to run a clean before building.")] bool clean = false,
        [Description("True to sign the build with the host's development identity (needed for a real device).")] bool signing = false,
        [Description(HostHelp)] string? host = null,
        [Description("With signing: true to let Xcode use the App Store Connect API key kept on the host to create and fetch the certificates and provisioning profiles it needs.")] bool appStoreConnectKey = false) => Guard(async () =>
    {
        if (appStoreConnectKey && !signing) throw new InvalidRequestException("The App Store Connect key is only used when signing: set signing to true as well.");
        string command = Build(clean ? "clean build" : "build", scheme, destination, configuration, signing) + (appStoreConnectKey ? KeyArguments : "");
        return Started(await hosts.Client(host).StartJobAsync(new JobRequest(workspace, subfolder, command, null, UseAppStoreConnectKey: appStoreConnectKey)), "Build");
    });

    [McpServerTool(Name = "xcode_test"), Description("Runs a scheme's tests with xcodebuild on the host as a background job and returns its job id. Tests need a named simulator as the destination, e.g. 'platform=iOS Simulator,name=iPhone 16' (see xcode_info).")]
    public Task<string> Test(
        [Description(WorkspaceHelp)] string workspace,
        [Description(SchemeHelp)] string scheme,
        [Description("A named simulator, e.g. 'platform=iOS Simulator,name=iPhone 16'.")] string destination,
        [Description(SubfolderHelp)] string? subfolder = null,
        [Description(HostHelp)] string? host = null) => Guard(async () =>
        Started(await hosts.Client(host).StartJobAsync(new JobRequest(workspace, subfolder, Build("test", scheme, destination, "Debug", signing: false), null)), "Test run"));

    [McpServerTool(Name = "xcode_issues"), Description("Reads a build or test job's output and returns only what matters: whether it is still running, the errors and warnings with their file and line, and the final BUILD or TEST result. Use this instead of job_status to see why a build failed.")]
    public Task<string> Issues(
        [Description("Job id returned by xcode_build or xcode_test.")] string jobId,
        [Description("True to include warnings as well as errors.")] bool warnings = false,
        [Description(HostHelp)] string? host = null) => Guard(async () =>
    {
        var job = await hosts.Client(host).JobAsync(jobId, IssueScanLines);
        var found = job.LogTail.Split('\n')
            .Where(line => Issue().IsMatch(line) && (warnings || !line.Contains("warning:", StringComparison.Ordinal)))
            .Select(line => line.Trim()).Distinct().ToList();

        string state = job.State == JobState.Running ? "still running" : $"{job.State}, exit code {job.ExitCode}";
        string head = $"job {job.Id}: {state}. {found.Count(l => l.Contains("error:", StringComparison.Ordinal))} error line(s).";
        if (found.Count == 0) return head + (job.State == JobState.Running ? " Nothing reported yet." : " No errors or result line found; see job_status for the raw output.");
        string more = found.Count > MaxIssues ? $"\n... and {found.Count - MaxIssues} more" : "";
        return head + "\n" + string.Join('\n', found.Take(MaxIssues)) + more;
    });
}
