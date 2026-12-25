using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace MacRunner.Core;

/// <summary>
/// Talks to one agent. The agent is trusted only if it presents the certificate whose fingerprint was pinned,
/// and this side proves itself with a client certificate the agent has been told to allow.
/// </summary>
public sealed class RunnerClient : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(30);
    // A backup holds a project's whole history and may take far longer to send than a working copy.
    private static readonly TimeSpan BackupTimeout = TimeSpan.FromHours(12);
    private readonly HttpClient _http;
    private readonly string _clientFingerprint;

    public RunnerClient(Uri agent, X509Certificate2 clientCertificate, string agentFingerprint)
    {
        if (agent.Scheme != Uri.UriSchemeHttps) throw new RunnerException("The agent address must start with https://.");
        string pinned = Fingerprints.Normalize(agentFingerprint);
        if (!Fingerprints.IsValid(pinned)) throw new RunnerException("The agent fingerprint must be 64 hex characters.");
        _clientFingerprint = Fingerprints.Of(clientCertificate);

        var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ClientCertificates = [clientCertificate],
                // The certificate was made by the agent itself, so its fingerprint is the only thing worth checking.
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate is not null && Fingerprints.Of(new X509Certificate2(certificate)) == pinned,
            },
        };
        // Each call sets its own limit, because a backup needs a much longer one than a command.
        _http = new HttpClient(handler) { BaseAddress = agent, Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    }

    public Task<AgentInfo> InfoAsync(CancellationToken cancel = default) => GetAsync<AgentInfo>("api/info", cancel);

    public async Task<JobView> StartJobAsync(JobRequest request, CancellationToken cancel = default)
    {
        if (request.UseAppStoreConnectKey) await RequireAppStoreConnectKeyAsync(cancel);
        return await SendAsync<JobView>(HttpMethod.Post, "api/jobs", JsonContent.Create(request, options: RunnerJson.Options), cancel);
    }

    /// <summary>An agent from before this feature would ignore the request for the key and run the job without it.</summary>
    private async Task RequireAppStoreConnectKeyAsync(CancellationToken cancel)
    {
        if (string.IsNullOrEmpty((await InfoAsync(cancel)).AppStoreConnectKeyId))
            throw new RunnerException("The host has no App Store Connect key. Its owner must run there, in a terminal: MacRunner.Agent asc-key set "
                + "<key id> <issuer id> <path to the AuthKey .p8 file>. If the agent does not know that command, it must be updated first.");
    }

    public Task<JobView> JobAsync(string id, int tailLines, CancellationToken cancel = default) =>
        GetAsync<JobView>($"api/jobs/{Uri.EscapeDataString(id)}?tail={tailLines}", cancel);

    public Task<IReadOnlyList<JobView>> JobsAsync(CancellationToken cancel = default) => GetAsync<IReadOnlyList<JobView>>("api/jobs", cancel);

    public Task<JobView> StopJobAsync(string id, CancellationToken cancel = default) =>
        SendAsync<JobView>(HttpMethod.Delete, $"api/jobs/{Uri.EscapeDataString(id)}", null, cancel);

    /// <summary>Has the agent call the App Store Connect API with the key it keeps.</summary>
    public async Task<AppStoreConnectAnswer> AppStoreConnectAsync(AppStoreConnectRequest request, CancellationToken cancel = default)
    {
        await RequireAppStoreConnectKeyAsync(cancel);
        return await SendAsync<AppStoreConnectAnswer>(HttpMethod.Post, "api/appstoreconnect", JsonContent.Create(request, options: RunnerJson.Options), cancel);
    }

    /// <summary>Sends a local folder to a workspace on the agent and returns how many files arrived.</summary>
    public async Task<int> PushAsync(string localFolder, string workspace, bool clean, CancellationToken cancel = default)
    {
        string temp = Path.GetTempFileName();
        try
        {
            await using (var file = File.Create(temp)) FolderZip.Create(localFolder, file);
            await using var upload = File.OpenRead(temp);
            var content = new StreamContent(upload);
            content.Headers.ContentType = new("application/zip");
            return await SendAsync<int>(HttpMethod.Put, $"api/workspaces/{Uri.EscapeDataString(workspace)}/files?clean={(clean ? "true" : "false")}", content, cancel);
        }
        finally { File.Delete(temp); }
    }

    /// <summary>Brings a workspace (or a folder inside it) back, overwriting local files of the same name.</summary>
    public Task<int> PullAsync(string workspace, string? subfolder, string localFolder, CancellationToken cancel = default) =>
        DownloadAsync($"api/workspaces/{Uri.EscapeDataString(workspace)}/files?path={Uri.EscapeDataString(subfolder ?? "")}", localFolder, cancel);

    /// <summary>
    /// Sends a whole local project folder to the agent to be kept as a dated copy. Version-control data goes too;
    /// folders a build brings back are left out unless <paramref name="everything"/> is set.
    /// </summary>
    /// <returns>The copy as the agent stored it, how many files it holds, and the folders that were left out.</returns>
    public async Task<BackupResult> BackupAsync(string localFolder, string name, bool everything, CancellationToken cancel = default)
    {
        string temp = Path.GetTempFileName();
        try
        {
            int files;
            var leftOut = new List<string>();
            await using (var file = File.Create(temp)) files = FolderZip.Create(localFolder, file, everything ? FolderZip.NoFolders : FolderZip.RebuiltFolders, leftOut);
            if (files == 0) throw new InvalidRequestException("There is nothing to back up in " + localFolder + ".");
            await using var upload = File.OpenRead(temp);
            var content = new StreamContent(upload);
            content.Headers.ContentType = new("application/zip");
            var saved = await SendAsync<BackupView>(HttpMethod.Put, $"api/backups/{Uri.EscapeDataString(name)}", content, cancel, BackupTimeout);
            return new BackupResult(saved, files, leftOut);
        }
        finally { File.Delete(temp); }
    }

    public Task<IReadOnlyList<BackupView>> BackupsAsync(CancellationToken cancel = default) => GetAsync<IReadOnlyList<BackupView>>("api/backups", cancel);

    /// <summary>
    /// Unpacks a backup into a local folder that is empty or does not exist yet, so a restore can never overwrite
    /// newer work. No version means the newest copy.
    /// </summary>
    public async Task<int> RestoreAsync(string name, string? version, string localFolder, CancellationToken cancel = default)
    {
        string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localFolder));
        RequireEmpty(target);
        string wanted = string.IsNullOrWhiteSpace(version) ? "latest" : version;
        // Unpacked beside the target and moved in whole, so a restore that fails part-way leaves nothing behind.
        string unpacked = target + ".restoring-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            int files = await DownloadAsync($"api/backups/{Uri.EscapeDataString(name)}/{Uri.EscapeDataString(wanted)}", unpacked, cancel, BackupTimeout);
            RequireEmpty(target);
            if (Directory.Exists(target)) Directory.Delete(target);
            Directory.Move(unpacked, target);
            return files;
        }
        finally
        {
            if (Directory.Exists(unpacked)) Directory.Delete(unpacked, recursive: true);
        }
    }

    private static void RequireEmpty(string folder)
    {
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
            throw new InvalidRequestException("The folder " + folder + " is not empty. Restore into a new or empty folder, then move what is needed.");
    }

    /// <summary>Fetches a zip from the agent and unpacks it into the local folder.</summary>
    private async Task<int> DownloadAsync(string path, string localFolder, CancellationToken cancel, TimeSpan? limit = null)
    {
        string temp = Path.GetTempFileName();
        try
        {
            using (var response = await CallAsync(new HttpRequestMessage(HttpMethod.Get, path), cancel, limit))
            {
                if (!response.IsSuccessStatusCode) throw await FailureAsync(response, cancel);
                await using var file = File.Create(temp);
                await response.Content.CopyToAsync(file, cancel);
            }
            await using var download = File.OpenRead(temp);
            return FolderZip.Extract(download, localFolder);
        }
        finally { File.Delete(temp); }
    }

    private Task<T> GetAsync<T>(string path, CancellationToken cancel) => SendAsync<T>(HttpMethod.Get, path, null, cancel);

    private async Task<T> SendAsync<T>(HttpMethod method, string path, HttpContent? content, CancellationToken cancel, TimeSpan? limit = null)
    {
        using var response = await CallAsync(new HttpRequestMessage(method, path) { Content = content }, cancel, limit);
        if (!response.IsSuccessStatusCode) throw await FailureAsync(response, cancel);
        var body = await response.Content.ReadFromJsonAsync<ApiResponse<T>>(RunnerJson.Options, cancel);
        if (body is not { Success: true } || body.Data is null) throw new RunnerException(body?.Error ?? "The agent sent an empty answer.");
        return body.Data;
    }

    /// <param name="limit">How long the agent may take to start answering; <see cref="Timeout"/> when not given.</param>
    private async Task<HttpResponseMessage> CallAsync(HttpRequestMessage request, CancellationToken cancel, TimeSpan? limit = null)
    {
        using var timed = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timed.CancelAfter(limit ?? Timeout);
        try { return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timed.Token); }
        catch (HttpRequestException e) when (e.InnerException is AuthenticationException)
        {
            throw new RunnerException("The agent's certificate does not match the pinned fingerprint, or it refused this computer's certificate ("
                + _clientFingerprint + ").", e);
        }
        catch (HttpRequestException e) { throw new RunnerException("The agent at " + _http.BaseAddress + " could not be reached: " + e.Message, e); }
        catch (OperationCanceledException e) when (!cancel.IsCancellationRequested) { throw new RunnerException("The agent did not answer in time.", e); }
    }

    private async Task<RunnerException> FailureAsync(HttpResponseMessage response, CancellationToken cancel)
    {
        string? error = null;
        try { error = (await response.Content.ReadFromJsonAsync<ApiResponse<object>>(RunnerJson.Options, cancel))?.Error; }
        catch (Exception e) when (e is System.Text.Json.JsonException or NotSupportedException) { }

        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            return new RunnerException("The agent does not allow this computer. On the agent run: MacRunner.Agent allow " + _clientFingerprint + " <name>");
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed && error is null)
            return new RunnerException("The agent on the host does not know this request. It is an older version and must be updated first.");
        return new RunnerException(error ?? $"The agent answered {(int)response.StatusCode}.");
    }

    public void Dispose() => _http.Dispose();
}
