using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service;
using OpenNetLimit.Service.API;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.Geo;
using OpenNetLimit.Service.IPC;
using OpenNetLimit.Service.Plugins;
using OpenNetLimit.Service.Security;
using OpenNetLimit.Service.Storage;

// Before anything reads the folder: the saved API key and the country database are looked up
// while the services are put together.
var dataFolder = DataFolderAccess.Secure(EngineWorker.DefaultDataDir);

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.AddSimpleConsole(options =>
{
    options.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
    options.SingleLine = true;
});

builder.Logging.AddEventLog(settings =>
{
    settings.SourceName = "OpenNetLimit";
    settings.LogName = "Application";
});

builder.Services.AddSingleton<IFlowTracker, FlowTracker>();
builder.Services.AddSingleton<IRateLimiter, ProcessRateLimiter>();
builder.Services.AddSingleton<IServiceHosts, ServiceHosts>();
builder.Services.AddSingleton<IProcessFamilies, ProcessFamilies>();
builder.Services.AddSingleton<INetworkWatcher, NetworkWatcher>();
builder.Services.AddSingleton<ITrafficMonitor>(services => TrafficMonitor.ForService(
    services.GetRequiredService<IRateLimiter>(), services.GetRequiredService<IServiceHosts>(),
    services.GetRequiredService<IFlowTracker>(), services.GetRequiredService<IRuleEngine>(),
    services.GetRequiredService<IProcessFamilies>()));
builder.Services.AddSingleton<AuthenticodeSignerCache>();
builder.Services.AddSingleton<IRuleEngine>(services =>
{
    var signers = services.GetRequiredService<AuthenticodeSignerCache>();
    OpenNetLimit.Core.Models.BandwidthRule.DefaultPublisherResolver = signers.GetCachedPublisher;
    var engine = new RuleEngine { PublisherResolver = signers.GetCachedPublisher, PublisherUnchecked = signers.IsUnchecked };
    OpenNetLimit.Core.Models.BandwidthRule.DefaultActiveProfileProvider = () => engine.ActiveProfile;
    return engine;
});
builder.Services.AddSingleton<IDriverService, WindowsDriverService>();
builder.Services.AddSingleton(services => new DriverUnloader(services.GetRequiredService<IDriverService>()));
builder.Services.AddSingleton(services => AskGate.ForService(
    services.GetRequiredService<IFlowTracker>(),
    services.GetRequiredService<AuthenticodeSignerCache>().GetCachedPublisher));
builder.Services.AddSingleton<IPacketInterceptor>(services =>
{
    var geoResolver = services.GetRequiredService<IGeoIpResolver>();
    return new WinDivertInterceptor(
        services.GetRequiredService<IFlowTracker>(),
        services.GetRequiredService<IRateLimiter>(),
        services.GetRequiredService<IRuleEngine>(),
        services.GetRequiredService<ITrafficMonitor>(),
        services.GetRequiredService<IDriverService>(),
        services.GetRequiredService<IServiceHosts>(),
        services.GetRequiredService<AskGate>(),
        geoResolver.GetCachedCountryCode,
        services.GetRequiredService<IProcessFamilies>());
});
builder.Services.AddSingleton<BandwidthAlertTracker>();
builder.Services.AddSingleton(RestApiOptions.FromEnvironment());
builder.Services.AddSingleton(services => new RestApiSwitch(Path.Combine(EngineWorker.DefaultDataDir, "api-off"),
    offByEnvironment: !services.GetRequiredService<RestApiOptions>().Enabled));
builder.Services.AddSingleton(VirusTotalOptions.FromEnvironment());
builder.Services.AddSingleton(GeoIpOptions.FromEnvironment());
builder.Services.AddSingleton(PluginOptions.FromEnvironment());
builder.Services.AddSingleton(services =>
{
    var rest = services.GetRequiredService<RestApiOptions>();
    var vt = services.GetRequiredService<VirusTotalOptions>();
    var geo = services.GetRequiredService<GeoIpOptions>();
    var restSwitch = services.GetRequiredService<RestApiSwitch>();
    return new ControlPlaneState
    {
        ApiKeys = new ApiKeySettings(rest),
        RestApi = restSwitch,
        VirusTotalKeys = new VirusTotalKeySettings(vt),
        MayLoadStateFile = dataFolder.MayLoad,
        IntegrationStatusStamper = diag =>
        {
            vt.Describe(diag);
            var geoResolver = services.GetRequiredService<IGeoIpResolver>();
            if (geoResolver is LocalMmdbGeoIpResolver mmdb)
            {
                diag.GeoIpEnabled = mmdb.IsLoaded;
                diag.GeoIpSource = mmdb.IsLoaded ? "Offline (MMDB)" : "Offline (MMDB error)";
            }
            else
            {
                diag.GeoIpEnabled = geo.Enabled;
                diag.GeoIpSource = geo.Enabled ? "FreeIPAPI" : null;
            }
            diag.ApiKeyConfigured = !string.IsNullOrWhiteSpace(rest.ApiKey);
            diag.RestApiOn = restSwitch.On;
            diag.RestApiOffByEnvironment = restSwitch.OffByEnvironment;
        }
    };
});
builder.Services.AddSingleton<PipeServer>();
builder.Services.AddSingleton<RestApiRouter>();
builder.Services.AddSingleton<IProcessVerifier, VirusTotalVerifier>();
builder.Services.AddSingleton<IGeoIpResolver>(services =>
    GeoIpOptions.CreateResolver(
        services.GetRequiredService<GeoIpOptions>(),
        services.GetRequiredService<ILoggerFactory>()));
builder.Services.AddSingleton<PluginManager>();
// EngineWorker must stay first: it loads the saved rules in StartAsync, and the host starts
// the REST API only after that returns.
builder.Services.AddHostedService<EngineWorker>();
builder.Services.AddHostedService<RestApiServer>();

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "OpenNetLimit";
});
// Registered after AddWindowsService's, so this one is the lifetime the host takes.
if (Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService())
    builder.Services.AddSingleton<IHostLifetime, ServiceHostLifetime>();

var host = builder.Build();
System.Diagnostics.Trace.Listeners.Add(new LoggerTraceListener(
    host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("OpenNetLimit.Engine")));
if (dataFolder.Warnings.Count > 0)
{
    var dataFolderLog = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("OpenNetLimit.DataFolder");
    foreach (var warning in dataFolder.Warnings)
        dataFolderLog.LogWarning("{Warning}", warning);
}
host.Run();
