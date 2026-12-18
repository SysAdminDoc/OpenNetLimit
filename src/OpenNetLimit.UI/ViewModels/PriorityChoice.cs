using System.ComponentModel;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>One entry of a row's priority list. The label follows the language shown.</summary>
public sealed class PriorityChoice : INotifyPropertyChanged
{
    private PriorityChoice(TrafficPriority value)
    {
        Value = value;
        Label = AppLimitActions.PriorityName(value);
    }

    /// <summary>High first, the way the list reads.</summary>
    public static IReadOnlyList<PriorityChoice> All { get; } =
        [new(TrafficPriority.High), new(TrafficPriority.Normal), new(TrafficPriority.Low)];

    public TrafficPriority Value { get; }
    public string Label { get; private set; }

    public static void Relocalize()
    {
        foreach (var choice in All)
        {
            choice.Label = AppLimitActions.PriorityName(choice.Value);
            choice.PropertyChanged?.Invoke(choice, new PropertyChangedEventArgs(nameof(Label)));
        }
    }

    public override string ToString() => Label;

    public event PropertyChangedEventHandler? PropertyChanged;
}
