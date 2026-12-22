using Ahova.Bridge.Capabilities.Ai;
using Ahova.Bridge.Capabilities.Storage;
using Ahova.Bridge.Administration;
using Ahova.Bridge.Configuration;
using Ahova.Bridge.ControlPlane;
using Ahova.Bridge.Jobs;
using Ahova.Bridge.Runtime;
using Ahova.Bridge.Security;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddEnvironmentVariables();
// The HTTP client logs every address it calls: the family's storage server, user folder,
// bucket and file keys. Logs are shared with support, so only its warnings are kept.
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
// Docker asks for the health page every half minute; without this, the lines that matter would
// be gone from the recent log within minutes.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Services.Configure<BridgeOptions>(
    builder.Configuration.GetSection(BridgeOptions.SectionName));
builder.Services.AddSingleton<IInstallationCredentialStore, InstallationCredentialStore>();
builder.Services.AddSingleton<IBridgeJobReceiptStore, BridgeJobReceiptStore>();
builder.Services.AddSingleton<BridgeRuntimeConfiguration>();
builder.Services.AddSingleton<SetupSession>();
builder.Services.AddSingleton<SetupAccessToken>();
builder.Services.AddSingleton<SetupExposureMonitor>();
builder.Services.AddSingleton<SetupSecurityHeaders>();
builder.Services.AddSingleton<BridgeRuntimeState>();
builder.Services.AddSingleton<BridgeDiagnosticsService>();
builder.Services.AddHttpClient<IBridgeControlPlaneClient, BridgeControlPlaneClient>();
builder.Services.AddHttpClient<ILocalAiClient, OpenAiCompatibleLocalAiClient>();
builder.Services.AddHttpClient<LocalAiDiscoveryService>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(4);
    client.MaxResponseContentBufferSize = 1_000_000;
});
builder.Services.AddHttpClient<RemoteStorageClient>();
builder.Services.AddSingleton<ILocalStorageClient, LocalStorageClient>();
builder.Services.AddSingleton<IBridgeJobProcessor, BridgeJobProcessor>();
builder.Services.AddHostedService<BridgeWorker>();

var app = builder.Build();
var configured = app.Configuration.GetSection(BridgeOptions.SectionName)
    .Get<BridgeOptions>() ?? new BridgeOptions();
var configurationErrors = BridgeOptionsRules.Validate(configured);
if (configurationErrors.Count > 0)
    throw new InvalidOperationException(string.Join(Environment.NewLine, configurationErrors));

var securityHeaders = app.Services.GetRequiredService<SetupSecurityHeaders>();
var exposure = app.Services.GetRequiredService<SetupExposureMonitor>();
var setupToken = app.Services.GetRequiredService<SetupAccessToken>();
app.Lifetime.ApplicationStarted.Register(() => SetupLog.Announce(
    app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Ahova.Bridge.Setup"),
    setupToken));

app.Use(async (context, next) =>
{
    securityHeaders.Apply(context.Response);
    if (IsAdministrationPath(context.Request.Path))
    {
        exposure.Observe(context.Connection.RemoteIpAddress);
        // The page is revalidated on every visit, so a browser never keeps running a
        // superseded copy of the wizard script after an update.
        context.Response.Headers.CacheControl =
            context.Request.Path.StartsWithSegments("/api") ? "no-store" : "no-cache";
        if (!IsLocalAdministrationRequest(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
    }
    await next(context);
});

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health/live", () => Results.Ok(new { status = "healthy" }));
app.MapGet("/health/ready", async (BridgeRuntimeState state,
    CancellationToken cancellationToken) =>
{
    // Anyone who can reach the port can call this, so it never starts a credentialed check
    // against WebDAV/S3: it reports what the worker or the unlocked wizard last observed.
    var status = await state.SnapshotAsync(HealthProbe.CachedOnly, cancellationToken);
    return status.Ready
        ? Results.Ok(new { status = "ready" })
        : Results.Json(new { status = "not-ready" }, statusCode:
            StatusCodes.Status503ServiceUnavailable);
});
app.MapGet("/api/v1/status", async (HttpContext httpContext, SetupSession setupSession,
    BridgeRuntimeState state, CancellationToken cancellationToken) =>
    setupSession.IsValid(httpContext.Request.Headers["X-Ahova-Setup-Nonce"])
        ? Results.Ok(await state.SnapshotAsync(HealthProbe.Fresh, cancellationToken))
        : SetupSessionRequired());
app.MapGet("/api/v1/setup/session", (HttpContext httpContext, SetupSession session,
    SetupAccessToken token, SetupExposureMonitor monitor,
    BridgeRuntimeConfiguration configuration) =>
{
    // The setup token opens a short-lived session; a page that already holds one may
    // reload with it, so the browser never needs to keep the token itself.
    var candidate = httpContext.Request.Headers[SetupAccessToken.HeaderName].ToString();
    var current = httpContext.Request.Headers["X-Ahova-Setup-Nonce"].ToString();
    string nonce;
    if (token.IsValid(candidate)) nonce = session.Issue();
    else if (string.IsNullOrWhiteSpace(candidate) && session.IsValid(current)) nonce = current;
    else
        return Results.Json(new
        {
            code = string.IsNullOrWhiteSpace(candidate)
                ? "setup-token-required" : "setup-token-invalid",
        }, statusCode: StatusCodes.Status401Unauthorized);
    return Results.Ok(new
    {
        nonce,
        configuration = configuration.PublicSnapshot(),
        exposedBeyondLoopback = monitor.ExposedBeyondLoopback,
    });
});
app.MapPost("/api/v1/setup/verify", async (HttpContext httpContext,
    SetupSession setupSession,
    BridgeRuntimeState state,
    CancellationToken cancellationToken) =>
{
    if (!setupSession.IsValid(httpContext.Request.Headers["X-Ahova-Setup-Nonce"]))
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    var status = await state.SnapshotAsync(HealthProbe.Fresh, cancellationToken);
    var checks = new List<BridgeSetupCheck>
    {
        status.ControlPlaneConfigured
            ? new("control-plane", "healthy", "Ahova service address is configured.")
            : new("control-plane", "required", "Ahova service address is missing.",
                "Use the address supplied by Ahova."),
        status.Paired
            ? new("pairing", "healthy", "This Bridge is paired with a family.")
            : new("pairing", "required", "This Bridge is not paired yet.",
                "Create a one-time code in Ahova and enter it in the next step."),
    };
    checks.Add(status.AiHealth switch
    {
        "healthy" => new("ai", "healthy", "Private AI answered its health check."),
        "disabled" => new("ai", "disabled", "Private AI is not enabled."),
        _ => new("ai", "unavailable", "Private AI could not be reached.",
            "Start the model server and confirm its endpoint and allowed model."),
    });
    checks.Add(status.StorageHealth switch
    {
        "healthy" => new("storage", "healthy", "Family storage answered its health check."),
        "disabled" => new("storage", "disabled", "Family storage is not enabled."),
        _ => new("storage", "unavailable", "Family storage could not be reached.",
            "Check the mount, endpoint, credentials, and write permission."),
    });
    checks.Add(status.ControlPlaneConnected
        ? new("worker", "healthy", "The worker is connected to Ahova.")
        : status.LastControlPlaneContactAt is not null
        ? new("worker", "unavailable", "The worker cannot connect to Ahova.",
            "Check the connection and confirm that this Bridge still has access in Ahova.")
        : new("worker", status.Paired ? "checking" : "waiting",
            status.Paired ? "Waiting for the first worker heartbeat."
                : "The worker starts after pairing.",
            status.Paired ? "Keep this page open for a few seconds and check again." : null));
    return Results.Ok(new BridgeSetupAssessment(status.Ready, checks));
});
app.MapGet("/api/v1/diagnostics", async (HttpContext httpContext, SetupSession setupSession,
    BridgeDiagnosticsService diagnostics, CancellationToken cancellationToken) =>
    setupSession.IsValid(httpContext.Request.Headers["X-Ahova-Setup-Nonce"])
        ? Results.Ok(await diagnostics.CreateAsync(cancellationToken))
        : SetupSessionRequired());
app.MapPost("/api/v1/setup/ai/discover", async (DiscoverLocalAiRequest request,
    HttpContext httpContext, SetupSession setupSession,
    LocalAiDiscoveryService discovery, CancellationToken cancellationToken) =>
{
    if (!setupSession.IsValid(httpContext.Request.Headers["X-Ahova-Setup-Nonce"]))
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    return Results.Ok(await discovery.DiscoverAsync(request, cancellationToken));
});
app.MapPut("/api/v1/setup/configuration", async (ConfigureBridgeRequest request,
    HttpContext httpContext, SetupSession session,
    BridgeRuntimeConfiguration configuration,
    IInstallationCredentialStore credentialStore,
    CancellationToken cancellationToken) =>
{
    if (!session.IsValid(httpContext.Request.Headers["X-Ahova-Setup-Nonce"]))
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    try
    {
        var paired = await credentialStore.ReadAsync(cancellationToken);
        var current = configuration.Snapshot().ControlPlaneBaseUrl.TrimEnd('/');
        var requested = request.ControlPlaneBaseUrl.Trim().TrimEnd('/');
        if (paired is not null && !string.Equals(current, requested,
                StringComparison.OrdinalIgnoreCase))
            return Results.Conflict(new { code = "unpair-before-changing-control-plane" });
        await configuration.UpdateAsync(request, cancellationToken);
        return Results.Ok(configuration.PublicSnapshot());
    }
    catch (BridgeConfigurationException exception)
    {
        return Results.BadRequest(new { code = "configuration-invalid", errors = exception.Errors });
    }
});
app.MapPost("/api/v1/pair", async (PairBridgeRequest request,
    HttpContext httpContext,
    SetupSession setupSession,
    IInstallationCredentialStore credentialStore,
    IBridgeControlPlaneClient controlPlane,
    BridgeRuntimeState state,
    BridgeRuntimeConfiguration configuration,
    CancellationToken cancellationToken) =>
{
    if (!setupSession.IsValid(httpContext.Request.Headers["X-Ahova-Setup-Nonce"]))
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    if (string.IsNullOrWhiteSpace(request.PairingCode))
        return Results.BadRequest(new { code = "pairing-code-required" });
    if (await credentialStore.ReadAsync(cancellationToken) is not null)
        return Results.Conflict(new { code = "already-paired" });
    // The code works once. From here on a closed browser tab must not interrupt the exchange,
    // or Ahova would keep a paired Bridge that this machine knows nothing about.
    var candidate = await credentialStore.CreateCandidateAsync(cancellationToken);
    PairInstallationResponse paired;
    try
    {
        paired = await controlPlane.PairAsync(new PairInstallationRequest(
            request.PairingCode.Trim(), candidate.InstallationId, candidate.Secret,
            state.Version, state.Capabilities), CancellationToken.None);
    }
    catch (HttpRequestException exception) when (exception.StatusCode
        == System.Net.HttpStatusCode.BadRequest)
    {
        return Results.BadRequest(new { code = "pairing-code-invalid" });
    }
    catch (Exception exception) when (IsRemoteFailure(exception))
    {
        return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Ahova pairing is unavailable",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = "pairing-unavailable",
            });
    }
    await credentialStore.SaveAsync(candidate with
    {
        WorkspaceId = paired.WorkspaceId,
        PairedAt = paired.PairedAt,
        ControlPlaneBaseUrl = InstallationCredential.NormalizeControlPlane(
            configuration.Snapshot().ControlPlaneBaseUrl),
    }, CancellationToken.None);
    state.ForgetControlPlane();
    return Results.Ok(new PairBridgeResponse(candidate.InstallationId,
        paired.WorkspaceId, paired.WorkspaceDisplayName));
});
app.MapDelete("/api/v1/pair", async (HttpContext httpContext,
    SetupSession setupSession, IInstallationCredentialStore credentialStore,
    IBridgeControlPlaneClient controlPlane, BridgeRuntimeState state,
    CancellationToken cancellationToken) =>
{
    if (!setupSession.IsValid(httpContext.Request.Headers["X-Ahova-Setup-Nonce"]))
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    var credential = await credentialStore.ReadAsync(cancellationToken);
    if (credential is not null)
    {
        try
        {
            await controlPlane.RevokeInstallationAsync(credential, CancellationToken.None);
        }
        catch (HttpRequestException exception) when (exception.StatusCode
            is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.NotFound)
        {
            // Ahova no longer accepts this installation: the family already disconnected it.
        }
        catch (Exception exception) when (IsRemoteFailure(exception))
        {
            if (!httpContext.Request.Query.TryGetValue("forceLocal", out var force)
                || !string.Equals(force.ToString(), "true", StringComparison.OrdinalIgnoreCase))
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Ahova could not confirm revocation",
                    extensions: new Dictionary<string, object?>
                    {
                        ["code"] = "remote-revocation-unconfirmed",
                    });
        }
    }
    await credentialStore.ClearAsync(CancellationToken.None);
    state.ForgetControlPlane();
    return Results.NoContent();
});

app.MapFallbackToFile("index.html");

await app.RunAsync();

// No connection, a timeout, or something other than Ahova answering (a sign-in page of the
// network, for example, which is not JSON).
static bool IsRemoteFailure(Exception exception) => exception is HttpRequestException
    or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException
    or OperationCanceledException;

static IResult SetupSessionRequired() => Results.Json(new { code = "setup-session-required" },
    statusCode: StatusCodes.Status401Unauthorized);

static bool IsAdministrationPath(PathString path) => path == "/" || path == "/index.html"
    || path.StartsWithSegments("/api/v1/setup")
    || path.StartsWithSegments("/api/v1/status")
    || path.StartsWithSegments("/api/v1/diagnostics")
    || path.StartsWithSegments("/api/v1/pair");

static bool IsLocalAdministrationRequest(HttpRequest request)
{
    if (!IsLoopbackName(request.Host.Host)) return false;
    if (!request.Headers.TryGetValue("Origin", out var origin)
        || string.IsNullOrWhiteSpace(origin)) return true;
    return Uri.TryCreate(origin.ToString(), UriKind.Absolute, out var uri)
        && IsLoopbackName(uri.Host);
}

// HostString and Uri both keep the brackets of an IPv6 literal.
static bool IsLoopbackName(string host) =>
    host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
    || host.Equals("127.0.0.1", StringComparison.Ordinal)
    || host.Equals("[::1]", StringComparison.Ordinal)
    || host.Equals("::1", StringComparison.Ordinal);

public partial class Program;

internal static class SetupLog
{
    // Logs are routinely copied into support requests, so the token itself is never logged.
    private static readonly Action<ILogger, Exception?> Locked =
        LoggerMessage.Define(LogLevel.Information, new EventId(10, "SetupLocked"),
            "The setup page is locked. On this computer run the ahova-bridge open helper, "
            + "or print the setup token with the ahova-bridge token helper.");
    private static readonly Action<ILogger, Exception?> NotPersisted = LoggerMessage.Define(
        LogLevel.Warning, new EventId(12, "SetupTokenNotPersisted"),
        "The state directory is not writable; the setup token changes on every restart.");

    public static void Announce(ILogger logger, SetupAccessToken token)
    {
        Locked(logger, null);
        if (!token.Persisted) NotPersisted(logger, null);
    }
}
