namespace OpenNetLimit.Core.Diagnostics;

/// <summary>What a caution is about, for the app to say it in the language picked.</summary>
public enum DiagnoseCautionKind
{
    /// <summary>Another maker's tool that slows some apps down is running. See <see cref="DiagnoseCaution.Shaper"/>.</summary>
    TrafficShaper,

    /// <summary>The service's environment holds a VirusTotal key every account on the PC can read.</summary>
    ReadableVirusTotalKey
}

/// <summary>
/// Something to check or fix on this PC. <see cref="Text"/> is the English that <c>onl diagnose</c>
/// and <c>onl status</c> print and the bundle's manifest lists. The rest is what the app needs to
/// say it in the language picked.
/// </summary>
public sealed record DiagnoseCaution(DiagnoseCautionKind Kind, string Text)
{
    /// <summary>The traffic shaper, named as its maker names it in every language.</summary>
    public string? Shaper { get; init; }

    /// <summary>Which traffic shaper it is, such as <c>Killer</c>, for the app to look up where to turn it off.</summary>
    public string? TurnOffKey { get; init; }

    /// <summary>The environment variable the readable VirusTotal key is in.</summary>
    public string? Variable { get; init; }

    /// <summary>
    /// Whether the service has a VirusTotal key saved of its own. It then ignores the readable one,
    /// so removing the variable is all there is to do.
    /// </summary>
    public bool KeySaved { get; init; }

    public override string ToString() => Text;
}
