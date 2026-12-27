using System.Windows.Controls.Primitives;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.ViewModels;
using WpfButton = System.Windows.Controls.Button;
using WpfContextMenu = System.Windows.Controls.ContextMenu;
using WpfMenuItem = System.Windows.Controls.MenuItem;
using WpfTextBlock = System.Windows.Controls.TextBlock;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace OpenNetLimit.UI.Services;

/// <summary>
/// The buttons that add the network the PC is on to a list, in the rule editor, the profile
/// triggers and Settings. They take the network the traffic goes out on, not a VPN or a Hyper-V
/// switch beside it, and when several are, they open a list under the button to pick one from.
/// </summary>
internal static class NetworkPicker
{
    /// <summary>The networks the button adds, or none before the service has said.</summary>
    public static string[] Choices(NetworkState? network) => network?.InUse() ?? [];

    /// <summary>
    /// Adds the network in use to <paramref name="box"/>, or opens the list of them under
    /// <paramref name="button"/> when there are several. Returns the list it opened, or null.
    /// </summary>
    public static WpfContextMenu? Add(WpfButton button, NetworkState? network, WpfTextBox box)
    {
        var names = Choices(network);
        if (names.Length <= 1)
        {
            box.Text = RuleDraft.AddNetworks(box.Text, names);
            return null;
        }
        var menu = new WpfContextMenu
        {
            PlacementTarget = button,
            Placement = PlacementMode.Bottom,
            FlowDirection = button.FlowDirection
        };
        foreach (var name in names)
        {
            // A TextBlock, so an underscore in a network's name isn't taken for an access key.
            var item = new WpfMenuItem { Header = new WpfTextBlock { Text = name } };
            item.Click += (_, _) => box.Text = RuleDraft.AddNetworks(box.Text, [name]);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
        return menu;
    }
}
