using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using MacRunner.Agent;
using MacRunner.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MacRunner.Tests;

/// <summary>What the stand-in for Apple's server was last asked.</summary>
public sealed record SeenRequest(string Method, string PathAndQuery, string Authorization, string Body);

/// <summary>An agent that holds an App Store Connect key, with a local server standing in for Apple's.</summary>
public sealed class AppStoreConnectFixture : IAsyncLifetime
{
    public const string KeyId = "TESTKEY123";
    public const string AppleAnswer = """{"data":[{"type":"apps","id":"42"}]}""";

    private WebApplication? _apple, _agent;

    public string Folder { get; } = Path.Combine(Path.GetTempPath(), "macrunner-asc-tests-" + Guid.NewGuid().ToString("N"));
    public string DataPath => Path.Combine(Folder, "agent");
    public string IssuerId { get; } = Guid.NewGuid().ToString();
    public ECDsa Key { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    public string KeyPem { get; private set; } = "";
    public SeenRequest? Seen { get; private set; }
    public X509Certificate2 Allowed { get; private set; } = null!;
    private Uri Address { get; set; } = null!;
    private string AgentFingerprint { get; set; } = "";

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _apple = builder.Build();
        _apple.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body);
            Seen = new SeenRequest(context.Request.Method, context.Request.Path + context.Request.QueryString,
                context.Request.Headers.Authorization.ToString(), await reader.ReadToEndAsync());
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(AppleAnswer);
        });
        await _apple.StartAsync();

        Directory.CreateDirectory(Folder);
        KeyPem = Key.ExportPkcs8PrivateKeyPem();
        string downloaded = Path.Combine(Folder, "AuthKey_download.p8");
        File.WriteAllText(downloaded, KeyPem);
        new AppStoreConnectKeyStore(DataPath).Set(KeyId, IssuerId, downloaded);

        _agent = AgentApp.Build(["--Agent:Port=0", "--Agent:DataPath=" + DataPath, "--Logging:LogLevel:Default=Warning",
            "--Agent:AppStoreConnectUrl=" + FirstAddress(_apple),
            // Stands in for Claude Code: it prints the task it was given.
            "--Agent:ClaudeCommand=" + (OperatingSystem.IsWindows() ? "Write-Output" : "cat")]);
        await _agent.StartAsync();
        Address = new Uri($"https://localhost:{new Uri(FirstAddress(_agent)).Port}/");

        using var agentCertificate = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(DataPath, "agent.crt.pem"));
        AgentFingerprint = Fingerprints.Of(agentCertificate);
        Allowed = LocalIdentity.LoadOrCreate(Path.Combine(Folder, "allowed"), "client", "allowed", forServer: false);
        new AccessList(DataPath).Write([new AllowedCertificate("tests", Fingerprints.Of(Allowed))]);
    }

    private static string FirstAddress(WebApplication app) =>
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

    public RunnerClient Client() => new(Address, Allowed, AgentFingerprint);

    public async Task<string> WorkspaceAsync(RunnerClient client)
    {
        string name = "ws-" + Guid.NewGuid().ToString("N")[..8];
        string local = Directory.CreateDirectory(Path.Combine(Folder, "local-" + name)).FullName;
        File.WriteAllText(Path.Combine(local, "hello.txt"), "hi");
        await client.PushAsync(local, name, clean: false);
        return name;
    }

    public async Task DisposeAsync()
    {
        foreach (var app in new[] { _agent, _apple })
        {
            if (app is not null) { await app.StopAsync(); await app.DisposeAsync(); }
        }
        Allowed.Dispose();
        Key.Dispose();
        try { Directory.Delete(Folder, recursive: true); }
        catch (IOException) { /* A log file may still be closing; the temp folder is cleaned up by the system. */ }
    }
}

public sealed class AppStoreConnectTests(AppStoreConnectFixture agent) : IClassFixture<AppStoreConnectFixture>
{
    private const int LongestTokenMinutes = 20;

    private static string Print(string variable) => OperatingSystem.IsWindows() ? $"Write-Output \"value=[$env:{variable}]\"" : $"echo \"value=[${variable}]\"";

    private static JsonElement Part(string token, int index) =>
        JsonDocument.Parse(Base64Url.DecodeFromChars(token.Split('.')[index])).RootElement;

    [Fact]
    public async Task Request_ReachesApple_SignedWithTheStoredKey_AndReturnsOnlyTheAnswer()
    {
        using var client = agent.Client();

        var answer = await client.AppStoreConnectAsync(new AppStoreConnectRequest("get", "/v1/apps?limit=5&fields[apps]=name,bundleId"));

        var seen = agent.Seen!;
        string token = seen.Authorization["Bearer ".Length..];
        string[] parts = token.Split('.');
        Assert.Equal(200, answer.Status);
        Assert.Equal(AppStoreConnectFixture.AppleAnswer, answer.Body);
        Assert.Equal("GET", seen.Method);
        Assert.Equal("/v1/apps?limit=5&fields[apps]=name,bundleId", seen.PathAndQuery);
        Assert.Equal("ES256", Part(token, 0).GetProperty("alg").GetString());
        Assert.Equal(AppStoreConnectFixture.KeyId, Part(token, 0).GetProperty("kid").GetString());
        Assert.Equal(agent.IssuerId, Part(token, 1).GetProperty("iss").GetString());
        Assert.Equal("appstoreconnect-v1", Part(token, 1).GetProperty("aud").GetString());
        Assert.InRange(Part(token, 1).GetProperty("exp").GetInt64() - Part(token, 1).GetProperty("iat").GetInt64(), 1, LongestTokenMinutes * 60);
        Assert.True(agent.Key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Base64Url.DecodeFromChars(parts[2]),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    [Fact]
    public async Task Request_PassesTheBodyOn_ForAWrite()
    {
        using var client = agent.Client();
        const string body = """{"data":{"type":"betaGroups"}}""";

        await client.AppStoreConnectAsync(new AppStoreConnectRequest("POST", "/v1/betaGroups", body));

        Assert.Equal("POST", agent.Seen!.Method);
        Assert.Equal(body, agent.Seen.Body);
    }

    [Theory]
    [InlineData("DELETE", "/v1/certificates/1")]
    [InlineData("GET", "//evil.example/v1/apps")]
    [InlineData("GET", "https://evil.example/v1/apps")]
    [InlineData("GET", "/v1/../../secrets")]
    [InlineData("GET", "/v1/apps\r\nX-Injected: 1")]
    [InlineData("GET", "apps")]
    public async Task Request_IsRefused_WhenTheMethodIsNotAllowedOrThePathIsNotAnApiPath(string method, string path)
    {
        using var client = agent.Client();

        await Assert.ThrowsAsync<RunnerException>(() => client.AppStoreConnectAsync(new AppStoreConnectRequest(method, path)));
    }

    [Fact]
    public async Task Info_NamesTheKey_ButNotItsContents()
    {
        using var client = agent.Client();

        var info = await client.InfoAsync();

        Assert.Equal(AppStoreConnectFixture.KeyId, info.AppStoreConnectKeyId);
        Assert.Equal(agent.IssuerId, info.AppStoreConnectIssuerId);
    }

    [Fact]
    public async Task DelegatedTask_IsToldWhereTheKeyIs_OnlyWhenItAsksForIt()
    {
        using var client = agent.Client();
        string workspace = await agent.WorkspaceAsync(client);

        var with = await client.StartJobAsync(new JobRequest(workspace, null, null, "Upload the build.", WaitSeconds: 60, UseAppStoreConnectKey: true));
        var without = await client.StartJobAsync(new JobRequest(workspace, null, null, "Upload the build.", WaitSeconds: 60));

        Assert.Contains("Upload the build.", with.LogTail);
        Assert.Contains("$" + AppStoreConnectVariables.IssuerId, with.LogTail);
        Assert.Contains("Upload the build.", without.LogTail);
        Assert.DoesNotContain(AppStoreConnectVariables.IssuerId, without.LogTail);
    }

    [Fact]
    public async Task Job_GetsTheKeyLocation_OnlyWhenItAsksForIt()
    {
        using var client = agent.Client();
        string workspace = await agent.WorkspaceAsync(client);

        var with = await client.StartJobAsync(new JobRequest(workspace, null, Print(AppStoreConnectVariables.KeyId), null, WaitSeconds: 60, UseAppStoreConnectKey: true));
        var path = await client.StartJobAsync(new JobRequest(workspace, null, Print(AppStoreConnectVariables.KeyPath), null, WaitSeconds: 60, UseAppStoreConnectKey: true));
        var without = await client.StartJobAsync(new JobRequest(workspace, null, Print(AppStoreConnectVariables.KeyPath), null, WaitSeconds: 60));

        Assert.Contains($"value=[{AppStoreConnectFixture.KeyId}]", with.LogTail);
        Assert.Contains($"AuthKey_{AppStoreConnectFixture.KeyId}.p8]", path.LogTail);
        Assert.Contains("value=[]", without.LogTail);
    }

    [Fact]
    public async Task JobOutput_NeverShowsTheKey_EvenWhenACommandPrintsTheFile()
    {
        using var client = agent.Client();
        string workspace = await agent.WorkspaceAsync(client);
        string keyFile = Path.Combine(agent.DataPath, "appstoreconnect", $"AuthKey_{AppStoreConnectFixture.KeyId}.p8");
        string print = OperatingSystem.IsWindows() ? $"Get-Content -LiteralPath '{keyFile}'" : $"cat '{keyFile}'";

        var job = await client.StartJobAsync(new JobRequest(workspace, null, print, null, WaitSeconds: 60));

        string[] secretLines = agent.KeyPem.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("-----")).ToArray();
        Assert.Equal(JobState.Exited, job.State);
        Assert.Contains(AppStoreConnectKeyStore.RemovedMark, job.LogTail);
        Assert.All(secretLines, line => Assert.DoesNotContain(line, job.LogTail));
    }
}

public sealed class AppStoreConnectWithoutKeyTests(AgentFixture agent) : IClassFixture<AgentFixture>
{
    [Fact]
    public async Task RequestAndJob_ExplainTheSetup_WhenNoKeyIsStored()
    {
        using var client = agent.Client();
        string local = agent.NewLocalFolder();
        File.WriteAllText(Path.Combine(local, "hello.txt"), "hi");
        await client.PushAsync(local, "no-key", clean: false);

        var request = await Assert.ThrowsAsync<RunnerException>(() => client.AppStoreConnectAsync(new AppStoreConnectRequest("GET", "/v1/apps")));
        var job = await Assert.ThrowsAsync<RunnerException>(() => client.StartJobAsync(new JobRequest("no-key", null, "echo hi", null, UseAppStoreConnectKey: true)));
        var info = await client.InfoAsync();

        Assert.Contains("asc-key set", request.Message);
        Assert.Contains("asc-key set", job.Message);
        Assert.Null(info.AppStoreConnectKeyId);
        Assert.Null(info.AppStoreConnectIssuerId);
    }

    [Fact]
    public void Store_RefusesWhatIsNotAKey_AndForgetsAKeyOnRemove()
    {
        var store = new AppStoreConnectKeyStore(Path.Combine(agent.Folder, "store-" + Guid.NewGuid().ToString("N")));
        string notAKey = Path.Combine(agent.NewLocalFolder(), "notes.txt"), real = Path.Combine(agent.NewLocalFolder(), "AuthKey.p8");
        File.WriteAllText(notAKey, "hello");
        using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256)) File.WriteAllText(real, key.ExportPkcs8PrivateKeyPem());
        string issuer = Guid.NewGuid().ToString();

        Assert.Throws<InvalidRequestException>(() => store.Set("ABC123DEFG", issuer, notAKey));
        Assert.Throws<InvalidRequestException>(() => store.Set("../escape", issuer, real));
        Assert.Throws<InvalidRequestException>(() => store.Set("ABC123DEFG", "not-an-issuer", real));
        Assert.Null(store.Read());

        var saved = store.Set("abc123defg", issuer, real);
        Assert.Equal("ABC123DEFG", store.Read()!.KeyId);
        Assert.EndsWith("AuthKey_ABC123DEFG.p8", saved.KeyPath);
        Assert.True(store.Remove());
        Assert.Null(store.Read());
        Assert.False(File.Exists(saved.KeyPath));
    }
}
