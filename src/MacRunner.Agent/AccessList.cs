using System.Text.Json;
using MacRunner.Core;

namespace MacRunner.Agent;

public sealed record AllowedCertificate(string Name, string Sha256);

/// <summary>Which client certificates may use this agent. The file is re-read when it changes, so no restart is needed.</summary>
public sealed class AccessList(string dataPath)
{
    private sealed record Document(List<AllowedCertificate> Certificates);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path = Path.Combine(dataPath, "allowed.json");
    private readonly Lock _gate = new();
    private DateTime _loaded;
    private HashSet<string> _fingerprints = [];

    public bool Allows(string fingerprint)
    {
        lock (_gate)
        {
            DateTime written = File.Exists(_path) ? File.GetLastWriteTimeUtc(_path) : DateTime.MinValue;
            if (written != _loaded)
            {
                _fingerprints = Read().Select(c => Fingerprints.Normalize(c.Sha256)).ToHashSet();
                _loaded = written;
            }
            return _fingerprints.Contains(fingerprint);
        }
    }

    public List<AllowedCertificate> Read()
    {
        if (!File.Exists(_path)) return [];
        return JsonSerializer.Deserialize<Document>(File.ReadAllText(_path), Json)?.Certificates ?? [];
    }

    public void Write(List<AllowedCertificate> certificates)
    {
        string temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new Document(certificates), Json));
        File.Move(temp, _path, overwrite: true);
    }
}
