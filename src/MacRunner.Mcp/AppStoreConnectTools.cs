using System.ComponentModel;
using MacRunner.Core;
using ModelContextProtocol.Server;

namespace MacRunner.Mcp;

/// <summary>App Store Connect, reached through the host that keeps the API key. This computer never holds the key.</summary>
[McpServerToolType]
public sealed class AppStoreConnectTools(HostStore hosts)
{
    private const string HostHelp = "Host name from list_hosts. May be left empty when only one host is set up.";
    // Long answers crowd out the conversation; the API can be asked for less.
    private const int MaxShownLength = 60_000;

    [McpServerTool(Name = "asc_request"), Description("Calls the App Store Connect API (api.appstoreconnect.apple.com) through the host, which signs the request with the API key its owner stored there. Use it for apps, builds and their processing state, TestFlight groups and testers, versions and metadata, bundle IDs, certificates, profiles and devices. The key and its token are never returned and are not needed: send only the path. The host's owner decides which methods are allowed (GET, POST and PATCH unless changed). Answers are JSON; keep them small with limit and fields[...] parameters.")]
    public async Task<string> Request(
        [Description("API path and query starting with the version, e.g. '/v1/apps?limit=20&fields[apps]=name,bundleId' or '/v1/builds?filter[app]=123&sort=-uploadedDate&limit=5'.")] string path,
        [Description("GET, POST, PATCH or DELETE.")] string method = "GET",
        [Description("JSON body for POST and PATCH, in the API's {\"data\":{...}} form.")] string? body = null,
        [Description(HostHelp)] string? host = null)
    {
        try
        {
            var answer = await hosts.Client(host).AppStoreConnectAsync(new AppStoreConnectRequest(method, path, body));
            string shown = answer.Body.Length > MaxShownLength
                ? answer.Body[..MaxShownLength] + "\n... cut off: ask for fewer fields or a smaller limit."
                : answer.Body;
            return $"HTTP {answer.Status}\n{shown}";
        }
        catch (RunnerException e) { return "ERROR: " + e.Message; }
    }
}
