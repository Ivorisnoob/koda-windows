using Koda.Core.Cloud;
using Koda.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Koda.Pages;

/// <summary>Send to Device: plays or opens an album, playlist, artist or song on another of the
/// account's devices. Playing it there is what people send for, so it's the default button.</summary>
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

            // Devices on now come first: they get it at once.
            devices = [.. devices.OrderByDescending(d => d.Online)];
            var list = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 320 };
            foreach (var device in devices)
            {
                var row = new StackPanel { Padding = new Thickness(0, 6, 0, 6) };
                row.Children.Add(new TextBlock { Text = device.Name, TextTrimming = TextTrimming.CharacterEllipsis });
                row.Children.Add(new TextBlock
                {
                    Text = device.Online ? device.NowPlaying is { } song ? "On now · " + song : "On now"
                        : "Gets it next time Koda opens there",
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                list.Items.Add(new ListViewItem { Content = row });
            }
            list.SelectedIndex = 0;
            var panel = new StackPanel { Spacing = 12, MinWidth = 320 };
            panel.Children.Add(new TextBlock
            {
                Text = item.Title, TextWrapping = TextWrapping.Wrap,
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            });
            panel.Children.Add(list);
            var dialog = new ContentDialog
            {
                Title = "Send to Device", Content = panel, XamlRoot = root,
                PrimaryButtonText = "Play There", SecondaryButtonText = "Open There", CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
            };
            list.SelectionChanged += (_, _) =>
                dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = list.SelectedIndex >= 0;
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.None || list.SelectedIndex < 0) return;
            await CloudHost.SendItemAsync(devices[list.SelectedIndex],
                result == ContentDialogResult.Primary ? "play_item" : "open_item", item);
        }
        catch (Exception e) { App.Shell?.Note(CloudHost.Error(e)); }
    }
}
