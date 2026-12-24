using System.Text.Json;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>
/// Reads and changes how long the service keeps history, for the Settings dialog. Keeping less
/// says what goes and when, with Undo for as long as nothing has gone yet.
/// </summary>
internal sealed class HistoryRetentionEditor(Func<string, Task<string?>> send, NoticeViewModel notices)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>The notice that offers Undo, and when the cleanup makes that too late.</summary>
    private (Notice Notice, DateTime Until)? _undoable;

    /// <summary>What's set now, or null when the service doesn't say.</summary>
    public async Task<HistoryRetentionStatus?> ReadAsync() => StatusIn(await send("HISTORY"));

    public async Task SaveAsync(HistoryRetentionChange change)
    {
        if (await SendAsync(change) is not { } saved)
            return;
        // What an earlier change said would go may not go anymore.
        if (_undoable is { } earlier)
            notices.Withdraw(earlier.Notice);
        _undoable = null;
        if (saved is not { Previous: { } before, NextCleanupAt: { } next }
            || Removes(saved.Retention, before, next) is not { } text)
            return;
        var notice = new Notice(text, ActionText: LocalizationManager.Text("Rules_Undo"),
            Action: () => UndoAsync(HistoryRetentionChange.Between(saved.Retention, before), saved.LastCleanupAt));
        _undoable = (notice, next);
        notices.Show(notice);
    }

    /// <summary>Takes the offer to undo away once the cleanup has run, since the history it would keep is gone.</summary>
    public void WithdrawUndoIfLate(DateTime utcNow)
    {
        if (_undoable is not { } undoable || utcNow < undoable.Until)
            return;
        _undoable = null;
        notices.Withdraw(undoable.Notice);
    }

    /// <summary>What goes at the next cleanup with <paramref name="kept"/> in place of <paramref name="before"/>, or null when nothing more does.</summary>
    internal static string? Removes(HistoryRetention kept, HistoryRetention before, DateTime nextCleanupUtc)
    {
        var at = LocalTime(nextCleanupUtc);
        return (kept.ShortensHourly(before), kept.ShortensDaily(before)) switch
        {
            (true, true) => LocalizationManager.Format("History_RemovesBoth", kept.HourlyDays, kept.DailyDays, at),
            (true, false) => LocalizationManager.Format("History_RemovesHourly", kept.HourlyDays, at),
            (false, true) => LocalizationManager.Format("History_RemovesDaily", kept.DailyDays, at),
            _ => null
        };
    }

    private async Task UndoAsync(HistoryRetentionChange back, DateTime? lastCleanup)
    {
        _undoable = null;
        if (await SendAsync(back) is not { } restored)
            return;
        // It can have run between the change and the click. What it took doesn't come back.
        notices.Show(new Notice(restored.LastCleanupAt is { } ran && ran != lastCleanup
            ? LocalizationManager.Format("History_RestoredLate", LocalTime(ran))
            : LocalizationManager.Text("History_Restored")));
    }

    /// <summary>Sends a change and gives what's set now. Null when it didn't work, with the reason shown.</summary>
    private async Task<HistoryRetentionStatus?> SendAsync(HistoryRetentionChange change)
    {
        var reply = await send($"SET_HISTORY {JsonSerializer.Serialize(change, JsonOptions)}");
        if (StatusIn(reply) is { } saved)
            return saved;
        notices.Show(new Notice(
            reply is null ? LocalizationManager.Text("Engine_ConnectionLost")
                : RulesViewModel.ErrorOf(reply) ?? LocalizationManager.Text("Settings_InvalidServiceResponse"),
            IsError: true));
        return null;
    }

    private static HistoryRetentionStatus? StatusIn(string? reply)
    {
        if (reply is null || RulesViewModel.ErrorOf(reply) is not null)
            return null;
        try
        {
            return JsonSerializer.Deserialize<HistoryRetentionStatus>(reply, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string LocalTime(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZoneInfo.Local).ToString("g");
}
