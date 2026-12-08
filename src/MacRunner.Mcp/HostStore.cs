using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using MacRunner.Core;

namespace MacRunner.Mcp;

public sealed record RunnerHost(string Name, string Url, string Fingerprint);

/// <summary>The machines this computer can send work to, and this computer's own certificate for logging in to them.</summary>
public sealed class HostStore : IDisposable
{
    private sealed record Document(List<RunnerHost> Hosts);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _folder;
    private readonly string _path;
    private readonly Lazy<X509Certificate2> _certificate;
    private readonly ConcurrentDictionary<string, RunnerClient> _clients = new(StringComparer.OrdinalIgnoreCase);

    public HostStore(string? folder = null)
    {
        // Not under AppData: Windows gives a packaged app (the Codex desktop app, for one) its own private copy of
        // AppData, so a server started by it would not see the hosts saved from a terminal.
        _folder = folder ?? DefaultFolder();
        _path = Path.Combine(_folder, "hosts.json");
        _certificate = new(() => LocalIdentity.LoadOrCreate(_folder, "client", "MacRunner client " + Environment.MachineName, forServer: false));
    }

    public const string HomeVariable = "MACRUNNER_HOME";

    private static string DefaultFolder()
    {
        string? chosen = Environment.GetEnvironmentVariable(HomeVariable);
        return string.IsNullOrWhiteSpace(chosen)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".macrunner")
            : chosen;
    }

    /// <summary>The folder holding hosts.json and this computer's certificate.</summary>
    public string Folder => _folder;

    public string ClientFingerprint => Fingerprints.Of(_certificate.Value);

    public List<RunnerHost> Read()
    {
        if (!File.Exists(_path)) return [];
        return JsonSerializer.Deserialize<Document>(File.ReadAllText(_path), Json)?.Hosts ?? [];
    }

    public void Write(List<RunnerHost> hosts)
    {
        LocalIdentity.CreatePrivateFolder(_folder);
        string temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new Document(hosts), Json));
        File.Move(temp, _path, overwrite: true);
    }

    /// <summary>The connection to a named host. With one host saved, the name may be left out.</summary>
    public RunnerClient Client(string? name)
    {
        var hosts = Read();
        if (hosts.Count == 0) throw new RunnerException($"No host is set up in {_folder}. Run: MacRunner.Mcp add-host <name> <https://address:7444> <agent fingerprint>");
        var host = string.IsNullOrWhiteSpace(name) && hosts.Count == 1
            ? hosts[0]
            : hosts.FirstOrDefault(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
              ?? throw new RunnerException($"There is no host named '{name}'. Known hosts: {string.Join(", ", hosts.Select(h => h.Name))}.");
        // Keyed by everything a connection depends on, so an edited host gets a new connection.
        return _clients.GetOrAdd(host.Name + "|" + host.Url + "|" + host.Fingerprint,
            _ => new RunnerClient(new Uri(host.Url), _certificate.Value, host.Fingerprint));
    }

    public void Dispose()
    {
        foreach (var client in _clients.Values) client.Dispose();
        if (_certificate.IsValueCreated) _certificate.Value.Dispose();
    }
}
