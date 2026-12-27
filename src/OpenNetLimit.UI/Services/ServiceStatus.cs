using System.Globalization;
using System.IO;
using System.Security;
using System.Text.Json;
using Microsoft.Win32;
using OpenNetLimit.Core.IPC;

namespace OpenNetLimit.UI.Services;

/// <summary>
/// What the header status pill shows. Text and detail are resource keys unless the service
/// supplied its own wording, so the pill re-renders on a language switch.
/// </summary>
public sealed record ServiceStatusView(
    ConnectionState State,
    string TextKey,
    string? Text = null,
    string? DetailKey = null,
    string? Detail = null,
    bool Paused = false,
    ServiceProblem? Problem = null,
    bool CanStart = false,
    DateTime? PausedUntil = null)
{
    /// <summary>The text, with when a timed pause ends in this PC's time.</summary>
    public string ResolveText() =>
        Text ?? (PausedUntil is { } until
            ? LocalizationManager.Format("Status_PausedUntil", until.ToLocalTime().ToString("t", CultureInfo.CurrentCulture))
            : LocalizationManager.Text(TextKey));

    /// <summary>What's wrong with the engine, then what else the service ran into.</summary>
    public string? ResolveDetail()
    {
        var detail = Detail ?? (DetailKey is null ? null : LocalizationManager.Text(DetailKey));
        if (Problem is null)
            return detail;
        var problem = ServiceProblemText.Of(Problem);
        return detail is null ? problem : $"{detail}{Environment.NewLine}{problem}";
    }
}

public enum ServiceInstallState
{
    Unknown,
    NotInstalled,
    Installed
}

/// <summary>Turns connection attempts and STATUS replies into the status pill.</summary>
public sealed class ServiceStatusTracker
{
    public const string ServiceName = "OpenNetLimit";
    private const string PipeClientNotRunning = "Service not running";

    private bool _connectAttempted;

    public ServiceStatusView Current { get; private set; } = new(ConnectionState.Disconnected, "Status_Disconnected");

    public event Action<ServiceStatusView>? Changed;

    /// <summary>
    /// Only the first attempt shows "Connecting...". Retries keep the last result on screen,
    /// otherwise the pill flips between two states every few seconds and the reason never stays put.
    /// </summary>
    public void ConnectStarting()
    {
        if (_connectAttempted)
            return;
        _connectAttempted = true;
        Set(new ServiceStatusView(ConnectionState.Connecting, "Status_Connecting"));
    }

    /// <param name="impostor">The program that holds the service's pipe name, when that's why. It shows
    /// whether or not the service is installed, since closing that program comes first either way.</param>
    /// <param name="startType">How Windows starts the service, when it's known. Started by hand or not at all, the strip says so.</param>
    public void ConnectFailed(ServiceInstallState install, string? clientError, NotTheServiceException? impostor = null,
        ServiceStartType? startType = null)
    {
        if (impostor is not null)
        {
            var program = impostor.ProgramName is { } name
                ? LocalizationManager.Format("Status_NotTheService_Program", name, impostor.ProcessId ?? 0)
                : LocalizationManager.Text("Status_NotTheService_Unnamed");
            Set(new ServiceStatusView(ConnectionState.Error, "Status_NotTheService",
                DetailKey: "Status_NotTheService_Detail",
                Detail: LocalizationManager.Format("Status_NotTheService_Detail", program)));
            return;
        }

        if (install == ServiceInstallState.NotInstalled)
        {
            Set(new ServiceStatusView(ConnectionState.Error, "Status_ServiceNotInstalled",
                DetailKey: "Status_ServiceNotInstalled_Detail"));
            return;
        }

        var ownWording = !string.IsNullOrWhiteSpace(clientError) &&
                         !string.Equals(clientError, PipeClientNotRunning, StringComparison.OrdinalIgnoreCase);
        Set(new ServiceStatusView(ConnectionState.Error, "Status_ServiceNotRunning",
            Text: ownWording ? clientError : null,
            DetailKey: startType switch
            {
                ServiceStartType.Manual => "Status_ServiceNotRunning_Manual",
                ServiceStartType.Disabled => "Status_ServiceNotRunning_Disabled",
                _ => "Status_ServiceNotRunning_Detail"
            },
            CanStart: true));
    }

    /// <summary>Applies a STATUS reply. Null means the service answered but gave no usable status.</summary>
    public void StatusReceived(DiagnosticInfo? diagnostics)
    {
        if (diagnostics is { Paused: true })
        {
            // Why a resume failed or was refused, and whatever still holds the driver.
            Set(new ServiceStatusView(ConnectionState.Connected, "Status_Paused",
                DetailKey: "Status_Paused_Detail", Detail: EnginePause.PausedDetail(diagnostics), Paused: true,
                Problem: diagnostics.Problem, PausedUntil: diagnostics.PausedUntil));
            return;
        }

        if (diagnostics is null || diagnostics.Running)
        {
            Set(new ServiceStatusView(ConnectionState.Connected, "Status_Connected", Problem: diagnostics?.Problem));
            return;
        }

        Set(new ServiceStatusView(ConnectionState.Error, "Status_EngineFailed",
            DetailKey: "Status_EngineFailed_Detail",
            Detail: string.IsNullOrWhiteSpace(diagnostics.EngineError) ? null : diagnostics.EngineError,
            Problem: diagnostics.Problem));
    }

    public void Disconnected() =>
        Set(new ServiceStatusView(ConnectionState.Disconnected, "Status_ServiceDisconnected"));

    private void Set(ServiceStatusView view)
    {
        if (view == Current)
            return;
        Current = view;
        Changed?.Invoke(view);
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>Reads a STATUS reply. Returns null for an error reply or anything that isn't a status.</summary>
    public static DiagnosticInfo? ParseDiagnostics(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("running", out _))
                return null;
            return document.RootElement.Deserialize<DiagnosticInfo>(JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Checks whether the Windows service is registered. Any user can read this key.</summary>
    public static ServiceInstallState DetectInstallState()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceName}");
            return key is null ? ServiceInstallState.NotInstalled : ServiceInstallState.Installed;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return ServiceInstallState.Unknown;
        }
    }
}
