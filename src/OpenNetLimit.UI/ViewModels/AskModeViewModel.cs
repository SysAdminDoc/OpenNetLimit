using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>
/// Manages Ask mode toggle state, pending connection prompts, arrival notifications, and
/// service round-trips for Ask mode commands.
/// </summary>
public sealed class AskModeViewModel : INotifyPropertyChanged
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly Func<string, Task<string?>> _sendCommand;
    private readonly Func<bool> _isConnected;
    private readonly Func<string?> _getEditHint;
    private readonly HashSet<Guid> _seenAskIds = [];

    private bool _askModeEnabled;
    public bool AskModeEnabled
    {
        get => _askModeEnabled;
        private set => SetField(ref _askModeEnabled, value);
    }

    private bool _askWhenMetered;
    public bool AskWhenMetered
    {
        get => _askWhenMetered;
        private set => SetField(ref _askWhenMetered, value);
    }

    private bool _onForMetered;

    /// <summary>Why Ask mode is on when nobody turned it on by hand, or null.</summary>
    public string? AskOnReason => _onForMetered ? LocalizationManager.Text("Ask_OnForMetered") : null;

    public bool HasAskOnReason => _onForMetered;

    private void SetOnForMetered(bool on)
    {
        if (_onForMetered == on)
            return;
        _onForMetered = on;
        OnPropertyChanged(nameof(AskOnReason));
        OnPropertyChanged(nameof(HasAskOnReason));
    }

    private IReadOnlyList<AskPrompt> _askPending = [];
    public IReadOnlyList<AskPrompt> AskPending
    {
        get => _askPending;
        private set
        {
            _askPending = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasAskPending));
            OnPropertyChanged(nameof(AskPendingDisplay));
        }
    }

    public bool HasAskPending => AskPending.Count > 0;

    public string AskPendingDisplay => LocalizationManager.Format(
        AskPending.Count == 1 ? "Ask_WaitingOne" : "Ask_WaitingMany", AskPending.Count);

    public bool CanChangeAskMode => _getEditHint() is null;

    public string AskModeHint => _getEditHint() ?? LocalizationManager.Text("Ask_ModeHint");

    public string AskWhenMeteredHint => _getEditHint() ?? LocalizationManager.Text("Ask_MeteredHint");

    /// <summary>A program that wasn't waiting before is waiting for an answer now.</summary>
    public event Action? AskPromptsArrived;

    /// <summary>An answer went through, but there's more to say about it than the prompt closing does.</summary>
    public event Action<Notice>? NoticeRaised;

    public event PropertyChangedEventHandler? PropertyChanged;

    public AskModeViewModel(
        Func<string, Task<string?>> sendCommand,
        Func<bool> isConnected,
        Func<string?> getEditHint)
    {
        _sendCommand = sendCommand;
        _isConnected = isConnected;
        _getEditHint = getEditHint;
    }

    public void ApplyStatusReply(string? reply)
    {
        if (reply is null || RulesViewModel.ErrorOf(reply) is not null)
            return;
        AskStatus? status;
        try
        {
            status = JsonSerializer.Deserialize<AskStatus>(reply, JsonOptions);
        }
        catch (JsonException)
        {
            return;
        }
        if (status is null)
            return;

        AskModeEnabled = status.Enabled;
        AskWhenMetered = status.AskWhenMetered;
        SetOnForMetered(status.OnForMetered);
        bool arrived = status.Pending.Any(p => !_seenAskIds.Contains(p.Id));
        _seenAskIds.Clear();
        _seenAskIds.UnionWith(status.Pending.Select(p => p.Id));
        if (arrived || status.Pending.Count != AskPending.Count
            || !status.Pending.Select(p => (p.Id, p.HeldPackets, p.ProcessIds.Length, p.SuggestedWildcardPath, p.VerifiedPublisher))
                .SequenceEqual(AskPending.Select(p => (p.Id, p.HeldPackets, p.ProcessIds.Length, p.SuggestedWildcardPath, p.VerifiedPublisher))))
            AskPending = status.Pending;
        if (arrived)
            AskPromptsArrived?.Invoke();
    }

    internal void ApplyMarketingFixture(IReadOnlyList<AskPrompt> prompts)
    {
        AskModeEnabled = true;
        _seenAskIds.Clear();
        _seenAskIds.UnionWith(prompts.Select(p => p.Id));
        AskPending = prompts;
    }

    /// <summary>Turns Ask mode on or off and returns the status message to display on the Applications card.</summary>
    internal Task<LimitOutcome> SetAskModeAsync(bool enabled) =>
        SetAsync(JsonSerializer.Serialize(new { enabled }, JsonOptions),
            () => AskModeEnabled ? "Ask_TurnedOn" : "Ask_TurnedOff");

    /// <summary>Sets whether Ask mode also comes on by itself on metered connections.</summary>
    internal Task<LimitOutcome> SetAskWhenMeteredAsync(bool askWhenMetered) =>
        SetAsync(JsonSerializer.Serialize(new { askWhenMetered }, JsonOptions),
            () => AskWhenMetered ? "Ask_MeteredTurnedOn" : "Ask_MeteredTurnedOff");

    private async Task<LimitOutcome> SetAsync(string body, Func<string> outcomeKey)
    {
        var reply = _isConnected()
            ? await _sendCommand($"SET_ASK_MODE {body}")
            : null;
        var error = RulesViewModel.ErrorOf(reply);
        if (error is null)
            ApplyStatusReply(reply);
        // The switches go back to what the service has, whatever the click made them.
        OnPropertyChanged(nameof(AskModeEnabled));
        OnPropertyChanged(nameof(AskWhenMetered));
        return error is not null
            ? new LimitOutcome(error, IsError: true)
            : new LimitOutcome(LocalizationManager.Text(outcomeKey()), IsError: false, reply);
    }

    /// <summary>Sends an answer for a waiting program. Returns why it didn't go through, or null.</summary>
    public async Task<string?> AnswerAskAsync(AskAnswer answer)
    {
        var reply = _isConnected()
            ? await _sendCommand($"ASK_ANSWER {JsonSerializer.Serialize(answer, JsonOptions)}")
            : null;
        if (RulesViewModel.ErrorOf(reply) is { } error)
            return error;
        ApplyStatusReply(reply);
        // The answer went through, so the prompt goes. That its rule won't last is said in the app.
        if (Notice.ForChange(string.Empty, reply) is { NotSaved: true } notSaved)
            NoticeRaised?.Invoke(notSaved);
        return null;
    }

    /// <summary>
    /// Forgets the waiting programs after the service went away: their prompts went with it, and
    /// an answer to one would go nowhere. Once it's back, what it's waiting on counts as new and
    /// brings the prompt up again.
    /// </summary>
    public void Reset()
    {
        _seenAskIds.Clear();
        SetOnForMetered(false);
        if (AskPending.Count > 0)
            AskPending = [];
    }

    public void NotifyAccessChanged()
    {
        OnPropertyChanged(nameof(CanChangeAskMode));
        OnPropertyChanged(nameof(AskModeHint));
        OnPropertyChanged(nameof(AskWhenMeteredHint));
    }

    public void Relocalize()
    {
        OnPropertyChanged(nameof(AskModeHint));
        OnPropertyChanged(nameof(AskWhenMeteredHint));
        OnPropertyChanged(nameof(AskPendingDisplay));
        OnPropertyChanged(nameof(AskOnReason));
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
