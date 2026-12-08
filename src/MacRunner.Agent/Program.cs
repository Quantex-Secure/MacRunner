using MacRunner.Agent;
using MacRunner.Core;

// Access commands edit the allow-list file; a running agent picks the change up by itself.
//   MacRunner.Agent allow <sha256> [name]     MacRunner.Agent remove <sha256>     MacRunner.Agent list
// The App Store Connect key is stored the same way, at this machine, so it never travels over the network:
//   MacRunner.Agent asc-key set <key id> <issuer id> <AuthKey .p8 file>     MacRunner.Agent asc-key show     MacRunner.Agent asc-key remove
string command = args.Length > 0 ? args[0].ToLowerInvariant() : "";
if (command is "allow" or "remove" or "list" or "asc-key")
{
    var rest = args.Skip(1).TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
    string dataPath = AgentApp.Options(AgentApp.CreateBuilder(args.Skip(1 + rest.Length).ToArray()).Configuration).ResolveDataPath();
    LocalIdentity.CreatePrivateFolder(dataPath);
    return command == "asc-key"
        ? AppStoreConnectCommand(rest, new AppStoreConnectKeyStore(dataPath))
        : AccessCommand(command, rest, new AccessList(dataPath));
}

var app = AgentApp.Build(args);
await app.RunAsync();
return 0;

static int AppStoreConnectCommand(string[] rest, AppStoreConnectKeyStore keys)
{
    try
    {
        switch (rest.FirstOrDefault()?.ToLowerInvariant())
        {
            case "set" when rest.Length == 4:
                var saved = keys.Set(rest[1], rest[2], rest[3]);
                Console.WriteLine($"Saved key {saved.KeyId} in {saved.KeyPath}. A running agent uses it at once.");
                Console.WriteLine("The agent keeps its own copy: move the downloaded file somewhere safe or delete it.");
                return 0;
            case "show" when rest.Length == 1:
                var key = keys.Read();
                Console.WriteLine(key is null ? "No App Store Connect key is set up." : $"Key {key.KeyId}, issuer {key.IssuerId}, kept in {key.KeyPath}");
                return 0;
            case "remove" when rest.Length == 1:
                Console.WriteLine(keys.Remove() ? "Removed. To make the key itself useless, revoke it in App Store Connect." : "No App Store Connect key was set up.");
                return 0;
            default:
                Console.Error.WriteLine("Usage: asc-key set <key id> <issuer id> <path to the AuthKey .p8 file> | asc-key show | asc-key remove");
                return 1;
        }
    }
    catch (InvalidRequestException e)
    {
        Console.Error.WriteLine(e.Message);
        return 1;
    }
}

static int AccessCommand(string command, string[] rest, AccessList access)
{
    var allowed = access.Read();
    string fingerprint = Fingerprints.Normalize(rest.FirstOrDefault());
    if (command == "list")
    {
        foreach (var c in allowed) Console.WriteLine(c.Sha256 + "  " + c.Name);
        if (allowed.Count == 0) Console.WriteLine("No computer is allowed yet.");
        return 0;
    }
    if (!Fingerprints.IsValid(fingerprint))
    {
        Console.Error.WriteLine("Give the certificate's SHA-256 fingerprint: 64 hex characters.");
        return 1;
    }

    int removed = allowed.RemoveAll(c => Fingerprints.Normalize(c.Sha256) == fingerprint);
    if (command == "allow")
    {
        string name = rest.Length > 1 ? string.Join(' ', rest.Skip(1)) : "computer";
        allowed.Add(new AllowedCertificate(name, fingerprint));
        Console.WriteLine("Allowed " + name + ". It can now run commands on this machine.");
    }
    else Console.WriteLine(removed > 0 ? "Removed. That computer can no longer use this agent." : "That fingerprint was not on the list.");
    access.Write(allowed);
    return 0;
}
