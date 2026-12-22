using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Threading;

namespace OpenNetLimit.UI.Services;

/// <summary>
/// Has a screen reader say an element's text when it changes. Marking the element as a live region
/// isn't enough on its own: WPF leaves raising the event to the app, which is what this does.
/// </summary>
public static class Announce
{
    /// <summary>Bind it to the same text the element shows. The first text, and an empty one, isn't announced.</summary>
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(Announce), new PropertyMetadata(null, OnTextChanged));

    public static string? GetText(DependencyObject target) => (string?)target.GetValue(TextProperty);
    public static void SetText(DependencyObject target, string? value) => target.SetValue(TextProperty, value);

    private static void OnTextChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not FrameworkElement element)
            return;
        if (AutomationProperties.GetLiveSetting(element) == AutomationLiveSetting.Off)
            AutomationProperties.SetLiveSetting(element, AutomationLiveSetting.Polite);
        if (!element.IsLoaded || string.IsNullOrEmpty((string?)e.NewValue)
            || !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            return;
        // After the element itself shows the new text, since the reader asks it what it says.
        element.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => Raise(element));
    }

    /// <summary>For text set from code: has a screen reader say what the element says now.</summary>
    public static void Now(FrameworkElement element)
    {
        if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            element.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => Raise(element));
    }

    private static void Raise(FrameworkElement element)
    {
        if (!element.IsVisible)
            return;
        var peer = UIElementAutomationPeer.FromElement(element) ?? UIElementAutomationPeer.CreatePeerForElement(element);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
