using System.Windows;
using System.Windows.Controls;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace OpenNetLimit.UI.Services;

/// <summary>
/// Ends text that doesn't fit in an ellipsis and shows all of it on hover, only while it is actually cut.
/// </summary>
public static class TrimmedText
{
    public static readonly DependencyProperty ShowInFullOnHoverProperty = DependencyProperty.RegisterAttached(
        "ShowInFullOnHover", typeof(bool), typeof(TrimmedText), new PropertyMetadata(false, OnChanged));

    /// <summary>What the tooltip says when it isn't the text itself, such as the whole path behind a file name.</summary>
    public static readonly DependencyProperty FullTextProperty = DependencyProperty.RegisterAttached(
        "FullText", typeof(string), typeof(TrimmedText), new PropertyMetadata(null));

    public static bool GetShowInFullOnHover(DependencyObject target) => (bool)target.GetValue(ShowInFullOnHoverProperty);
    public static void SetShowInFullOnHover(DependencyObject target, bool value) => target.SetValue(ShowInFullOnHoverProperty, value);

    public static string? GetFullText(DependencyObject target) => (string?)target.GetValue(FullTextProperty);
    public static void SetFullText(DependencyObject target, string? value) => target.SetValue(FullTextProperty, value);

    /// <summary>The tooltip for a block of text, or null when the reader already sees everything.</summary>
    internal static string? HoverText(TextBlock block)
    {
        if (string.IsNullOrEmpty(block.Text))
            return null;
        var full = GetFullText(block);
        if (!string.IsNullOrEmpty(full) && full != block.Text)
            return full;
        return IsCut(block) ? block.Text : null;
    }

    internal static bool IsCut(TextBlock block)
    {
        if (block.ActualWidth <= 0)
            return false;
        // Measured on a copy: measuring the live block would disturb its layout.
        var probe = new TextBlock
        {
            Text = block.Text,
            FontFamily = block.FontFamily,
            FontSize = block.FontSize,
            FontStretch = block.FontStretch,
            FontStyle = block.FontStyle,
            FontWeight = block.FontWeight,
            Padding = block.Padding,
            TextWrapping = block.TextWrapping
        };
        var width = block.TextWrapping == TextWrapping.NoWrap ? double.PositiveInfinity : block.ActualWidth;
        probe.Measure(new System.Windows.Size(width, double.PositiveInfinity));
        return probe.DesiredSize.Width > block.ActualWidth + 0.5 || probe.DesiredSize.Height > block.ActualHeight + 0.5;
    }

    private static void OnChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not TextBlock block)
            return;
        block.MouseEnter -= OnMouseEnter;
        if ((bool)e.NewValue)
            block.MouseEnter += OnMouseEnter;
    }

    private static void OnMouseEnter(object sender, MouseEventArgs e)
    {
        var block = (TextBlock)sender;
        block.ToolTip = HoverText(block);
    }
}
