using System.Text.Encodings.Web;
using System.Text.Unicode;
using Azure.Identity;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.WebEncoders;
using Obsview;
using Obsview.Web;

var builder = WebApplication.CreateBuilder(args);

// Not the host's configuration: it strips the ASPNETCORE_ prefix, so ENVIRONMENT would read ASPNETCORE_ENVIRONMENT.
var appConfig = new ConfigurationBuilder()
    .Add(new MemoryConfigurationSource { InitialData = DotEnv.Read(Environment.GetEnvironmentVariable("OBSVIEW_ENV_FILE") ?? ".env") })
    .AddEnvironmentVariables()
    .Build();

builder.Services.AddSingleton(_ => Settings.From(appConfig));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<Session>();
builder.Services.AddSingleton<MicrosoftSignIn>();
builder.Services.AddSingleton(services => new EntraClient(
    () => new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(services.GetRequiredService<Settings>().AzureClientId)),
    new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) },
    services.GetRequiredService<ILogger<EntraClient>>()));
builder.Services.AddSingleton<Queries>();
builder.Services.AddSingleton<Estate>();
builder.Services.AddSingleton<ILogsSource>(services => services.GetRequiredService<Settings>() is var s && s.UseDemo
    ? new DemoLogs()
    : new CachedLogs(
        new AzureLogs(s.WorkspaceId, s.AzureClientId, services.GetRequiredService<ILogger<AzureLogs>>()),
        TimeSpan.FromSeconds(s.CacheTtlSeconds)));
builder.Services.AddHostedService<Warmer>();
builder.Services.AddControllersWithViews();
builder.Services.AddMcpServer(o =>
    {
        o.ServerInfo = new() { Name = "obsview", Version = Environment.GetEnvironmentVariable("IMAGE_TAG") ?? "unknown" };
        o.ServerInstructions = EstateTools.Instructions;
    })
    // Set, not left to the default: a session would need replica affinity, and its GET stream would hold a replica up.
    .WithHttpTransport(o => o.Stateless = true)
    .WithTools<EstateTools>();
// Nothing is protected across restarts, so the key ring needn't outlive the process.
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
builder.Logging.AddFilter("Microsoft.AspNetCore.DataProtection", LogLevel.Error);
// Its request lines carry the query string, and a sign-in callback's holds Microsoft's code.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
// "–" and "›" are display text; escaping them only makes the HTML harder to read.
builder.Services.Configure<WebEncoderOptions>(o => o.TextEncoderSettings = new TextEncoderSettings(UnicodeRanges.All));

var port = appConfig["PORT"] is { Length: > 0 } p ? p : "8000";
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

var app = builder.Build();
// Resolved from the container, not read here, so a test host's settings are the ones every endpoint sees.
var settings = app.Services.GetRequiredService<Settings>();
var startup = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("obsview");
if (settings.RequirePasscode && settings.Passcode.Length == 0)
{
    // Fails closed anyway (no passcode matches an empty one), but say so.
    Log.NoPasscode(startup);
}

_ = MicrosoftConfig.From(settings, out var microsoftProblem);
if (microsoftProblem is not null)
{
    Log.NoMicrosoft(startup, microsoftProblem);
}

// Forwarded headers trusted from any address: only the Container Apps ingress can reach the replica.
var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
forwarded.KnownIPNetworks.Clear();
forwarded.KnownProxies.Clear();
app.UseForwardedHeaders(forwarded);
app.UseSecurityHeaders((appConfig["CSP_FORM_ACTION"] ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
app.UseMcpGate();
// /mcp takes a bearer token and no cookie, so a cross-site post can't ride on a signed-in browser.
app.UseWhen(context => !McpGate.Covers(context.Request.Path), branch => branch.UseCsrf());
app.UseStaticFiles();
var vendor = Path.GetFullPath(settings.VendorDir);
if (Directory.Exists(vendor))
{
    app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(vendor), RequestPath = "/vendor" });
}
else
{
    Log.NoVendor(startup, vendor);
}

// From memory alone, so the liveness probe never restarts a replica because Log Analytics was slow.
app.MapGet("/healthz", (Settings settings) => Results.Json(new Dictionary<string, string>
{
    ["status"] = "ok",
    ["environment"] = settings.Environment,
    ["version"] = Environment.GetEnvironmentVariable("IMAGE_TAG") ?? "unknown",
}));

// The smoke test checks it after every deploy. Not the readiness probe: a slow workspace must not take the app out of rotation.
app.MapGet("/readyz", async (Settings settings, Queries queries, ILogsSource source, CancellationToken cancellationToken) =>
{
    if (settings.UseDemo && !settings.Demo)
    {
        // Demo data in Azure is a misconfiguration, not a feature.
        return Results.Json(new Dictionary<string, object> { ["status"] = "unavailable", ["workspace"] = false, ["reason"] = "no WORKSPACE_ID" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    try
    {
        var (kql, window) = queries.ReadyQuery();
        await source.QueryAsync(kql, window, cancellationToken).ConfigureAwait(false);
    }
    catch (QueryFailedException exc)
    {
        return Results.Json(new Dictionary<string, object> { ["status"] = "unavailable", ["workspace"] = false, ["reason"] = exc.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    return Results.Json(new Dictionary<string, object> { ["status"] = "ok", ["workspace"] = true });
});

app.MapGet("/manifest.json", () => Results.Json(new Dictionary<string, object>
{
    ["name"] = "Observability",
    ["short_name"] = "Obs",
    ["start_url"] = "/",
    ["display"] = "standalone",
    ["background_color"] = "#0e1116",
    ["theme_color"] = "#0e1116",
    ["icons"] = new[] { new Dictionary<string, string> { ["src"] = "/static/icon.svg", ["sizes"] = "any", ["type"] = "image/svg+xml" } },
}));

app.MapControllers();
app.MapMcp(McpGate.Path);
await app.RunAsync().ConfigureAwait(false);

public partial class Program
{
    protected Program()
    {
    }
}

internal static partial class Log
{
    [LoggerMessage(Level = LogLevel.Error, Message = "APP_PASSCODE is not set: nobody can sign in")]
    public static partial void NoPasscode(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Microsoft sign-in is off: {Setting} is missing or malformed")]
    public static partial void NoMicrosoft(ILogger logger, string setting);

    [LoggerMessage(Level = LogLevel.Warning, Message = "no {Vendor} directory: charts will not draw (make app-vendor)")]
    public static partial void NoVendor(ILogger logger, string vendor);
}
