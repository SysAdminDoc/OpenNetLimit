using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Threading;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>How something the user did turned out.</summary>
/// <param name="Detail">A longer version for the tooltip, when there's more to say than fits.</param>
/// <param name="ActionText">What the button beside it says, such as Undo.</param>
/// <param name="Stays">Work still going on, so it's up until the outcome takes its place.</param>
/// <param name="StillStands">Whether the button still has something to do. With it, the notice comes back after another covered it.</param>
public sealed record Notice(
    string Text,
    bool IsError = false,
    string? Detail = null,
    string? ActionText = null,
    Func<Task>? Action = null,
    bool Stays = false,
    Func<bool>? StillStands = null);

/// <summary>
/// The one line beside the tabs that says how things turned out, for every tab. The latest takes
/// the place of the one before. One that only confirms something leaves by itself. An error, or
/// one that offers Undo, waits to be dismissed. Undo for a deleted rule also comes back after
/// others covered it, since it's the only way to get the rule back.
/// </summary>
public sealed class NoticeViewModel : INotifyPropertyChanged
{
    internal static readonly TimeSpan ShownFor = TimeSpan.FromSeconds(10);

    private readonly DispatcherTimer _timer;
    private Notice? _current;
    private Notice? _covered;
    private bool _held;

    public NoticeViewModel()
    {
        _timer = new DispatcherTimer { Interval = ShownFor };
        _timer.Tick += (_, _) => TimeUp();
    }

    public bool IsVisible => _current is not null;
    public string? Text => _current?.Text;
    public string? Detail => _current is null ? null : _current.Detail ?? _current.Text;
    public bool IsError => _current?.IsError == true;
    public string? ActionText => _current?.ActionText;
    public bool HasAction => _current?.Action is not null;

    /// <summary>Whether it's due to leave by itself.</summary>
    internal bool IsLeaving => _timer.IsEnabled;

    public void Show(Notice notice)
    {
        // Only the latest delete can be undone, so its notice takes the place of an earlier one for good.
        if (notice.StillStands is not null)
            _covered = null;
        else if (_current?.StillStands is not null)
            _covered = _current;
        _current = notice;
        OnChanged();
        StartTimer();
    }

    /// <summary>Takes the line away. A deleted rule's Undo that it covered comes back while it still works.</summary>
    public void Dismiss()
    {
        if (_current is null)
            return;
        var covered = _covered;
        _covered = null;
        _current = covered?.StillStands?.Invoke() == true ? covered : null;
        _timer.Stop();
        OnChanged();
    }

    /// <summary>Takes away the line and anything it covered, once none of it applies anymore.</summary>
    public void Clear()
    {
        _covered = null;
        Dismiss();
    }

    /// <summary>An error about a service that has come back since says nothing useful anymore.</summary>
    public void DismissError()
    {
        if (IsError)
            Dismiss();
    }

    /// <summary>The pointer or keyboard is on it, so it doesn't leave while it's being read.</summary>
    public void Hold()
    {
        _held = true;
        _timer.Stop();
    }

    public void Release()
    {
        _held = false;
        StartTimer();
    }

    /// <summary>Does what the button says. The line goes first, since the outcome puts up its own.</summary>
    public async Task ActAsync()
    {
        if (_current?.Action is not { } action)
            return;
        Dismiss();
        await action();
    }

    internal void TimeUp()
    {
        if (!_held)
            Dismiss();
    }

    private void StartTimer()
    {
        _timer.Stop();
        if (_current is { IsError: false, Action: null, Stays: false } && !_held)
            _timer.Start();
    }

    private void OnChanged()
    {
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(ActionText));
        OnPropertyChanged(nameof(HasAction));
        OnPropertyChanged(nameof(IsVisible));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
