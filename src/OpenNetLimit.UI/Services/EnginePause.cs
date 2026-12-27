using System.Globalization;
using System.Text.Json;
using OpenNetLimit.Core.IPC;

namespace OpenNetLimit.UI.Services;

/// <summary>
/// A tray balloon. Body is the service's own wording, or a resource key when it gave none.
/// ExtraKey is a sentence added after it.
/// </summary>
public sealed record TrayNotice(string TitleKey, string? Body = null, string? BodyKey = null, bool IsWarning = false,
    string? ExtraKey = null)
{
    /// <summary>Windows shows at most this many characters of a balloon (NOTIFYICONDATA.szInfo, 256 with the terminator).</summary>
    public const int MaxBodyLength = 255;

    public string ResolveTitle() => LocalizationManager.Text(TitleKey);

    public string ResolveBody()
    {
        var body = Body ?? LocalizationManager.Text(BodyKey ?? "Engine_NoAnswer");
        if (ExtraKey is null)
            return Fit(body, MaxBodyLength);
        // The added sentence is ours and says what happens next, so the service's wording gives
        // way to it rather than Windows cutting the warning off the end.
        var extra = LocalizationManager.Text(ExtraKey);
        var fitted = Fit(body, MaxBodyLength - extra.Length - 1);
        return fitted.Length == 0 ? Fit(extra, MaxBodyLength) : fitted + " " + extra;
    }

    /// <summary>
    /// Cuts text to at most <paramref name="maxLength"/> characters, ending in an ellipsis when it
    /// cut. It ends on a whole word when one ends in the second half, and never splits a
    /// character, emoji made of several (flags, families, skin tones) included.
    /// </summary>
    public static string Fit(string text, int maxLength)
    {
        if (text.Length <= maxLength)
            return text;
        if (maxLength <= 1)
            return maxLength == 1 ? "…" : string.Empty;
        var room = maxLength - 1;
        var cut = 0;
        // Where the last space that's a character of its own starts, up to and including the one
        // right after the cut, which means the word before it is whole already. A space that joins
        // the character before it (after U+0600, say) isn't a word end: cutting there splits it.
        var space = -1;
        // Where each character that fits starts, and which of them are only white space.
        var starts = new List<int>();
        var blank = new List<bool>();
        var characters = StringInfo.GetTextElementEnumerator(text);
        while (characters.MoveNext())
        {
            var element = characters.GetTextElement();
            if (element == " ")
                space = characters.ElementIndex;
            var end = characters.ElementIndex + element.Length;
            if (end > room)
                break;
            starts.Add(characters.ElementIndex);
            blank.Add(string.IsNullOrWhiteSpace(element));
            cut = end;
        }
        if (space * 2 >= cut && space > 0)
            cut = space;
        // Spaces before the ellipsis go, but only ones that are characters of their own.
        // TrimEnd also took the space a sign like U+0600 holds, and the sign joined the ellipsis.
        // A sign left last with nothing to hold (a line break came after it) joins the ellipsis
        // too, so it goes as well.
        var last = starts.Count - 1;
        while (last >= 0 && starts[last] >= cut)
            last--;
        while (last >= 0 && (blank[last] || !EllipsisStandsAlone(text[..cut])))
            cut = starts[last--];
        return text[..cut] + "…";
    }

    private static bool EllipsisStandsAlone(string kept) =>
        StringInfo.ParseCombiningCharacters(kept + "…")[^1] == kept.Length;
}

/// <summary>Builds the pause and resume requests and decides what the tray says about their answers.</summary>
public static class EnginePause
{
    /// <param name="forMinutes">How long until it resumes by itself, or null for until resumed.</param>
    public static string PauseCommand(bool stayPaused, int? forMinutes = null) =>
        "PAUSE " + (forMinutes is { } minutes
            ? JsonSerializer.Serialize(new { stayPaused, forMinutes = minutes })
            : JsonSerializer.Serialize(new { stayPaused }));

    public const string ResumeCommand = "RESUME";

    /// <summary>
    /// The connection dropped before the answer came, so whether it worked isn't known. The
    /// status in the window catches up on the next poll.
    /// </summary>
    private static readonly TrayNotice NoReply = new("Engine_NoReply_Title", BodyKey: "Engine_ConnectionLost", IsWarning: true);

    /// <summary>
    /// What to say once the service answers a pause. Status is null when the reply wasn't one.
    /// <paramref name="stayRequested"/> is whether the pause asked to stay paused after a restart.
    /// </summary>
    public static TrayNotice AfterPause(string? reply, DiagnosticInfo? status, bool stayRequested = false)
    {
        if (reply is null)
            return NoReply;
        if (status is not { Paused: true })
            return new TrayNotice("Pause_Failed_Title", Body: Reason(reply, status), IsWarning: true);
        string? stayWarning = status.StayPaused == stayRequested ? null
            : stayRequested ? "Pause_StayNotSaved_Body" : "Pause_StayNotCleared_Body";
        if (!string.IsNullOrWhiteSpace(status.DriverLoadedReason))
            return new TrayNotice("Pause_StillLoaded_Title", Body: status.DriverLoadedReason, IsWarning: true,
                ExtraKey: stayWarning);
        return new TrayNotice("Status_Paused", BodyKey: "Pause_Unloaded_Body", IsWarning: stayWarning is not null,
            ExtraKey: stayWarning);
    }

    /// <summary>What to say once the service answers a resume.</summary>
    public static TrayNotice AfterResume(string? reply, DiagnosticInfo? status) =>
        reply is null ? NoReply
        : status is not { Running: true, Paused: false }
            ? new TrayNotice("Resume_Failed_Title", Body: Reason(reply, status), IsWarning: true)
        : status.StayPaused
            ? new TrayNotice("Resume_Done_Title", BodyKey: "Resume_Done_Body", IsWarning: true,
                ExtraKey: "Resume_StayNotCleared_Body")
            : new TrayNotice("Resume_Done_Title", BodyKey: "Resume_Done_Body");

    /// <summary>
    /// A pause can leave the driver loaded because another program still has it open. It unloads by itself
    /// when that program closes, and this says so on the first poll that sees it. When that also cleared the
    /// error of a resume refused while the driver was unloading, it says Resume works now instead. An error
    /// that stays (a resume that failed for another reason) isn't fixed by the unload, so it doesn't.
    /// </summary>
    public static TrayNotice? AfterPoll(DiagnosticInfo? previous, DiagnosticInfo current)
    {
        if (current.Paused && !string.IsNullOrWhiteSpace(current.AutoPausedByProcess)
            && !string.Equals(previous?.AutoPausedByProcess, current.AutoPausedByProcess, StringComparison.OrdinalIgnoreCase))
        {
            var process = current.AutoPausedByProcess;
            if (!string.IsNullOrWhiteSpace(current.DriverLoadedReason))
                return new TrayNotice("AutoPause_Started_Title",
                    Body: LocalizationManager.Format("AutoPause_StartedHeld_Body", process, current.DriverLoadedReason),
                    IsWarning: true);
            return new TrayNotice("AutoPause_Started_Title",
                Body: LocalizationManager.Format("AutoPause_Started_Body", process));
        }

        if (previous is { Paused: true } && !string.IsNullOrWhiteSpace(previous.AutoPausedByProcess)
            && !current.Paused && current.Running)
        {
            return new TrayNotice("AutoPause_Resumed_Title",
                Body: LocalizationManager.Format("AutoPause_Resumed_Body", previous.AutoPausedByProcess));
        }

        return previous is { Paused: true } && !string.IsNullOrWhiteSpace(previous.DriverLoadedReason) &&
            current.Paused && string.IsNullOrWhiteSpace(current.DriverLoadedReason)
                ? new TrayNotice("Pause_Unloaded_Title",
                    BodyKey: !string.IsNullOrWhiteSpace(previous.EngineError) && string.IsNullOrWhiteSpace(current.EngineError)
                        ? "Pause_CanResume_Body" : "Pause_Unloaded_Body")
                : null;
    }

    /// <summary>
    /// What to say about a paused engine: auto-pause trigger, why a resume failed or was refused,
    /// and what still holds the driver. Null when there's nothing to add.
    /// </summary>
    public static string? PausedDetail(DiagnosticInfo status)
    {
        var autoPause = string.IsNullOrWhiteSpace(status.AutoPausedByProcess)
            ? null
            : LocalizationManager.Format("AutoPause_PausedDetail", status.AutoPausedByProcess);
        var error = string.IsNullOrWhiteSpace(status.EngineError) ? null : status.EngineError;
        var reason = string.IsNullOrWhiteSpace(status.DriverLoadedReason) ? null : status.DriverLoadedReason;

        var parts = new List<string>(3);
        if (autoPause is not null)
            parts.Add(autoPause);
        if (error is not null)
            parts.Add(error);
        if (reason is not null && (error is null || !error.Contains(reason, StringComparison.Ordinal)))
            parts.Add(reason);

        return parts.Count == 0 ? null : LocalizationManager.JoinSentences(parts);
    }

    private static string? Reason(string? reply, DiagnosticInfo? status)
    {
        if (status is { Paused: true } && PausedDetail(status) is { } detail)
            return detail;
        if (!string.IsNullOrWhiteSpace(status?.EngineError))
            return status.EngineError;
        if (string.IsNullOrWhiteSpace(reply))
            return null;
        try
        {
            using var document = JsonDocument.Parse(reply);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("error", out var error) &&
                   error.ValueKind == JsonValueKind.String &&
                   !string.IsNullOrWhiteSpace(error.GetString())
                ? error.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
