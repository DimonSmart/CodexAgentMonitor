using System.Net;
using CodexAgentMonitor.Collector;
using CodexAgentMonitor.Core;
using CodexAgentMonitor.Storage;
using CodexAgentMonitor.Web;
using CodexAgentMonitor.Web.Components;
using MudBlazor.Services;
using Serilog;

var generalLevel = new Serilog.Core.LoggingLevelSwitch(Serilog.Events.LogEventLevel.Information);
var parserLevel = new Serilog.Core.LoggingLevelSwitch(Serilog.Events.LogEventLevel.Information);
var builder = WebApplication.CreateBuilder(args);
var monitor = builder.Configuration.GetSection("Monitor");
var port = monitor.GetValue("Port", 5180);
builder.WebHost.UseStaticWebAssets();
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
builder.Host.UseSerilog((_, config) => config
    .MinimumLevel.ControlledBy(generalLevel)
    .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Fatal)
    .MinimumLevel.Override("CodexAgentMonitor.Collector.CodexLogReader", parserLevel)
    .WriteTo.Console());

var data = monitor["DataDirectory"] ?? Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexAgentMonitor");
var codex = Environment.GetEnvironmentVariable("CODEX_HOME") ??
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
var telemetryDefaults = new TelemetryPreferences(
    TelemetrySettingsService.NormalizeDirectories(monitor.GetSection("AdditionalDirectories").Get<string[]>() ?? []),
    Math.Clamp(monitor.GetValue("ReconciliationSeconds", TelemetryPreferences.DefaultReconciliationSeconds),
        TelemetryPreferences.MinimumReconciliationSeconds, TelemetryPreferences.MaximumReconciliationSeconds),
    false);

builder.Services.AddSingleton(new LocalTelemetryIndex(Path.Combine(data, "codex.sqlite"),
    Path.Combine(data, "simulation.sqlite")));
builder.Services.AddSingleton<ITelemetryIndex>(services => services.GetRequiredService<LocalTelemetryIndex>());
builder.Services.AddSingleton<CodexLogReader>();
builder.Services.AddSingleton(services => new CodexLogSource(services.GetRequiredService<CodexLogReader>(), codex,
    TimeSpan.FromSeconds(telemetryDefaults.ReconciliationSeconds),
    services.GetRequiredService<ILogger<CodexLogSource>>()));
builder.Services.AddSingleton(telemetryDefaults);
builder.Services.AddSingleton<TelemetrySettingsService>();
builder.Services.AddSingleton(services => new DiagnosticsSettingsService(services.GetRequiredService<LocalTelemetryIndex>(), generalLevel, parserLevel));
builder.Services.AddSingleton<TelemetryIngestion>();
builder.Services.AddHostedService(services => services.GetRequiredService<TelemetryIngestion>());
builder.Services.AddHostedService<CodexCollectionService>();
builder.Services.AddSingleton<IndexHistoryMaintenance>();
builder.Services.AddHostedService<IndexRetentionService>();
builder.Services.AddSingleton<SimulationPlayback>();
builder.Services.AddHostedService(services => services.GetRequiredService<SimulationPlayback>());
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddMudServices();

var app = builder.Build();
var index = app.Services.GetRequiredService<LocalTelemetryIndex>();
await index.InitializeAsync();
await app.Services.GetRequiredService<TelemetrySettingsService>().InitializeAsync();
await app.Services.GetRequiredService<DiagnosticsSettingsService>().InitializeAsync();
if ((await index.ReadGeneralPreferencesAsync()).LaunchBrowser)
    app.Lifetime.ApplicationStarted.Register(() => StartupBrowser.Open(app.Urls, app.Logger));

app.UseExceptionHandler("/Error");
app.Use(async (context, next) =>
{
    var request = context.Request;
    var host = request.Host.Host;
    var origin = request.Headers.Origin.ToString();
    var localHost = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1";
    var crossSite = request.Headers["Sec-Fetch-Site"] is var fetchSite &&
        (fetchSite == "cross-site" || fetchSite == "same-site");
    var expectedOrigin = $"{request.Scheme}://{request.Host}";
    if (!localHost || crossSite || (origin.Length > 0 && !origin.Equals(expectedOrigin, StringComparison.OrdinalIgnoreCase))
        || (context.WebSockets.IsWebSocketRequest && origin.Length == 0))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    context.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'; base-uri 'self'; object-src 'none'";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
    await next();
});
app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Logger.LogInformation("Codex Agent Monitor is listening on http://127.0.0.1:{Port}", port);
await app.RunAsync();


