namespace OpenNetLimit.Core.Models;

public class PluginManifest
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = "1.0.0";
    public bool Enabled { get; set; } = true;
    public string[] EventSubscriptions { get; set; } = [];
    public string? WebhookUrl { get; set; }
}

/// <summary>
/// A loaded plugin as the pipe and the REST API show it to any program on the PC. A webhook's address
/// works like a password, so there's only enough of it here to tell which service it is.
/// </summary>
public sealed class PluginInfo
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public bool Enabled { get; init; }
    public string[] EventSubscriptions { get; init; } = [];

    /// <summary>The scheme and host of the webhook's address, like <c>https://hooks.example.com</c>.</summary>
    public string WebhookUrl { get; init; } = string.Empty;

    /// <summary>Whether the address goes on after what <see cref="WebhookUrl"/> shows.</summary>
    public bool WebhookPathHidden { get; init; }
}

public class PluginDispatchEnvelope
{
    public string PluginId { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public object? Payload { get; set; }
}
