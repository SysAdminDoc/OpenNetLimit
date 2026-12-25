namespace OpenNetLimit.Core.Diagnostics;

/// <summary>
/// Other makers' network tools that slow some apps down so another one goes faster. OpenNetLimit
/// gets the blame for that, so <c>onl status</c> and the diagnostics bundle name the ones running
/// and say where to turn them off. Nothing about them is changed.
/// </summary>
public static class TrafficShapers
{
    private sealed record Shaper(string Name, string TurnOff, params string[] Services);

    // Killer's service names were read off a PC with its network card. The others are the names
    // their makers' installers are known to use.
    private static readonly Shaper[] Known =
    [
        new("Killer networking",
            "turn off its prioritization and bandwidth control in Killer Intelligence Center, or in Killer Control Center on an older PC",
            "KNDBWM", "Killer Network Service"),
        new("Dell SmartByte",
            "turn it off in the SmartByte app, or uninstall SmartByte under Apps in Windows Settings",
            "SmartByte Network Service x64", "RNDBWM"),
        new("Lenovo Vantage",
            "turn off Network Boost in Lenovo Vantage, if your PC has it",
            "LenovoVantageService"),
        new("cFosSpeed",
            "turn off traffic shaping from the cFosSpeed icon by the clock",
            "cFosSpeedS")
    ];

    /// <param name="runningServices">
    /// What <c>sc query</c> prints. Only what follows each line's first colon counts, so it reads the
    /// same whatever language Windows is in.
    /// </param>
    /// <returns>Each tool that's running, with a sentence or two on what it does and where to turn it off.</returns>
    public static IReadOnlyList<(string Name, string Note)> In(string runningServices)
    {
        var running = runningServices.Split('\n')
            .Select(line => line[(line.IndexOf(':') + 1)..].Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Known.Where(shaper => shaper.Services.Any(running.Contains))
            .Select(shaper => (shaper.Name,
                $"{shaper.Name} is running on this PC. It can hold apps to a low speed whatever OpenNetLimit is set to. To rule it out, {shaper.TurnOff}."))
            .ToList();
    }
}
