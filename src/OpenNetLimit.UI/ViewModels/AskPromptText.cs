using System.Globalization;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>What the Ask mode prompt says about a waiting program, and the answers it sends.</summary>
public static class AskPromptText
{
    public static string Title(AskPrompt prompt) => LocalizationManager.Format("Ask_PromptTitle", prompt.ProcessName);

    /// <summary>Where it tried to go: the name the PC looked up when there is one, then the address.</summary>
    public static string Destination(AskPrompt prompt)
    {
        var where = string.IsNullOrEmpty(prompt.RemoteHost)
            ? $"{prompt.RemoteAddress}:{prompt.RemotePort}"
            : $"{prompt.RemoteHost}:{prompt.RemotePort} ({prompt.RemoteAddress})";
        return LocalizationManager.Format("Ask_PromptDestination", where, prompt.Protocol.ToUpperInvariant());
    }

    public static string Held(AskPrompt prompt) => LocalizationManager.Format(
        prompt.HeldPackets == 1 ? "Ask_PromptHeldOne" : "Ask_PromptHeldMany",
        prompt.HeldPackets,
        prompt.FirstAttemptAt.ToLocalTime().ToString("T", CultureInfo.CurrentCulture));

    public static string Position(int index, int count) => LocalizationManager.Format("Ask_PromptPosition", index + 1, count);

    /// <summary>
    /// The answer for Allow with limit, from the two speed boxes (KB/s or Kbps), or the resource key saying what to
    /// fix. An empty box means no limit that way, and at least one has to have one.
    /// </summary>
    public static (AskAnswer? Answer, string? ErrorKey) LimitAnswer(Guid id, string downloadKbps, string uploadKbps,
        DateTime? activeUntil = null, RateDisplayUnit rateUnit = RateDisplayUnit.BytesPerSecond)
    {
        var unitBytes = DisplayUnits.InputUnitBytes(rateUnit);
        if (!RuleDraft.TryBytes(downloadKbps, unitBytes, 0, out var down)
            || !RuleDraft.TryBytes(uploadKbps, unitBytes, 0, out var up))
            return (null, rateUnit == RateDisplayUnit.BitsPerSecond ? "Inline_BadNumberBits" : "Inline_BadNumber");
        if (down == 0 && up == 0)
            return (null, "Ask_PromptNeedLimit");
        return (new AskAnswer
        {
            Id = id,
            Choice = AskChoice.Limit,
            DownloadBytesPerSecond = down,
            UploadBytesPerSecond = up,
            ActiveUntil = activeUntil
        }, null);
    }
}
