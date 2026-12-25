namespace OpenNetLimit.Core.Models;

/// <summary>What restoring a backup changes: the setup before it, and the one it leaves.</summary>
/// <param name="Preview">It was only checked, so nothing changed.</param>
public sealed record RestoreResult(bool Preview, SetupCounts Before, SetupCounts After);

/// <summary>How much a setup holds.</summary>
/// <param name="PcLimit">Whether there's a whole-PC limit for every profile.</param>
/// <param name="AskMode">Whether Ask mode is turned on by hand, not by a metered connection.</param>
public sealed record SetupCounts(
    int Rules, int Alerts, int Profiles, bool PcLimit, int AutoPausePrograms, bool AskMode, int MeteredNetworks);
