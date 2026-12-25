using System.Runtime.InteropServices;
using System.Security.Authentication;
using MacRunner.Core;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace MacRunner.Agent;

public static class AgentApp
{
    // Room for a whole project folder in one upload.
    private const long MaxUploadBytes = 1024L * 1024 * 1024;
    private const int MaxConnections = 20;
    // A backup carries a project's whole history, so it may be far larger than a working copy.
    private const long MaxBackupBytes = 50L * 1024 * 1024 * 1024;

    internal static WebApplicationBuilder CreateBuilder(string[] args) =>
        WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });

    internal static AgentOptions Options(IConfiguration configuration) =>
        configuration.GetSection(AgentOptions.SectionName).Get<AgentOptions>() ?? new AgentOptions();

    public static WebApplication Build(string[] args)
    {
        var builder = CreateBuilder(args);
        var options = Options(builder.Configuration);
        string dataPath = options.ResolveDataPath();
        LocalIdentity.CreatePrivateFolder(dataPath);

        var certificate = LocalIdentity.LoadOrCreate(dataPath, "agent", "MacRunner agent " + Environment.MachineName, forServer: true);
        var workspaces = new Workspaces(options.ResolveWorkspaceRoot());
        var access = new AccessList(dataPath);
        var backups = new Backups(options.ResolveBackupRoot(), options.BackupsKept);

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = MaxUploadBytes;
            kestrel.Limits.MaxConcurrentConnections = MaxConnections;
            kestrel.ListenAnyIP(options.Port, listen => listen.UseHttps(https =>
            {
                https.ServerCertificate = certificate;
                https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                // Every caller must present a certificate; the allow-list below decides which ones get in.
                https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                https.AllowAnyClientCertificate();
            }));
        });
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(workspaces);
        builder.Services.AddSingleton(access);
        builder.Services.AddSingleton(backups);
        var appStoreConnectKeys = new AppStoreConnectKeyStore(dataPath);
        builder.Services.AddSingleton(appStoreConnectKeys);
        builder.Services.AddSingleton<AppStoreConnectApi>();
        builder.Services.AddSingleton(services => new JobManager(options, workspaces, appStoreConnectKeys, dataPath, services.GetRequiredService<ILogger<JobManager>>()));
        builder.Services.ConfigureHttpJsonOptions(json => json.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            var presented = context.Connection.ClientCertificate;
            string fingerprint = presented is null ? "" : Fingerprints.Of(presented);
            if (presented is null || !access.Allows(fingerprint))
            {
                app.Logger.LogWarning("Refused {Remote}: its certificate is not allowed. To allow it run: MacRunner.Agent allow {Fingerprint} <name>",
                    context.Connection.RemoteIpAddress, fingerprint);
                await Fail(StatusCodes.Status403Forbidden, "This certificate is not allowed on the agent.").ExecuteAsync(context);
                return;
            }
            app.Logger.LogInformation("{Method} {Path} from {Remote}", context.Request.Method, context.Request.Path, context.Connection.RemoteIpAddress);
            context.Response.Headers.CacheControl = "no-store";
            await next(context);
        });
        MapApi(app, workspaces, backups);

        app.Logger.LogInformation("MacRunner agent on https port {Port}. Workspaces: {Root}. Backups: {Backups}", options.Port, workspaces.Root, backups.Root);
        app.Logger.LogInformation("Agent fingerprint (give this to the PC): {Fingerprint}", Fingerprints.Of(certificate));
        if (access.Read().Count == 0) app.Logger.LogWarning("No computer is allowed yet. Run: MacRunner.Agent allow <fingerprint> <name>");
        return app;
    }

    private static IResult Ok<T>(T data) => Results.Json(new ApiResponse<T>(true, data), RunnerJson.Options);
    private static IResult Fail(int status, string error) => Results.Json(new ApiResponse<object>(false, null, error), RunnerJson.Options, statusCode: status);

    private static void MapApi(WebApplication app, Workspaces workspaces, Backups backups)
    {
        var api = app.MapGroup("/api");
        api.AddEndpointFilter(async (context, next) =>
        {
            try { return await next(context); }
            catch (NotFoundException e) { return Fail(StatusCodes.Status404NotFound, e.Message); }
            catch (InvalidRequestException e) { return Fail(StatusCodes.Status400BadRequest, e.Message); }
            catch (InvalidDataException e) { return Fail(StatusCodes.Status400BadRequest, "The upload is not a readable zip archive: " + e.Message); }
        });

        api.MapGet("/info", (AppStoreConnectKeyStore keys) =>
        {
            var key = keys.Read();
            return Ok(new AgentInfo(Environment.MachineName, RuntimeInformation.OSDescription + " " + RuntimeInformation.OSArchitecture,
                workspaces.Root, typeof(AgentApp).Assembly.GetName().Version?.ToString() ?? "", key?.KeyId, key?.IssuerId, backups.Root));
        });

        api.MapPut("/backups/{name}", async (string name, HttpContext context, CancellationToken cancel) =>
        {
            var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = MaxBackupBytes;
            var saved = await backups.SaveAsync(name, context.Request.Body, cancel);
            app.Logger.LogInformation("Backup {Name} {Version} saved: {Bytes} bytes", saved.Name, saved.Version, saved.Bytes);
            return Ok(saved);
        });
        api.MapGet("/backups", () => Ok(backups.List()));
        api.MapGet("/backups/{name}/{version}", (string name, string version) => Results.File(backups.Find(name, version), "application/zip"));

        api.MapPost("/appstoreconnect", async (AppStoreConnectRequest request, AppStoreConnectApi appStoreConnect, CancellationToken cancel) =>
            Ok(await appStoreConnect.SendAsync(request, cancel)));

        api.MapPost("/jobs", async (JobRequest request, JobManager jobs, CancellationToken cancel) => Ok(await jobs.StartAsync(request, cancel)));
        api.MapGet("/jobs", (JobManager jobs) => Ok(jobs.List()));
        api.MapGet("/jobs/{id}", (string id, int? tail, JobManager jobs) => Ok(jobs.Get(id, tail)));
        api.MapDelete("/jobs/{id}", async (string id, JobManager jobs) => Ok(await jobs.StopAsync(id)));

        api.MapPut("/workspaces/{name}/files", async (string name, bool? clean, HttpContext context, CancellationToken cancel) =>
        {
            string folder = workspaces.Folder(name);
            // The archive reader needs to seek, which a network stream cannot do.
            await using var buffer = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
            await context.Request.Body.CopyToAsync(buffer, cancel);
            buffer.Position = 0;
            if (clean == true && Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            return Ok(FolderZip.Extract(buffer, folder));
        });

        api.MapGet("/workspaces/{name}/files", (string name, string? path) =>
        {
            string folder = workspaces.Resolve(name, path);
            if (!Directory.Exists(folder)) throw new NotFoundException("The folder " + folder + " does not exist on this machine.");
            var archive = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
            FolderZip.Create(folder, archive);
            archive.Position = 0;
            return Results.File(archive, "application/zip");
        });
    }
}
