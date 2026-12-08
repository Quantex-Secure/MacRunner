using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using MacRunner.Core;

namespace MacRunner.Agent;

/// <summary>
/// Passes a caller's request on to the App Store Connect API, signed with the key kept on this machine. The caller
/// gets Apple's answer and never the key or the token made from it.
/// </summary>
public sealed partial class AppStoreConnectApi(AgentOptions options, AppStoreConnectKeyStore keys, ILogger<AppStoreConnectApi> log) : IDisposable
{
    private const int TimeoutSeconds = 60;
    private const int MaxBodyLength = 1_000_000;
    private const int MaxAnswerLength = 1_000_000;

    // A versioned API path with an optional query: nothing that could name another server.
    [GeneratedRegex(@"^/v[1-9]/[A-Za-z0-9._~\-/]*(\?[A-Za-z0-9._~\-/\[\]=&%,:+*@!]*)?\z")]
    private static partial Regex ValidPath();

    // No redirects: the token must never follow one to another server.
    private readonly HttpClient _http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(TimeoutSeconds) };
    private readonly HashSet<string> _methods = options.AppStoreConnectMethods
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(m => m.ToUpperInvariant()).ToHashSet();

    public async Task<AppStoreConnectAnswer> SendAsync(AppStoreConnectRequest request, CancellationToken cancel)
    {
        string method = (request.Method ?? "").Trim().ToUpperInvariant();
        if (!_methods.Contains(method))
            throw new InvalidRequestException($"This machine allows only {string.Join(", ", _methods.Order())} on App Store Connect. Its owner can change Agent:AppStoreConnectMethods.");
        if (request.Path is null || !ValidPath().IsMatch(request.Path) || request.Path.Contains("..", StringComparison.Ordinal))
            throw new InvalidRequestException("Give the API path with its version, for example /v1/apps?limit=20.");
        if (request.Body is { Length: > MaxBodyLength }) throw new InvalidRequestException("The request body is too long.");

        var key = keys.Require();
        using var message = new HttpRequestMessage(new HttpMethod(method), options.AppStoreConnectUrl.TrimEnd('/') + request.Path);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AppStoreConnectKeyStore.Token(key, DateTimeOffset.UtcNow));
        if (!string.IsNullOrEmpty(request.Body)) message.Content = new StringContent(request.Body, Encoding.UTF8, "application/json");

        try
        {
            using var response = await _http.SendAsync(message, cancel);
            string answer = await response.Content.ReadAsStringAsync(cancel);
            log.LogInformation("App Store Connect {Method} {Path}: {Status}", method, request.Path, (int)response.StatusCode);
            return new AppStoreConnectAnswer((int)response.StatusCode,
                answer.Length > MaxAnswerLength ? answer[..MaxAnswerLength] + "\n... cut off: ask for fewer fields or a smaller limit." : answer);
        }
        catch (HttpRequestException e) { throw new InvalidRequestException("App Store Connect could not be reached from this machine: " + e.Message); }
        catch (TaskCanceledException) when (!cancel.IsCancellationRequested) { throw new InvalidRequestException("App Store Connect did not answer in time."); }
    }

    public void Dispose() => _http.Dispose();
}
