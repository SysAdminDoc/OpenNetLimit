using System.Text.Json.Serialization;

namespace OpenNetLimit.Core.Models;

/// <summary>
/// The networks the PC is on and whether its internet connection is metered, as Windows reports
/// them. Rules that follow the network apply by it.
/// </summary>
public sealed class NetworkState : IEquatable<NetworkState>
{
    /// <summary>
    /// Windows counts the connection the PC's traffic goes out on as metered: a fixed or variable
    /// cost, roaming, or over its data limit. Settings sets it per network with "Metered connection".
    /// It's also true on a network the user said counts as metered, which <see cref="MeteredByUser"/> names.
    /// </summary>
    public bool Metered { get; init; }

    /// <summary>The connected network the user said counts as metered, or null when it isn't on their list.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MeteredByUser { get; init; }

    /// <summary>
    /// The names of the network profiles the PC is connected to, as Settings shows them: a Wi-Fi
    /// network's name, or "Network", "Network 2" or a domain for Ethernet unless someone renamed it.
    /// </summary>
    public string[] NetworkNames
    {
        get => _networkNames;
        init => _networkNames = value ?? [];
    }

    private readonly string[] _networkNames = [];

    /// <summary>
    /// The connected networks the PC's traffic goes out on: those whose adapter has the default
    /// route, and only the internet-connected ones of those when several have it. A VPN, a Hyper-V
    /// switch or a second adapter is on <see cref="NetworkNames"/> but not here. Null from a service
    /// that doesn't say (1.3.1 and older).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? InUseNames { get; init; }

    /// <summary>
    /// What "add the network I'm on" takes: <see cref="InUseNames"/>, or every connected network
    /// from a service that doesn't say which one is in use.
    /// </summary>
    public string[] InUse() => InUseNames is { Length: > 0 } inUse ? inUse : NetworkNames;

    /// <summary>
    /// Whether a network the PC's traffic goes out on (<see cref="InUse"/>) has the name, whatever
    /// its case and outer spaces. A hotspot that's connected beside Ethernet carries nothing, so
    /// it doesn't make the PC metered, turn on its rules or switch profiles.
    /// </summary>
    public bool IsOn(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        var wanted = name.AsSpan().Trim();
        foreach (var network in InUse())
        {
            if (network is not null && network.AsSpan().Trim().Equals(wanted, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public bool Equals(NetworkState? other) =>
        other is not null && Metered == other.Metered && MeteredByUser == other.MeteredByUser
        && SameNames(NetworkNames, other.NetworkNames) && SameNames(InUseNames ?? [], other.InUseNames ?? []);

    private static bool SameNames(string[] one, string[] other) =>
        one.Length == other.Length
        && one.Order(StringComparer.Ordinal).SequenceEqual(other.Order(StringComparer.Ordinal), StringComparer.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as NetworkState);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Metered);
        hash.Add(MeteredByUser);
        foreach (var name in NetworkNames.Order(StringComparer.Ordinal))
            hash.Add(name);
        foreach (var name in (InUseNames ?? []).Order(StringComparer.Ordinal))
            hash.Add(name);
        return hash.ToHashCode();
    }
}
