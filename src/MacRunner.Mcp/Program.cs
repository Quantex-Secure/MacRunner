using MacRunner.Core;
using MacRunner.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Setup commands, run by the user in a terminal:
//   MacRunner.Mcp fingerprint                              this computer's fingerprint, for the agent's allow-list
//   MacRunner.Mcp add-host <name> <https://host:7444> <agent fingerprint>
//   MacRunner.Mcp remove-host <name>        MacRunner.Mcp hosts
// With no command it is the MCP server Claude Code talks to over standard input and output.
string command = args.Length > 0 ? args[0].ToLowerInvariant() : "";
if (command is "fingerprint" or "add-host" or "remove-host" or "hosts")
{
    using var store = new HostStore();
    return SetupCommand(command, args[1..], store);
}

var builder = Host.CreateApplicationBuilder(args);
// Standard output carries the protocol, so every log line goes to standard error.
builder.Logging.AddConsole(console => console.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Services.AddSingleton(new HostStore());
builder.Services.AddMcpServer().WithStdioServerTransport().WithTools<RunnerTools>().WithTools<XcodeTools>().WithTools<AppStoreConnectTools>().WithTools<BackupTools>();
await builder.Build().RunAsync();
return 0;

static int SetupCommand(string command, string[] rest, HostStore store)
{
    var hosts = store.Read();
    switch (command)
    {
        case "fingerprint":
            Console.WriteLine(store.ClientFingerprint);
            return 0;
        case "hosts":
            foreach (var h in hosts) Console.WriteLine($"{h.Name}  {h.Url}  {h.Fingerprint}");
            if (hosts.Count == 0) Console.WriteLine("No host is set up.");
            return 0;
        case "add-host" when rest.Length == 3:
            string fingerprint = Fingerprints.Normalize(rest[2]);
            if (!Uri.TryCreate(rest[1], UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps || !Fingerprints.IsValid(fingerprint))
            {
                Console.Error.WriteLine("Give an https:// address and the agent's 64-character fingerprint.");
                return 1;
            }
            hosts.RemoveAll(h => h.Name.Equals(rest[0], StringComparison.OrdinalIgnoreCase));
            hosts.Add(new RunnerHost(rest[0], url.ToString(), fingerprint));
            store.Write(hosts);
            Console.WriteLine($"Saved {rest[0]}. On that machine run: MacRunner.Agent allow {store.ClientFingerprint} {Environment.MachineName}");
            return 0;
        case "remove-host" when rest.Length == 1:
            int removed = hosts.RemoveAll(h => h.Name.Equals(rest[0], StringComparison.OrdinalIgnoreCase));
            store.Write(hosts);
            Console.WriteLine(removed > 0 ? "Removed." : "There was no host of that name.");
            return 0;
        default:
            Console.Error.WriteLine("Usage: fingerprint | hosts | add-host <name> <https://host:7444> <agent fingerprint> | remove-host <name>");
            return 1;
    }
}
