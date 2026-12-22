using System.Windows;
using MediaBrush = System.Windows.Media.Brush;

namespace OpenNetLimit.UI.Services;

/// <summary>The hover, pressed and disabled fills of a button, so every kind of button shares one template.</summary>
public static class ButtonLook
{
    public static readonly DependencyProperty HoverProperty = Register("Hover");
    public static readonly DependencyProperty PressedProperty = Register("Pressed");
    public static readonly DependencyProperty DisabledProperty = Register("Disabled");

    public static MediaBrush? GetHover(DependencyObject target) => (MediaBrush?)target.GetValue(HoverProperty);
    public static void SetHover(DependencyObject target, MediaBrush? value) => target.SetValue(HoverProperty, value);

    public static MediaBrush? GetPressed(DependencyObject target) => (MediaBrush?)target.GetValue(PressedProperty);
    public static void SetPressed(DependencyObject target, MediaBrush? value) => target.SetValue(PressedProperty, value);

    public static MediaBrush? GetDisabled(DependencyObject target) => (MediaBrush?)target.GetValue(DisabledProperty);
    public static void SetDisabled(DependencyObject target, MediaBrush? value) => target.SetValue(DisabledProperty, value);

    private static DependencyProperty Register(string name) =>
        DependencyProperty.RegisterAttached(name, typeof(MediaBrush), typeof(ButtonLook), new PropertyMetadata(null));
}
