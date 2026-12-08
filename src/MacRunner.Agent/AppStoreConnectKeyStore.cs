using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using MacRunner.Core;

namespace MacRunner.Agent;

/// <summary>An App Store Connect API key kept on this machine. <see cref="KeyPath"/> is the private .p8 file.</summary>
public sealed record AppStoreConnectKey(string KeyId, string IssuerId, string KeyPath)
{
    /// <summary>The folder holding the key file, where altool looks when API_PRIVATE_KEYS_DIR names it.</summary>
    public string Folder => Path.GetDirectoryName(KeyPath)!;
}

/// <summary>
/// Keeps the App Store Connect API key that the machine's owner stored here from a terminal. The key is never
/// sent to a caller: the agent signs API requests with it, and hands its location to jobs that ask for it.
/// </summary>
public sealed partial class AppStoreConnectKeyStore(string dataPath)
{
    public const string SetupHelp = "No App Store Connect key is set up on this machine. Its owner must run there, in a terminal: "
        + "MacRunner.Agent asc-key set <key id> <issuer id> <path to the AuthKey .p8 file>";
    public const string RemovedMark = "[App Store Connect key removed from output]";

    private const int TokenMinutes = 10;
    private const int KeyBits = 256;
    private const int ShortestSecretLine = 16;
    private const string Audience = "appstoreconnect-v1";

    private sealed record Document(string KeyId, string IssuerId);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [GeneratedRegex("^[A-Z0-9]{6,20}$")]
    private static partial Regex ValidKeyId();

    private readonly string _folder = Path.Combine(dataPath, "appstoreconnect");
    private string DocumentPath => Path.Combine(_folder, "key.json");

    public AppStoreConnectKey? Read()
    {
        if (!File.Exists(DocumentPath)) return null;
        Document? saved;
        try { saved = JsonSerializer.Deserialize<Document>(File.ReadAllText(DocumentPath), Json); }
        // Damaged or being replaced this instant: the same as no key, never a failed job.
        catch (Exception e) when (e is JsonException or IOException) { return null; }
        if (saved is null || !ValidKeyId().IsMatch(saved.KeyId ?? "")) return null;
        string keyPath = Path.Combine(_folder, $"AuthKey_{saved.KeyId}.p8");
        return File.Exists(keyPath) ? new AppStoreConnectKey(saved.KeyId!, saved.IssuerId, keyPath) : null;
    }

    public AppStoreConnectKey Require() => Read() ?? throw new InvalidRequestException(SetupHelp);

    /// <summary>Copies the .p8 file into the agent's private folder under the name Apple's tools expect.</summary>
    public AppStoreConnectKey Set(string keyId, string issuerId, string sourcePath)
    {
        keyId = keyId.Trim().ToUpperInvariant();
        if (!ValidKeyId().IsMatch(keyId)) throw new InvalidRequestException("The key ID is the short code shown next to the key in App Store Connect, such as 2X9R4HXF34.");
        if (!Guid.TryParse(issuerId, out var issuer)) throw new InvalidRequestException("The issuer ID is the long code above the key list in App Store Connect, such as 57246542-96fe-1a63-e053-0824d011072a.");
        if (!File.Exists(sourcePath)) throw new InvalidRequestException("There is no file " + sourcePath + ".");

        string pem = File.ReadAllText(sourcePath);
        using (var key = Load(pem))
        {
            if (key.KeySize != KeyBits) throw new InvalidRequestException("That file is not an App Store Connect key: it must hold a P-256 private key.");
        }

        LocalIdentity.CreatePrivateFolder(_folder);
        string keyPath = Path.Combine(_folder, $"AuthKey_{keyId}.p8");
        // Written beside the old key and swapped in, so a failure part-way leaves the old key working.
        LocalIdentity.WritePrivateFile(keyPath + ".tmp", pem);
        LocalIdentity.WritePrivateFile(DocumentPath + ".tmp", JsonSerializer.Serialize(new Document(keyId, issuer.ToString()), Json));
        File.Move(keyPath + ".tmp", keyPath, overwrite: true);
        File.Move(DocumentPath + ".tmp", DocumentPath, overwrite: true);
        foreach (string old in Directory.GetFiles(_folder, "AuthKey_*.p8").Where(f => !Path.GetFileName(f).Equals(Path.GetFileName(keyPath), StringComparison.Ordinal)))
            File.Delete(old);
        return new AppStoreConnectKey(keyId, issuer.ToString(), keyPath);
    }

    public bool Remove()
    {
        if (!Directory.Exists(_folder)) return false;
        string[] files = [.. Directory.GetFiles(_folder, "AuthKey_*.p8"), .. Directory.GetFiles(_folder, "key.json")];
        foreach (string file in files) File.Delete(file);
        return files.Length > 0;
    }

    /// <summary>A short-lived signed token that App Store Connect accepts as a login.</summary>
    public static string Token(AppStoreConnectKey key, DateTimeOffset now)
    {
        byte[] header = JsonSerializer.SerializeToUtf8Bytes(new { alg = "ES256", kid = key.KeyId, typ = "JWT" });
        byte[] claims = JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = key.IssuerId, iat = now.ToUnixTimeSeconds(), exp = now.AddMinutes(TokenMinutes).ToUnixTimeSeconds(), aud = Audience,
        });
        string signed = Base64Url.EncodeToString(header) + "." + Base64Url.EncodeToString(claims);
        using var ecdsa = Load(File.ReadAllText(key.KeyPath));
        byte[] signature = ecdsa.SignData(System.Text.Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return signed + "." + Base64Url.EncodeToString(signature);
    }

    /// <summary>The pieces of the key file that must never appear in a job's output.</summary>
    public static IReadOnlyList<string> SecretLines(AppStoreConnectKey key)
    {
        string[] file;
        try { file = File.ReadAllLines(key.KeyPath); }
        catch (IOException) { return []; }   // Removed a moment ago: nothing left to give away.
        var lines = file.Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("-----", StringComparison.Ordinal)).ToList();
        // The whole key on one line too, for output that has lost its line breaks.
        string[] secrets = [.. lines, string.Concat(lines)];
        return [.. secrets.Where(s => s.Length >= ShortestSecretLine).Distinct()];
    }

    private static ECDsa Load(string pem)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(pem);
            return key;
        }
        catch (Exception e) when (e is ArgumentException or CryptographicException)
        {
            key.Dispose();
            throw new InvalidRequestException("That file is not an App Store Connect key: it must be the AuthKey .p8 file downloaded from App Store Connect.");
        }
    }
}
