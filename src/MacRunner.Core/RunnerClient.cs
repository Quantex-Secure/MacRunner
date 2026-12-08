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
        _http = new HttpClient(handler) { BaseAddress = agent, Timeout = Timeout };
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
    public async Task<int> PullAsync(string workspace, string? subfolder, string localFolder, CancellationToken cancel = default)
    {
        string path = $"api/workspaces/{Uri.EscapeDataString(workspace)}/files?path={Uri.EscapeDataString(subfolder ?? "")}";
        string temp = Path.GetTempFileName();
        try
        {
            using (var response = await CallAsync(new HttpRequestMessage(HttpMethod.Get, path), cancel))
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

    private async Task<T> SendAsync<T>(HttpMethod method, string path, HttpContent? content, CancellationToken cancel)
    {
        using var response = await CallAsync(new HttpRequestMessage(method, path) { Content = content }, cancel);
        if (!response.IsSuccessStatusCode) throw await FailureAsync(response, cancel);
        var body = await response.Content.ReadFromJsonAsync<ApiResponse<T>>(RunnerJson.Options, cancel);
        if (body is not { Success: true } || body.Data is null) throw new RunnerException(body?.Error ?? "The agent sent an empty answer.");
        return body.Data;
    }

    private async Task<HttpResponseMessage> CallAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        try { return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel); }
        catch (HttpRequestException e) when (e.InnerException is AuthenticationException)
        {
            throw new RunnerException("The agent's certificate does not match the pinned fingerprint, or it refused this computer's certificate ("
                + _clientFingerprint + ").", e);
        }
        catch (HttpRequestException e) { throw new RunnerException("The agent at " + _http.BaseAddress + " could not be reached: " + e.Message, e); }
        catch (TaskCanceledException e) when (!cancel.IsCancellationRequested) { throw new RunnerException("The agent did not answer in time.", e); }
    }

    private async Task<RunnerException> FailureAsync(HttpResponseMessage response, CancellationToken cancel)
    {
        string? error = null;
        try { error = (await response.Content.ReadFromJsonAsync<ApiResponse<object>>(RunnerJson.Options, cancel))?.Error; }
        catch (Exception e) when (e is System.Text.Json.JsonException or NotSupportedException) { }

        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            return new RunnerException("The agent does not allow this computer. On the agent run: MacRunner.Agent allow " + _clientFingerprint + " <name>");
        return new RunnerException(error ?? $"The agent answered {(int)response.StatusCode}.");
    }

    public void Dispose() => _http.Dispose();
}
