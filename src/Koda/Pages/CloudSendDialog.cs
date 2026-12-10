using Koda.Core.Cloud;
using Koda.Services;
using Microsoft.UI.Xaml.Controls;

namespace Koda.Pages;

internal static class CloudSendDialog
{
    internal static async Task ShowAsync(CloudItem item)
    {
        var root = App.Shell?.Content?.XamlRoot;
        if (root is null) return;
        try
        {
            var devices = await CloudHost.ReadSendDevicesAsync();
            if (devices.Length == 0)
            {
                App.Shell?.Note("Add another device in Settings → Koda Cloud first.");
                return;
            }

            var choices = new ComboBox
            {
                Header = "Device", MinWidth = 230, SelectedIndex = -1,
                ItemsSource = devices.Select(d => d.Name + (d.Online ? " · Online" : " · Will open when it syncs")).ToArray(),
            };
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock { Text = item.Title, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap });
            panel.Children.Add(choices);
            var dialog = new ContentDialog
            {
                Title = "Send to Device", Content = panel, XamlRoot = root,
                PrimaryButtonText = "Open there", SecondaryButtonText = "Play there", CloseButtonText = "Cancel",
                IsPrimaryButtonEnabled = false, IsSecondaryButtonEnabled = false,
            };
            choices.SelectionChanged += (_, _) =>
            {
                dialog.IsPrimaryButtonEnabled = choices.SelectedIndex >= 0;
                dialog.IsSecondaryButtonEnabled = choices.SelectedIndex >= 0;
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.None || choices.SelectedIndex < 0) return;
            await CloudHost.SendItemAsync(devices[choices.SelectedIndex],
                result == ContentDialogResult.Primary ? "open_item" : "play_item", item);
        }
        catch (Exception e) { App.Shell?.Note(CloudHost.Error(e)); }
    }
}
