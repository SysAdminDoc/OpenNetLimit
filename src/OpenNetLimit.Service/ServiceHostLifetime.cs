using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;

namespace OpenNetLimit.Service;

/// <summary>
/// The host's service lifetime, which also says whether Windows itself is shutting down. Windows
/// sends a shutdown instead of a stop then, and the host stops the same way for both.
/// </summary>
internal sealed class ServiceHostLifetime(
    IHostEnvironment environment,
    IHostApplicationLifetime applicationLifetime,
    ILoggerFactory loggerFactory,
    IOptions<HostOptions> hostOptions,
    IOptions<WindowsServiceLifetimeOptions> serviceOptions)
    : WindowsServiceLifetime(environment, applicationLifetime, loggerFactory, hostOptions, serviceOptions)
{
    private static volatile bool _windowsShuttingDown;

    /// <summary>Set before the host starts stopping, so the engine's stop reads it.</summary>
    public static bool WindowsShuttingDown => _windowsShuttingDown;

    protected override void OnShutdown()
    {
        _windowsShuttingDown = true;
        base.OnShutdown();
    }
}
