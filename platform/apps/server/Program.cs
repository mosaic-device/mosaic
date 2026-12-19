using Microsoft.Extensions.FileProviders;
using Mosaic.Server.Auth;
using Mosaic.Server.Data;
using Mosaic.Server.Devices;
using Mosaic.Server.Integrations;
using Mosaic.Server.Network;

var builder = WebApplication.CreateBuilder(args);
// Factories read configuration after Build, so every configuration source (including test hosts) applies.
builder.Services.AddSingleton(services => MosaicDatabase.FromConfiguration(
    services.GetRequiredService<IConfiguration>(),
    services.GetRequiredService<IHostEnvironment>().ContentRootPath));
builder.Services.AddSingleton(services => AuthOptions.FromConfiguration(services.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton(services => SetupCode.FromConfiguration(services.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(new PasswordHasher());
builder.Services.AddSingleton<AdminStore>();
builder.Services.AddSingleton<SessionStore>();
builder.Services.AddSingleton<SessionCookie>();
builder.Services.AddSingleton<AuthService>();
builder.Services.AddAuthRateLimiting();
builder.Services.AddTrustedProxies();
builder.Services.AddSingleton(services => DeviceConnectionOptions.FromConfiguration(services.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<DeviceStore>();
builder.Services.AddSingleton<PairingCodes>();
builder.Services.AddSingleton<DeviceConnections>();
builder.Services.AddSingleton<HandshakeBudget>();
builder.Services.AddSingleton<DevicePairing>();
builder.Services.AddSingleton<NotificationDelivery>();
builder.Services.AddSingleton<NotificationQueue>();
builder.Services.AddHostedService(services => services.GetRequiredService<NotificationQueue>());
builder.Services.AddDeviceApi();
builder.Services.AddSingleton<DeviceConnectionHandler>();
builder.Services.AddSingleton<IntegrationStore>();
builder.Services.AddSingleton<IntegrationCoordinator>();
builder.Services.AddHostedService(services => services.GetRequiredService<IntegrationCoordinator>());
builder.Services.AddSingleton<IntegrationCredentialProtection>();
builder.Services.AddSingleton<IIntegrationProvider, GitHubDeviceLogin>();
builder.Services.AddHttpClient(GitHubDeviceLogin.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
    .RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<GitHubActivityClient>();
builder.Services.AddSingleton<GitHubActivityStore>();
builder.Services.AddSingleton<GitHubReviewAttemptStore>();
builder.Services.AddSingleton<GitHubReviewActions>();
builder.Services.AddHostedService(services => services.GetRequiredService<GitHubReviewActions>());
builder.Services.AddSingleton<GitHubApprovalClient>();
builder.Services.AddHttpClient(GitHubApprovalClient.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
    .RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<GitHubNotificationProducer>();
builder.Services.AddHostedService<GitHubActivityPoller>();
builder.Services.AddHttpClient(GitHubActivityClient.Name, client => client.Timeout = Timeout.InfiniteTimeSpan)
    .RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
var app = builder.Build();

// Resolve configuration-backed services now so a misconfiguration fails at startup, not on first request.
var database = app.Services.GetRequiredService<MosaicDatabase>();
var authOptions = app.Services.GetRequiredService<AuthOptions>();
var rateLimits = app.Services.GetRequiredService<AuthRateLimitOptions>();
var trustedProxies = app.Services.GetRequiredService<TrustedProxies>();
var deviceOptions = app.Services.GetRequiredService<DeviceConnectionOptions>();
var appliedMigrations = database.Migrate();
app.Services.GetRequiredService<IntegrationCoordinator>().ValidateStoredCredentials();
app.Services.GetRequiredService<DeviceStore>().LoadPaired();
app.Logger.LogInformation(
    "Database {Path} at schema version {Version}; applied {Applied} migration(s) at startup",
    database.Path,
    MosaicDatabase.LatestVersion,
    appliedMigrations.Count);
app.Logger.LogInformation("Admin API accepts requests from {Origins}", string.Join(", ", authOptions.AllowedOrigins));
app.Logger.LogInformation(
    "Auth limits: {Attempts} attempts per client per minute, {Concurrent} concurrent password checks, {Queued} queued",
    rateLimits.AttemptsPerMinute,
    rateLimits.ConcurrentPasswordChecks,
    rateLimits.QueuedPasswordChecks);
app.Logger.LogInformation(
    "Devices connect at {Path}; at most {Handshakes} open handshakes and {Limit} pairing codes live at once; {Claims} claim attempts per client per minute",
    DeviceEndpoint.Path,
    deviceOptions.MaxHandshakes,
    deviceOptions.MaxPendingPairings,
    deviceOptions.ClaimAttemptsPerMinute);
if (trustedProxies.Addresses.Count == 0)
{
    app.Logger.LogInformation("Client addresses come from the connection; X-Forwarded-For is ignored");
}
else
{
    app.Logger.LogInformation(
        "Client addresses come from X-Forwarded-For when sent by {Proxies}",
        string.Join(", ", trustedProxies.Addresses));
}

if (app.Services.GetRequiredService<AuthService>().SetupRequired())
{
    var setupCode = app.Services.GetRequiredService<SetupCode>();
    if (setupCode.FromOverride)
    {
        app.Logger.LogWarning("No admin account exists. Setup code: the value of {Variable}", SetupCode.OverrideKey);
    }
    else
    {
        app.Logger.LogWarning("No admin account exists. Setup code: {SetupCode}", setupCode.Display);
    }
}

// Outermost, so every unhandled failure becomes the contract's 500. The middleware logs the exception;
// the response carries only the trace ID, in every environment.
app.UseExceptionHandler(new ExceptionHandlerOptions
{
    ExceptionHandler = context => Problems.InternalError(context).ExecuteAsync(context),
});

// Before the rate limiter, so it and everything after it see the real client address.
app.UseTrustedProxies();

var publishedWebRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
var webRoot = Directory.Exists(publishedWebRoot)
    ? publishedWebRoot
    : Path.Combine(app.Environment.ContentRootPath, "wwwroot");
if (Directory.Exists(webRoot))
{
    var files = new PhysicalFileProvider(webRoot);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
}

app.UseWebSockets();
app.UseOriginCheck();
// After the Origin check, so a cross-site request gets 403 before any session lookup, and before
// the rate limiter, so a request without a session gets 401 and never uses up an admin's attempts.
app.UseAdminSessions();
app.UseRateLimiter();

app.MapGet("/healthz", async context =>
{
    context.Response.ContentType = "text/plain";
    await context.Response.WriteAsync("OK");
});

app.MapAuthEndpoints();
app.MapDeviceApi();
app.MapIntegrationApi();
app.MapDeviceEndpoint();

// SPA routes are navigation requests; API, WebSocket, and asset misses must remain 404s.
app.MapFallback(async context =>
{
    var path = context.Request.Path;
    var isNavigation = (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
        && context.Request.Headers.Accept.Any(value => value?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true);

    if (!isNavigation || path.StartsWithSegments("/api") || path.StartsWithSegments("/ws")
        || path.StartsWithSegments("/assets"))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    var indexPath = Path.Combine(webRoot, "index.html");
    if (!File.Exists(indexPath))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    context.Response.ContentType = "text/html";
    await context.Response.SendFileAsync(indexPath);
});

app.Run();
