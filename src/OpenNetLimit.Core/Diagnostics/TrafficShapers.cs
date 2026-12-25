namespace OpenNetLimit.Core.Diagnostics;

/// <summary>
/// Other makers' network tools that slow some apps down so another one goes faster. OpenNetLimit
/// gets the blame for that, so <c>onl status</c> and the diagnostics bundle name the ones running
/// and say where to turn them off. Nothing about them is changed.
/// </summary>
public static class TrafficShapers
{
    /// <param name="Key">Names the tool to the app, which has where to turn it off in each language under it.</param>
    private sealed record Shaper(string Name, string Key, string TurnOff, params string[] Services);

    // Killer's service names were read off a PC with its network card. The others are the names
    // their makers' installers are known to use.
    private static readonly Shaper[] Known =
    [
        new("Killer networking", "Killer",
            "turn off its prioritization and bandwidth control in Killer Intelligence Center, or in Killer Control Center on an older PC",
            "KNDBWM", "Killer Network Service"),
        new("Dell SmartByte", "SmartByte",
            "turn it off in the SmartByte app, or uninstall SmartByte under Apps in Windows Settings",
            "SmartByte Network Service x64", "RNDBWM"),
        new("Lenovo Vantage", "LenovoVantage",
            "turn off Network Boost in Lenovo Vantage, if your PC has it",
            "LenovoVantageService"),
        new("cFosSpeed", "cFosSpeed",
            "turn off traffic shaping from the cFosSpeed icon by the clock",
            "cFosSpeedS")
    ];

    /// <param name="runningServices">
    /// What <c>sc query</c> prints. Only what follows each line's first colon counts, so it reads the
    /// same whatever language Windows is in.
    /// </param>
    /// <returns>
    /// Each tool that's running, with a sentence or two in English on what it does and where to turn
    /// it off, and what the app needs to say that in another language.
    /// </returns>
    public static IReadOnlyList<DiagnoseCaution> In(string runningServices)
    {
        var running = runningServices.Split('\n')
            .Select(line => line[(line.IndexOf(':') + 1)..].Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Known.Where(shaper => shaper.Services.Any(running.Contains))
            .Select(shaper => new DiagnoseCaution(DiagnoseCautionKind.TrafficShaper,
                $"{shaper.Name} is running on this PC. It can hold apps to a low speed whatever OpenNetLimit is set to. To rule it out, {shaper.TurnOff}.")
            {
                Shaper = shaper.Name,
                TurnOffKey = shaper.Key
            })
            .ToList();
    }
}
