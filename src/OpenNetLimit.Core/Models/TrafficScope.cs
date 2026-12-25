namespace OpenNetLimit.Core.Models;

/// <summary>
/// Which side of the network a rule is for, split as the whole-PC limit splits it
/// (<see cref="PcLimitScope"/>). Traffic within this PC is neither, so only All takes it in.
/// </summary>
public enum TrafficScope
{
    All = 0,
    Internet = 1,
    Local = 2
}
