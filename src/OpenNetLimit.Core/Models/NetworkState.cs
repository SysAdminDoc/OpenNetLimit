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

    /// <summary>Whether one of the connected networks has the name, whatever its case and outer spaces.</summary>
    public bool IsOn(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        var wanted = name.AsSpan().Trim();
        foreach (var network in NetworkNames)
        {
            if (network is not null && network.AsSpan().Trim().Equals(wanted, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public bool Equals(NetworkState? other) =>
        other is not null && Metered == other.Metered && MeteredByUser == other.MeteredByUser
        && NetworkNames.Length == other.NetworkNames.Length
        && NetworkNames.Order(StringComparer.Ordinal).SequenceEqual(other.NetworkNames.Order(StringComparer.Ordinal), StringComparer.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as NetworkState);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Metered);
        hash.Add(MeteredByUser);
        foreach (var name in NetworkNames.Order(StringComparer.Ordinal))
            hash.Add(name);
        return hash.ToHashCode();
    }
}
