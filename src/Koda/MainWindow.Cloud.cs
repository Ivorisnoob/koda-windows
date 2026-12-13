using System;
using System.Linq;
using System.Threading.Tasks;
using Koda.Helpers;
using Koda.Pages;
using Koda.Playback;
using Koda.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Koda;

/// <summary>
/// Koda Cloud in the player bar, as Koda for Android has it under its mini player: a Devices
/// button beside Queue lists the other devices that are on now, to take what one plays (Play
/// here) or to control it there; and while nothing is loaded here and another device plays, the
/// bar becomes that device's remote ("Playing on Pixel"), so the song can be paused, skipped or
/// brought here without opening Settings.
/// </summary>
public sealed partial class MainWindow
{
    private Grid? _remoteBar;
    private Image? _remoteCover;
    private TextBlock? _remoteTitle;
    private TextBlock? _remoteWhere;
    private FontIcon? _remotePlayGlyph;
    private Button? _remotePlay;
    private string? _remoteId;
    private string? _devicesDrawn;
    // The Devices list that's open, from the player bar or the remote bar: the one to redraw and to close.
    private Flyout? _openDevices;

    private void StartCloudBar(DispatcherQueue dispatch)
    {
        CloudDevicesButton.Flyout = DevicesFlyout();
        CloudHost.Changed += () => dispatch.TryEnqueue(CloudBarChanged);
        Playback.TrackChanged += () => dispatch.TryEnqueue(UpdateVideoBar);
        CloudBarChanged();
    }

    private void CloudBarChanged()
    {
        CloudDevicesButton.Visibility = CloudHost.IsConnected ? Visibility.Visible : Visibility.Collapsed;
        if (_openDevices is { IsOpen: true } open && DevicesKey() != _devicesDrawn)
        {
            open.Content = DevicesPanel();
        }

        UpdateVideoBar();
    }

    /// <summary>The device whose remote the bar shows: only while nothing is loaded on this PC,
    /// so the bar never hides a song of this PC's own.</summary>
    private static CloudHost.Remote? ShownRemote()
    {
        if (!CloudHost.IsConnected || PlaybackService.Instance.CurrentSong is not null)
        {
            return null;
        }

        var playing = CloudHost.Playing;
        return playing.FirstOrDefault(r => r.Playing) ?? playing.FirstOrDefault();
    }

    private void UpdateRemoteBar(CloudHost.Remote? remote)
    {
        if (remote is null)
        {
            if (_remoteBar is not null)
            {
                _remoteBar.Visibility = Visibility.Collapsed;
            }

            return;
        }

        _remoteBar ??= RemoteBar();
        _remoteBar.Visibility = Visibility.Visible;
        if (_remoteId != remote.Id || _remoteTitle!.Text != remote.Item.Title)
        {
            Art.SetSource(_remoteCover!, Uri.TryCreate(remote.Item.ArtworkUrl, UriKind.Absolute, out var art) ? new Koda.Core.Artwork(art) : null);
        }

        _remoteId = remote.Id;
        _remoteTitle!.Text = remote.Item.Title;
        _remoteWhere!.Text = (remote.Playing ? "Playing on " : "Paused on ") + remote.Name;
        _remotePlayGlyph!.Glyph = remote.Playing ? "" : "";
        var label = (remote.Playing ? "Pause on " : "Play on ") + remote.Name;
        ToolTipService.SetToolTip(_remotePlay, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_remotePlay!, label);
    }

    private Grid RemoteBar()
    {
        var bar = new Grid { Height = 84, Padding = new Thickness(12, 0, 12, 0), ColumnSpacing = 16 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 200 });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var hairline = new Border
        {
            Height = 1,
            Margin = new Thickness(-12, 0, -12, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Background = CloudBrush("DividerStrokeColorDefaultBrush"),
        };
        Grid.SetColumnSpan(hairline, 3);
        bar.Children.Add(hairline);

        // Left: what plays, and where.
        _remoteCover = new Image { Stretch = Stretch.UniformToFill };
        Art.SetPixels(_remoteCover, 56);
        var cover = new Border
        {
            Width = 56,
            Height = 56,
            CornerRadius = new CornerRadius(8),
            Background = CloudBrush("SubtleFillColorSecondaryBrush"),
            Child = _remoteCover,
        };
        _remoteTitle = new TextBlock
        {
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        _remoteWhere = new TextBlock
        {
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = CloudBrush("AccentTextFillColorPrimaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        var where = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        where.Children.Add(new FontIcon { Glyph = "", FontSize = 12, Foreground = CloudBrush("AccentTextFillColorPrimaryBrush") });
        where.Children.Add(_remoteWhere);
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        words.Children.Add(_remoteTitle);
        words.Children.Add(where);
        var left = new Grid { ColumnSpacing = 12, VerticalAlignment = VerticalAlignment.Center };
        left.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        left.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(words, 1);
        left.Children.Add(cover);
        left.Children.Add(words);
        bar.Children.Add(left);

        // Centre: the transport, sent to that device.
        _remotePlayGlyph = new FontIcon { Glyph = "", FontSize = 20 };
        _remotePlay = BarButton(_remotePlayGlyph, "Play", 44);
        _remotePlay.Click += (_, _) =>
        {
            if (ShownRemote() is { } remote)
            {
                _ = Command(remote.Id, remote.Playing ? "pause" : "play");
            }
        };
        var previous = BarButton(new FontIcon { Glyph = "", FontSize = 16 }, "Previous", 36);
        previous.Click += (_, _) => { if (_remoteId is { } id) _ = Command(id, "previous"); };
        var next = BarButton(new FontIcon { Glyph = "", FontSize = 16 }, "Next", 36);
        next.Click += (_, _) => { if (_remoteId is { } id) _ = Command(id, "next"); };
        var transport = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        transport.Children.Add(previous);
        transport.Children.Add(_remotePlay);
        transport.Children.Add(next);
        Grid.SetColumn(transport, 1);
        bar.Children.Add(transport);

        // Right: bring it here, or pick another device.
        var playHere = new Button { Content = "Play here", VerticalAlignment = VerticalAlignment.Center };
        playHere.Click += async (_, _) =>
        {
            if (_remoteId is not { } id)
            {
                return;
            }

            playHere.IsEnabled = false;
            try
            {
                if (await CloudHost.PlayHereAsync(id) is { } problem)
                {
                    Note(problem);
                }
            }
            finally
            {
                playHere.IsEnabled = true;
            }
        };
        var devices = BarButton(new FontIcon { Glyph = "", FontSize = 16 }, "Devices", 36);
        devices.Flyout = DevicesFlyout();
        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        right.Children.Add(playHere);
        right.Children.Add(devices);
        Grid.SetColumn(right, 2);
        bar.Children.Add(right);

        var host = (Grid)PlayerBar.Parent;
        Grid.SetRow(bar, Grid.GetRow(PlayerBar));
        host.Children.Add(bar);
        return bar;
    }

    private Flyout DevicesFlyout()
    {
        var flyout = new Flyout { Placement = FlyoutPlacementMode.TopEdgeAlignedRight };
        flyout.Opening += (_, _) =>
        {
            _openDevices = flyout;
            flyout.Content = DevicesPanel();
        };
        flyout.Closed += (_, _) =>
        {
            if (_openDevices == flyout)
            {
                _openDevices = null;
            }
        };
        return flyout;
    }

    // What the devices list shows, so a presence that changes nothing visible doesn't redraw it.
    private static string DevicesKey() => string.Join("|", CloudHost.Devices.Where(d => d.Online).Select(d =>
    {
        var remote = CloudHost.Playing.FirstOrDefault(r => r.Id == d.Id);
        return $"{d.Id}:{d.Name}:{remote?.Item.Title}:{remote?.Playing}";
    }));

    private UIElement DevicesPanel()
    {
        _devicesDrawn = DevicesKey();
        var panel = new StackPanel { Width = 340, Spacing = 4 };
        panel.Children.Add(new TextBlock
        {
            Text = "Devices",
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            Margin = new Thickness(0, 0, 0, 8),
        });
        var online = CloudHost.Devices.Where(d => d.Online).ToArray();
        if (online.Length == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "No other device is on now. Your devices show here while Koda is open on them.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = CloudBrush("TextFillColorSecondaryBrush"),
            });
        }

        foreach (var device in online)
        {
            panel.Children.Add(DeviceEntry(device));
        }

        var settings = new HyperlinkButton { Content = "Koda Cloud settings", Margin = new Thickness(-12, 8, 0, 0) };
        settings.Click += (_, _) =>
        {
            _openDevices?.Hide();
            NavigateTo(typeof(CloudPage), null);
        };
        panel.Children.Add(settings);
        return panel;
    }

    private UIElement DeviceEntry(CloudHost.Device device)
    {
        var remote = CloudHost.Playing.FirstOrDefault(r => r.Id == device.Id);
        var entry = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 6, 0, 6) };
        entry.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        entry.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        words.Children.Add(new TextBlock { Text = device.Name, TextTrimming = TextTrimming.CharacterEllipsis });
        words.Children.Add(new TextBlock
        {
            Text = remote is null ? "Not playing" : (remote.Playing ? "Playing " : "Paused · ") + remote.Item.Title,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = CloudBrush("TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        entry.Children.Add(words);

        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        if (remote is not null)
        {
            var previous = BarButton(new FontIcon { Glyph = "", FontSize = 14 }, "Previous on " + device.Name, 32);
            previous.Click += (_, _) => _ = Command(device.Id, "previous");
            var play = BarButton(new FontIcon { Glyph = remote.Playing ? "" : "", FontSize = 14 },
                (remote.Playing ? "Pause on " : "Play on ") + device.Name, 32);
            play.Click += (_, _) => _ = Command(device.Id, remote.Playing ? "pause" : "play");
            var next = BarButton(new FontIcon { Glyph = "", FontSize = 14 }, "Next on " + device.Name, 32);
            next.Click += (_, _) => _ = Command(device.Id, "next");
            var here = new Button { Content = "Play here", Margin = new Thickness(6, 0, 0, 0) };
            here.Click += async (_, _) =>
            {
                here.IsEnabled = false;
                try
                {
                    if (await CloudHost.PlayHereAsync(device.Id) is { } problem)
                    {
                        Note(problem);
                    }
                    else
                    {
                        _openDevices?.Hide();
                    }
                }
                finally
                {
                    here.IsEnabled = true;
                }
            };
            controls.Children.Add(previous);
            controls.Children.Add(play);
            controls.Children.Add(next);
            controls.Children.Add(here);
        }

        Grid.SetColumn(controls, 1);
        entry.Children.Add(controls);
        return entry;
    }

    private async Task Command(string id, string action)
    {
        if (await CloudHost.ControlDeviceAsync(id, action) is { } problem)
        {
            Note(problem);
        }
    }

    private static Button BarButton(FontIcon icon, string name, double size)
    {
        var button = new Button
        {
            Content = icon,
            Width = size,
            Height = size,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
        };
        ToolTipService.SetToolTip(button, name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name);
        return button;
    }

    private static Brush CloudBrush(string key) => (Brush)Application.Current.Resources[key];
}
