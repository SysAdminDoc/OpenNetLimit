using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using OpenNetLimit.UI;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;
using DataGrid = System.Windows.Controls.DataGrid;
using Path = System.IO.Path;

namespace OpenNetLimit.Tests;

/// <summary>The app list's icons. The rows resolve text, so no other test may switch the language.</summary>
[Collection(CultureSwitchingCollection.Name)]
public sealed class AppIconsTests
{
    private static readonly string Cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
    private static readonly string Missing = Path.Combine(Environment.SystemDirectory, "onl-no-such-program.exe");

    [Fact]
    public async Task AnIcon_IsReadOncePerPath_AndCanCrossThreads()
    {
        var icon = await AppIcons.Of(Cmd);

        Assert.NotNull(icon);
        Assert.True(icon.IsFrozen);
        Assert.Same(icon, await AppIcons.Of(Cmd.ToUpperInvariant()));
        Assert.Null(await AppIcons.Of(Missing));
    }

    [Fact]
    public void ARow_ShowsItsProgramsIcon_OrTheNeutralOne_AndAScreenReaderSkipsBoth()
    {
        WpfApp.RunAndWait(async () =>
        {
            var icon = await AppIcons.Of(Cmd);
            await AppIcons.Of(Missing);
            var window = new MainWindow();
            try
            {
                var viewModel = Assert.IsType<MainViewModel>(window.DataContext);
                var cmd = new ProcessViewModel { ProcessId = 7, ProcessName = "cmd", ProcessPath = Cmd };
                // Pinned, so the pin on its icon is drawn and a screen reader still skips it.
                var gone = new ProcessViewModel { ProcessId = 8, ProcessName = "gone", ProcessPath = Missing, IsPinned = true };
                viewModel.Processes.Add(cmd);
                viewModel.Processes.Add(gone);
                var grid = Assert.IsType<DataGrid>(window.FindName("ProcessGrid"));
                grid.Measure(new Size(1000, 400));
                grid.Arrange(new Rect(0, 0, 1000, 400));
                grid.UpdateLayout();

                foreach (var (row, shown) in new[] { (cmd, icon), (gone, null) })
                {
                    var cell = grid.Columns[0].GetCellContent(row);
                    var border = Assert.Single(Within<Border>(cell), b => b.Background is ImageBrush);
                    Assert.Same(shown, ((ImageBrush)border.Background).ImageSource);
                    Assert.Equal(shown is null ? Visibility.Visible : Visibility.Collapsed, Assert.Single(Within<System.Windows.Shapes.Path>(border)).Visibility);
                    Assert.IsType<ToggleButtonAutomationPeer>(Assert.Single(new FrameworkElementAutomationPeer(cell).GetChildren()));
                }
            }
            finally
            {
                window.RequestForceClose();
                window.Close();
            }
        });
    }

    private static IEnumerable<T> Within<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
                yield return match;
            foreach (var deeper in Within<T>(child))
                yield return deeper;
        }
    }
}
