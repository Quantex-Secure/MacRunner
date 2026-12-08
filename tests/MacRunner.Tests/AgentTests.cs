using System.IO.Compression;
using System.Security.Cryptography.X509Certificates;
using MacRunner.Agent;
using MacRunner.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace MacRunner.Tests;

/// <summary>Starts the real agent on a free loopback port with its data in a temporary folder.</summary>
public sealed class AgentFixture : IAsyncLifetime
{
    private WebApplication? _app;

    public string Folder { get; } = Path.Combine(Path.GetTempPath(), "macrunner-tests-" + Guid.NewGuid().ToString("N"));
    public string DataPath => Path.Combine(Folder, "agent");
    public Uri Address { get; private set; } = null!;
    public string AgentFingerprint { get; private set; } = "";
    public X509Certificate2 Allowed { get; private set; } = null!;
    public X509Certificate2 Stranger { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        _app = AgentApp.Build(["--Agent:Port=0", "--Agent:DataPath=" + DataPath, "--Logging:LogLevel:Default=Warning"]);
        await _app.StartAsync();
        int port = new Uri(_app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
        Address = new Uri($"https://localhost:{port}/");

        using var agentCertificate = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(DataPath, "agent.crt.pem"));
        AgentFingerprint = Fingerprints.Of(agentCertificate);
        Allowed = LocalIdentity.LoadOrCreate(Path.Combine(Folder, "allowed"), "client", "allowed", forServer: false);
        Stranger = LocalIdentity.LoadOrCreate(Path.Combine(Folder, "stranger"), "client", "stranger", forServer: false);
        new AccessList(DataPath).Write([new AllowedCertificate("tests", Fingerprints.Of(Allowed))]);
    }

    public RunnerClient Client() => new(Address, Allowed, AgentFingerprint);

    public string NewLocalFolder() => Directory.CreateDirectory(Path.Combine(Folder, "local-" + Guid.NewGuid().ToString("N"))).FullName;

    public async Task DisposeAsync()
    {
        if (_app is not null) { await _app.StopAsync(); await _app.DisposeAsync(); }
        Allowed.Dispose();
        Stranger.Dispose();
        try { Directory.Delete(Folder, recursive: true); }
        catch (IOException) { /* A log file may still be closing; the temp folder is cleaned up by the system. */ }
    }
}

public sealed class AgentTests(AgentFixture agent) : IClassFixture<AgentFixture>
{
    private static readonly string Sleep = OperatingSystem.IsWindows() ? "Start-Sleep -Seconds 60" : "sleep 60";

    private async Task<string> WorkspaceWithFileAsync(RunnerClient client)
    {
        string name = "ws-" + Guid.NewGuid().ToString("N")[..8];
        string local = agent.NewLocalFolder();
        File.WriteAllText(Path.Combine(local, "hello.txt"), "hi");
        await client.PushAsync(local, name, clean: false);
        return name;
    }

    [Fact]
    public async Task Info_IsReturned_ToAnAllowedCertificate()
    {
        using var client = agent.Client();

        var info = await client.InfoAsync();

        Assert.Equal(Environment.MachineName, info.Machine);
        Assert.StartsWith(agent.DataPath, info.WorkspaceRoot);
    }

    [Fact]
    public async Task Request_IsRefused_WhenTheCertificateIsNotOnTheAllowList()
    {
        using var client = new RunnerClient(agent.Address, agent.Stranger, agent.AgentFingerprint);

        var error = await Assert.ThrowsAsync<RunnerException>(() => client.InfoAsync());

        Assert.Contains("does not allow this computer", error.Message);
        Assert.Contains(Fingerprints.Of(agent.Stranger), error.Message);
    }

    [Fact]
    public async Task Connection_Fails_WhenTheAgentFingerprintDoesNotMatchThePin()
    {
        using var client = new RunnerClient(agent.Address, agent.Allowed, new string('A', Fingerprints.Length));

        await Assert.ThrowsAsync<RunnerException>(() => client.InfoAsync());
    }

    [Fact]
    public void Client_RejectsPlainHttpAndShortFingerprints()
    {
        Assert.Throws<RunnerException>(() => new RunnerClient(new Uri("http://localhost:1/"), agent.Allowed, agent.AgentFingerprint));
        Assert.Throws<RunnerException>(() => new RunnerClient(agent.Address, agent.Allowed, "ABCD"));
    }

    [Fact]
    public async Task PushThenPull_RoundTripsFiles_AndLeavesBuildOutputBehind()
    {
        using var client = agent.Client();
        string local = agent.NewLocalFolder(), back = agent.NewLocalFolder();
        Directory.CreateDirectory(Path.Combine(local, "Sources", "App"));
        Directory.CreateDirectory(Path.Combine(local, "bin"));
        File.WriteAllText(Path.Combine(local, "Sources", "App", "main.swift"), "print(1)");
        File.WriteAllText(Path.Combine(local, "bin", "big.dll"), "binary");

        int sent = await client.PushAsync(local, "roundtrip", clean: true);
        int received = await client.PullAsync("roundtrip", null, back);

        Assert.Equal(1, sent);
        Assert.Equal(1, received);
        Assert.Equal("print(1)", File.ReadAllText(Path.Combine(back, "Sources", "App", "main.swift")));
        Assert.False(Directory.Exists(Path.Combine(back, "bin")));
    }

    [Fact]
    public async Task CleanPush_RemovesFilesThatAreNoLongerSent()
    {
        using var client = agent.Client();
        string first = agent.NewLocalFolder(), second = agent.NewLocalFolder(), back = agent.NewLocalFolder();
        File.WriteAllText(Path.Combine(first, "old.txt"), "old");
        File.WriteAllText(Path.Combine(second, "new.txt"), "new");

        await client.PushAsync(first, "cleaned", clean: false);
        await client.PushAsync(second, "cleaned", clean: true);
        await client.PullAsync("cleaned", null, back);

        Assert.False(File.Exists(Path.Combine(back, "old.txt")));
        Assert.True(File.Exists(Path.Combine(back, "new.txt")));
    }

    [Fact]
    public async Task Command_RunsInTheWorkspace_AndReturnsItsOutputAndExitCode()
    {
        using var client = agent.Client();
        string workspace = await WorkspaceWithFileAsync(client);
        string list = OperatingSystem.IsWindows() ? "Get-ChildItem -Name; exit 3" : "ls; exit 3";

        var job = await client.StartJobAsync(new JobRequest(workspace, null, list, null, WaitSeconds: 60));

        Assert.Equal(JobState.Exited, job.State);
        Assert.Equal(3, job.ExitCode);
        Assert.Contains("hello.txt", job.LogTail);
    }

    [Fact]
    public async Task BackgroundJob_ReturnsAtOnce_AndCanBeStopped()
    {
        using var client = agent.Client();
        string workspace = await WorkspaceWithFileAsync(client);

        var started = await client.StartJobAsync(new JobRequest(workspace, null, Sleep, null));
        var listed = await client.JobsAsync();
        var stopped = await client.StopJobAsync(started.Id);

        Assert.Equal(JobState.Running, started.State);
        Assert.Contains(listed, j => j.Id == started.Id);
        Assert.Equal(JobState.Stopped, stopped.State);
        Assert.NotNull(stopped.Ended);
    }

    [Fact]
    public async Task Job_IsRefused_WhenTheWorkspaceDoesNotExistOrNothingIsAsked()
    {
        using var client = agent.Client();
        string workspace = await WorkspaceWithFileAsync(client);

        var missing = await Assert.ThrowsAsync<RunnerException>(() => client.StartJobAsync(new JobRequest("never-pushed", null, "echo hi", null)));
        var nothing = await Assert.ThrowsAsync<RunnerException>(() => client.StartJobAsync(new JobRequest(workspace, null, null, null)));
        var both = await Assert.ThrowsAsync<RunnerException>(() => client.StartJobAsync(new JobRequest(workspace, null, "echo hi", "do it")));

        Assert.Contains("Push the project first", missing.Message);
        Assert.Contains("either a command or a task", nothing.Message);
        Assert.Contains("either a command or a task", both.Message);
    }

    [Theory]
    [InlineData("..", null)]
    [InlineData("a/b", null)]
    [InlineData("ok", "../../outside")]
    [InlineData("ok", "/etc")]
    public async Task Paths_OutsideTheWorkspace_AreRefused(string workspace, string? subfolder)
    {
        using var client = agent.Client();

        await Assert.ThrowsAsync<RunnerException>(() => client.StartJobAsync(new JobRequest(workspace, subfolder, "echo hi", null)));
    }

    [Fact]
    public async Task Upload_IsRefused_WhenTheArchiveHoldsAPathOutsideTheWorkspace()
    {
        using var handler = new HttpClientHandler
        {
            ClientCertificates = { agent.Allowed },
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        };
        using var http = new HttpClient(handler) { BaseAddress = agent.Address };
        using var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
        {
            await using var entry = zip.CreateEntry("../escaped.txt").Open();
            entry.Write("x"u8);
        }
        archive.Position = 0;

        using var response = await http.PutAsync("api/workspaces/zipslip/files", new StreamContent(archive));

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(File.Exists(Path.Combine(agent.DataPath, "workspaces", "escaped.txt")));
    }

    [Fact]
    public void Workspaces_AcceptOrdinaryNames_AndSubfolders()
    {
        var workspaces = new Workspaces(Path.Combine(agent.Folder, "names"));

        string folder = workspaces.Resolve("my-app-ios", "MyApp/Views");

        Assert.StartsWith(workspaces.Root, folder);
        Assert.EndsWith(Path.Combine("my-app-ios", "MyApp", "Views"), folder);
    }
}
