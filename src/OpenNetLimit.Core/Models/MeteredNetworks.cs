using System.Text.Json;

namespace OpenNetLimit.Core.Models;

/// <summary>
/// The networks someone said count as metered whatever Windows says about them, like a phone
/// hotspot Windows takes for ordinary Wi-Fi.
/// </summary>
public sealed class MeteredNetworks
{
    public const int MaxEntries = AutoPauseConfig.MaxEntries;

    private static readonly JsonSerializerOptions AnyCase = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Network names as Windows shows them, matched whatever their case.</summary>
    public List<string> Names { get; set; } = [];

    public MeteredNetworks Normalized() => new() { Names = ProfileTriggers.NormalizeNetworks(Names) };

    /// <summary>
    /// What Windows reports, metered as well while the PC is on one of these networks. The rest of
    /// the app goes by the result, so rules and Ask mode need no list of their own.
    /// </summary>
    public NetworkState? ApplyTo(NetworkState? network) =>
        network is not null && Names.Find(network.IsOn) is { } name
            ? new NetworkState { Metered = true, MeteredByUser = name, NetworkNames = network.NetworkNames, InUseNames = network.InUseNames }
            : network;

    /// <summary>Reads the whole list, which takes the place of the one before.</summary>
    /// <exception cref="ArgumentException">The JSON isn't a list of names.</exception>
    public static MeteredNetworks Parse(string json)
    {
        List<string>? names;
        try
        {
            names = JsonSerializer.Deserialize<Sent>(json, AnyCase)?.Names;
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"invalid JSON: {ex.Message}");
        }
        if (names is null)
            throw new ArgumentException("send the networks' names: {\"names\": [\"My phone\"]}");
        if (names.Count > MaxEntries)
            throw new ArgumentException($"the list can hold up to {MaxEntries} networks");
        return new MeteredNetworks { Names = names }.Normalized();
    }

    /// <summary>What was sent. A body without names is a mistake, not an empty list.</summary>
    private sealed record Sent(List<string>? Names);
}
