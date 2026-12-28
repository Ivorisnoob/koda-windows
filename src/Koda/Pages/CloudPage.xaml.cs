using System.Globalization;
using System.Text.Json.Nodes;
using Koda.Core.Cloud;
using Koda.Helpers;
using Koda.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace Koda.Pages;

/// <summary>
/// Koda Cloud, as a page of Settings, laid out as Koda for Android's Koda Cloud screen: before an
/// account, what it is and the three ways in; with one, the devices on now, the plan, the
/// account's devices and the account itself. Each step that takes over (recovery words, joining,
/// adding a device, the digits to compare) replaces the cards until it's done.
///
/// Everything shown is read from <see cref="CloudHost"/>, which keeps the plan, the devices and
/// who is on now; the page redraws on its changes. Presence arrives every few seconds, so the
/// devices on now are updated in place rather than redrawn, which would close a menu or drop a
/// volume drag.
/// </summary>
public sealed partial class CloudPage : Page
{
    private CancellationTokenSource _leave = new();
    private CloudAccount? _cloud;
    private JsonObject? _info;
    private bool _broken;
    private bool _busy;
    private bool _inFlow;
    private bool _recovered;
    private string _server = CloudAccount.DefaultServer;
    private string? _drawn;
    private string? _shownError;
    private readonly Dictionary<string, OnNowRow> _onNow = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _dismissed = new(StringComparer.Ordinal);
    private string? _dismissalsPath;

    public CloudPage()
    {
        InitializeComponent();
        ErrorBar.Closed += (_, _) => ErrorBar.Message = "";
        NoticeBar.Closed += (_, _) => NoticeBar.Message = "";
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _leave = new();
        CloudHost.Changed += OnCloudChanged;
        try
        {
            _cloud = CloudHost.ActiveAccount;
        }
        catch (InvalidOperationException)
        {
            ShowError("Koda Cloud is changing profiles. Open this page again in a moment.");
            return;
        }

        LoadDismissals();
        _ = Run(LoadAsync);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        CloudHost.Changed -= OnCloudChanged;
        _leave.Cancel();
    }

    // CloudHost changes from the live connection's thread as well as this one.
    private void OnCloudChanged() => DispatcherQueue?.TryEnqueue(() =>
    {
        if (_leave.IsCancellationRequested)
        {
            return;
        }

        try
        {
            RenderHeader();
            if (_inFlow || _cloud is null)
            {
                return;
            }

            if (Signature() != _drawn)
            {
                RenderAccount();
            }
            else
            {
                UpdateOnNow();
            }
        }
        catch (InvalidOperationException)
        {
            // The profile is changing; the page is left as it is until it's opened again.
        }
    });

    private async Task LoadAsync(CancellationToken ct)
    {
        _broken = false;
        try
        {
            _info = await _cloud!.OpenAsync(ct);
        }
        catch (Exception e) when (CloudHost.IsBroken(e))
        {
            _info = null;
            _broken = true;
        }

        _inFlow = false;
        RenderAccount();
        if (_info is not null && !CloudHost.IsRemoved)
        {
            try
            {
                await CloudHost.RefreshAccountAsync(ct);
            }
            catch (HttpRequestException)
            {
                // Offline: the page shows what the last sync knew.
            }
        }
    }

    private async Task Run(Func<CancellationToken, Task> action)
    {
        if (_busy || _cloud is null || _leave.IsCancellationRequested)
        {
            return;
        }

        _busy = true;
        ErrorBar.IsOpen = false;
        RenderHeader();
        var ct = _leave.Token;
        try
        {
            await action(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception e) when (CloudHost.IsBroken(e))
        {
            _broken = true;
            _info = null;
            _inFlow = false;
            RenderAccount();
        }
        catch (Exception e)
        {
            ShowError(CloudHost.Error(e));
            if (_inFlow)
            {
                _inFlow = false;
                RenderAccount();
            }
        }
        finally
        {
            _busy = false;
            if (!ct.IsCancellationRequested)
            {
                RenderHeader();
            }
        }
    }

    private void OnSyncClick(object sender, RoutedEventArgs e) => _ = Run(async ct =>
    {
        await CloudHost.SyncNowAsync(ct);
        _info = await _cloud!.OpenAsync(ct);
    });

    // Header -------------------------------------------------------------------------------

    private void RenderHeader()
    {
        var syncing = CloudHost.IsSyncing;
        StatusText.Text = _broken ? "Can't be opened on this PC"
            : _info is null ? "Off"
            : CloudHost.IsRemoved ? "Removed from the account"
            : syncing ? "Syncing…"
            : CloudHost.LastSynced is { } at ? "Synced " + When(at)
            : "Not synced yet";
        BusyRing.IsActive = _busy || syncing;
        SyncButton.Visibility = _info is not null && !_broken && !_inFlow && !CloudHost.IsRemoved
            ? Visibility.Visible : Visibility.Collapsed;
        SyncButton.IsEnabled = !syncing && !_busy;
        // A failed automatic sync shows once; closing it keeps it closed until a different one.
        if (CloudHost.LastError is { } error && error != _shownError && !_busy && _info is not null && !CloudHost.IsRemoved)
        {
            _shownError = error;
            ShowError(error);
        }
    }

    private static string When(DateTimeOffset at)
    {
        var local = at.ToLocalTime();
        return local.Date == DateTime.Today
            ? local.ToString("t", CultureInfo.CurrentCulture)
            : local.ToString("g", CultureInfo.CurrentCulture);
    }

    private void ShowError(string message)
    {
        ErrorBar.Message = message;
        ErrorBar.IsOpen = true;
    }

    private void ShowNotice(string title, string message)
    {
        NoticeBar.Title = title;
        NoticeBar.Message = message;
        NoticeBar.IsOpen = true;
    }

    // What the cards depend on, so a change that only moves a song along doesn't redraw them.
    private string Signature()
    {
        var plan = CloudHost.Plan;
        var online = CloudHost.Devices.Where(d => d.Online).Select(d => d.Id).Order(StringComparer.Ordinal);
        var devices = Devices().Select(d => d.Id + "=" + d.Label);
        return string.Join("|", _info is null, _broken, _recovered, CloudHost.IsRemoved, CloudHost.BackgroundEnabled,
            plan is null ? "" : $"{plan.Name},{plan.SyncBytes},{plan.SyncLimit},{plan.Devices},{plan.DeviceLimit},{plan.RestoreDays},{plan.ReadOnly},{plan.LastSeen.Count}",
            string.Join(",", devices), string.Join(",", online));
    }

    private CloudDevice[] Devices()
    {
        var devices = CloudHost.AccountDevices is { Length: > 0 } known ? known : CloudDevice.Read(_info);
        return [.. devices.OrderByDescending(d => d.IsThisDevice)];
    }

    // The account ------------------------------------------------------------------------------

    private void RenderAccount()
    {
        _inFlow = false;
        _onNow.Clear();
        Body.Children.Clear();
        _drawn = Signature();
        RenderHeader();
        if (_broken)
        {
            Body.Children.Add(BrokenCard());
        }
        else if (_info is null)
        {
            Body.Children.Add(SignedOutCard());
        }
        else if (CloudHost.IsRemoved)
        {
            Body.Children.Add(RemovedBar());
        }
        else
        {
            if (_recovered)
            {
                var back = new InfoBar
                {
                    Title = "Your account is back",
                    Message = "If you lost any of the account's devices, remove them from the list so they can't read anything new.",
                    Severity = InfoBarSeverity.Success,
                    IsOpen = true,
                };
                back.Closed += (_, _) => _recovered = false;
                Body.Children.Add(back);
            }

            if (CloudHost.Plan is { ReadOnly: true } limited)
            {
                Body.Children.Add(new InfoBar
                {
                    Title = "This PC only receives changes",
                    Message = $"The account has more devices than its plan allows ({limited.DeviceLimit}), so what you change here stays here. Remove a device you no longer use and this PC syncs again.",
                    Severity = InfoBarSeverity.Warning,
                    IsClosable = false,
                    IsOpen = true,
                });
            }

            if (OnNowSection() is { } onNow)
            {
                Body.Children.Add(onNow);
            }

            Body.Children.Add(PlanSection());
            Body.Children.Add(DevicesSection());
            Body.Children.Add(AccountSection());
        }
    }

    private UIElement BrokenCard()
    {
        var setUp = new Button { Content = "Set up again", Style = Res<Style>("AccentButtonStyle") };
        setUp.Click += (_, _) => _ = Run(async ct =>
        {
            await CloudHost.LeaveAsync(ct);
            await LoadAsync(ct);
        });
        return Card(Stack(16,
            Title("Koda Cloud can't be opened on this PC"),
            Body2("The account's saved state on this PC is missing or damaged. Set it up again to join the account from another device or with your recovery words. Your library here stays as it is."),
            setUp));
    }

    private UIElement RemovedBar()
    {
        var leave = new Button { Content = "Leave on this PC" };
        leave.Click += (_, _) => _ = Run(async ct =>
        {
            await CloudHost.LeaveAsync(ct);
            await LoadAsync(ct);
        });
        return new InfoBar
        {
            Title = "Removed from the account",
            Message = "This PC was removed from your Koda Cloud account, or the account was deleted. Your library here stays as it is. Leave the account to set up Koda Cloud again.",
            Severity = InfoBarSeverity.Error,
            IsClosable = false,
            IsOpen = true,
            ActionButton = leave,
        };
    }

    private UIElement SignedOutCard()
    {
        var server = ServerBox();
        var create = new Button { Content = "Create an account", Style = Res<Style>("AccentButtonStyle") };
        create.Click += (_, _) => _ = Run(async ct =>
        {
            _server = server.Text.Trim();
            var words = await _cloud!.CreateAsync(_server, Environment.MachineName, ct);
            _info = await _cloud.OpenAsync(ct);
            ShowWords(words, replaced: false);
            _ = SyncAfterJoining();
        });
        var join = new Button { Content = "Join with a code" };
        join.Click += (_, _) =>
        {
            _server = server.Text.Trim();
            ShowJoin();
        };
        var recover = new Button { Content = "Recover with words" };
        recover.Click += (_, _) =>
        {
            _server = server.Text.Trim();
            _ = Run(ShowRecoverAsync);
        };

        var icon = new Border
        {
            Width = 56,
            Height = 56,
            CornerRadius = new CornerRadius(12),
            VerticalAlignment = VerticalAlignment.Top,
            Style = Themed.Ground("AccentFillColorDefaultBrush"),
            Child = new FontIcon { Glyph = "", FontSize = 26, Style = Themed.Icon("TextOnAccentFillColorPrimaryBrush") },
        };
        var heading = new Grid { ColumnSpacing = 16 };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var intro = Stack(4,
            Title("Your library, everywhere"),
            Body2("Keep your likes, playlists and history the same on every device you use Koda on, and listen together with friends. All of it is end-to-end encrypted."));
        Grid.SetColumn(intro, 1);
        heading.Children.Add(icon);
        heading.Children.Add(intro);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(create);
        buttons.Children.Add(join);
        buttons.Children.Add(recover);

        var card = Card(Stack(20,
            heading,
            Caption("Your likes, playlists and listening history are encrypted on your devices with keys only they hold. The server stores what it can't read, and never your YouTube account."),
            server,
            buttons));
        card.MaxWidth = 680;
        card.HorizontalAlignment = HorizontalAlignment.Left;
        return card;
    }

    private TextBox ServerBox() => new()
    {
        Header = "Server address",
        Text = _server,
        Description = "Koda's own server is filled in. Koda Cloud is open source, so you can type the address of any server, your own included.",
        IsSpellCheckEnabled = false,
        IsTextPredictionEnabled = false,
    };

    // After creating, joining or recovering, the library goes up and the live connection opens.
    private async Task SyncAfterJoining()
    {
        try
        {
            await CloudHost.SyncNowAsync(_leave.Token);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (!_leave.IsCancellationRequested)
            {
                ShowError(CloudHost.Error(e));
            }
        }
    }

    // On now ---------------------------------------------------------------------------------

    private sealed class OnNowRow
    {
        internal required string Name;
        internal required TextBlock Song;
        internal required FontIcon PlayGlyph;
        internal required Button PlayButton;
        internal required Button PlayHere;
        internal required Slider Volume;
        internal bool Setting;
        internal DateTimeOffset Touched;
    }

    private UIElement? OnNowSection()
    {
        var online = CloudHost.Devices.Where(d => d.Online).ToArray();
        if (online.Length == 0)
        {
            return null;
        }

        var rows = new StackPanel();
        for (var i = 0; i < online.Length; i++)
        {
            if (i > 0)
            {
                rows.Children.Add(Divider());
            }

            rows.Children.Add(OnNowRowFor(online[i]));
        }

        UpdateOnNow();
        return Section("On now", Card(rows, padding: 0),
            "Play here carries on with a device's queue on this PC, from where it is. The controls work on the device itself.");
    }

    private UIElement OnNowRowFor(CloudHost.Device device)
    {
        var platform = Devices().FirstOrDefault(d => d.Id == device.Id)?.Platform ?? "";
        var song = new TextBlock
        {
            Style = Themed.Text("CaptionTextBlockStyle", "TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var playGlyph = new FontIcon { Glyph = "", FontSize = 14 };
        var previous = IconButton("", "Previous on " + device.Name);
        var play = IconButton(playGlyph, "Play on " + device.Name);
        var next = IconButton("", "Next on " + device.Name);
        var volume = new Slider
        {
            Width = 110,
            Minimum = 0,
            Maximum = 100,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(volume, "Volume on " + device.Name);
        var playHere = new Button { Content = "Play here", VerticalAlignment = VerticalAlignment.Center };
        var row = new OnNowRow { Name = device.Name, Song = song, PlayGlyph = playGlyph, PlayButton = play, PlayHere = playHere, Volume = volume };
        _onNow[device.Id] = row;

        previous.Click += (_, _) => _ = Control(device.Id, "previous");
        next.Click += (_, _) => _ = Control(device.Id, "next");
        play.Click += (_, _) =>
        {
            var playing = CloudHost.Playing.FirstOrDefault(r => r.Id == device.Id)?.Playing == true;
            _ = Control(device.Id, playing ? "pause" : "play");
        };
        var volumeTimer = DispatcherQueue.CreateTimer();
        volumeTimer.Interval = TimeSpan.FromMilliseconds(300);
        volumeTimer.IsRepeating = false;
        volumeTimer.Tick += (_, _) => _ = Control(device.Id, "set_volume", (long)Math.Round(volume.Value));
        volume.ValueChanged += (_, _) =>
        {
            if (row.Setting)
            {
                return;
            }

            row.Touched = DateTimeOffset.UtcNow;
            volumeTimer.Stop();
            volumeTimer.Start();
        };
        playHere.Click += (_, _) => _ = Run(async _ =>
        {
            playHere.IsEnabled = false;
            playHere.Content = "Moving…";
            try
            {
                if (await CloudHost.PlayHereAsync(device.Id) is { } problem)
                {
                    ShowError(problem);
                }
                else
                {
                    App.Shell?.Note($"Playing here, from {device.Name}.");
                }
            }
            finally
            {
                playHere.Content = "Play here";
                playHere.IsEnabled = true;
            }
        });

        var grid = new Grid { Padding = new Thickness(16, 12, 16, 12), ColumnSpacing = 12, MinHeight = 64 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var glyph = new FontIcon { Glyph = PlatformGlyph(platform), FontSize = 20, VerticalAlignment = VerticalAlignment.Center };
        var text = Stack(2, new TextBlock { Text = device.Name, TextTrimming = TextTrimming.CharacterEllipsis }, song);
        text.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(text, 1);
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        controls.Children.Add(previous);
        controls.Children.Add(play);
        controls.Children.Add(next);
        controls.Children.Add(volume);
        controls.Children.Add(playHere);
        Grid.SetColumn(controls, 2);
        grid.Children.Add(glyph);
        grid.Children.Add(text);
        grid.Children.Add(controls);
        return grid;
    }

    private void UpdateOnNow()
    {
        var playing = CloudHost.Playing;
        foreach (var (id, row) in _onNow)
        {
            var remote = playing.FirstOrDefault(r => r.Id == id);
            row.Song.Text = remote is null ? "Not playing"
                : (remote.Playing ? "Playing " : "Paused · ") + remote.Item.Title
                    + (remote.Item.Artist.Length > 0 ? " · " + remote.Item.Artist : "");
            row.PlayGlyph.Glyph = remote?.Playing == true ? "" : "";
            var label = (remote?.Playing == true ? "Pause on " : "Play on ") + row.Name;
            ToolTipService.SetToolTip(row.PlayButton, label);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row.PlayButton, label);
            row.PlayHere.Visibility = remote is null ? Visibility.Collapsed : Visibility.Visible;
            row.Volume.Visibility = remote?.Volume is null ? Visibility.Collapsed : Visibility.Visible;
            // Leave the slider alone while it's being dragged, or just after.
            if (remote?.Volume is { } level && DateTimeOffset.UtcNow - row.Touched > TimeSpan.FromSeconds(2))
            {
                row.Setting = true;
                row.Volume.Value = Math.Clamp(level, 0, 100);
                row.Setting = false;
            }
        }
    }

    private async Task Control(string id, string action, long amount = 0)
    {
        if (await CloudHost.ControlDeviceAsync(id, action, amount) is { } problem && !_leave.IsCancellationRequested)
        {
            ShowError(problem);
        }
    }

    // Plan -------------------------------------------------------------------------------------

    private UIElement PlanSection()
    {
        if (CloudHost.Plan is not { } plan)
        {
            return Section("Plan", Card(Body2("Checking your plan…")));
        }

        var rows = new StackPanel();
        var storage = new StackPanel { Spacing = 6 };
        var storageLine = new Grid();
        storageLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        storageLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var used = new TextBlock
        {
            Text = plan.SyncLimit > 0
                ? $"{CloudPlan.Size(plan.SyncBytes)} of {CloudPlan.Size(plan.SyncLimit)}"
                : CloudPlan.Size(plan.SyncBytes),
            Style = Themed.Text(null, "TextFillColorSecondaryBrush"),
        };
        Grid.SetColumn(used, 1);
        storageLine.Children.Add(new TextBlock { Text = "Storage" });
        storageLine.Children.Add(used);
        storage.Children.Add(storageLine);
        if (plan.SyncLimit > 0)
        {
            var bar = new ProgressBar { Maximum = 1, Value = plan.StorageFraction, ShowError = plan.IsFull };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(bar, "Storage used");
            storage.Children.Add(bar);
        }

        rows.Children.Add(Padded(storage));
        if (plan.DeviceLimit > 0)
        {
            rows.Children.Add(Divider());
            rows.Children.Add(Row("Devices", null, Value($"{plan.Devices} of {plan.DeviceLimit}")));
        }

        if (plan.RestoreDays > 0)
        {
            rows.Children.Add(Divider());
            rows.Children.Add(Row("Restore history", null, Value(plan.RestoreDays == 1 ? "1 day" : $"{plan.RestoreDays} days")));
        }

        var footer = plan.IsFull
            ? "Storage is full, so new changes wait on this PC until there's room. The oldest restore history is let go first to make it."
            : "Storage holds your library encrypted, with the earlier copies kept for restore history.";
        return Section(plan.Name + " plan", Card(rows, padding: 0), footer);
    }

    // Devices ----------------------------------------------------------------------------------

    private UIElement DevicesSection()
    {
        var devices = Devices();
        var plan = CloudHost.Plan;
        var online = CloudHost.Devices.Where(d => d.Online).Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;
        var rows = new StackPanel();
        foreach (var device in devices)
        {
            if (rows.Children.Count > 0)
            {
                rows.Children.Add(Divider());
            }

            DateTimeOffset? seen = plan?.LastSeen.TryGetValue(device.Id, out var at) == true ? at : null;
            var when = device.IsThisDevice ? "This PC"
                : online.Contains(device.Id) ? "On now"
                : seen is { } last ? "Last seen " + When(last)
                : "Not seen yet";
            var sub = device.Added is { } added
                ? $"{device.App} · added {added.ToLocalTime().ToString("d", CultureInfo.CurrentCulture)} · {when}"
                : $"{device.App} · {when}";
            rows.Children.Add(DeviceRow(device, sub));

            var seenMs = seen?.ToUnixTimeMilliseconds() ?? 0;
            if (plan is not null && !online.Contains(device.Id) && device.IsStale(seen, now)
                && (!_dismissed.TryGetValue(device.Id, out var dismissedAt) || dismissedAt != seenMs))
            {
                rows.Children.Add(StalePrompt(device, seenMs));
            }
        }

        var add = new Button { Content = IconLabel("", "Add a device") };
        var room = plan?.HasRoomForDevice(devices.Length) ?? true;
        add.IsEnabled = room;
        add.Click += (_, _) => _ = Run(AddDeviceAsync);
        if (rows.Children.Count > 0)
        {
            rows.Children.Add(Divider());
        }

        rows.Children.Add(Row(room ? "Add a device" : "No room for another device",
            room ? "Show a code to scan on the device you're adding" : DeviceLimitText(plan!.DeviceLimit), add));
        return Section("Devices", Card(rows, padding: 0));
    }

    private static string DeviceLimitText(int limit) => limit == 1
        ? "Your plan allows 1 device. To add another, remove one you no longer use."
        : $"Your plan allows {limit} devices. To add another, remove one you no longer use.";

    private UIElement DeviceRow(CloudDevice device, string sub)
    {
        var more = IconButton("", "More for " + device.Label);
        var menu = new MenuFlyout();
        var rename = new MenuFlyoutItem { Text = "Rename…", Icon = new FontIcon { Glyph = "" } };
        rename.Click += (_, _) => _ = Run(ct => RenameAsync(device, ct));
        menu.Items.Add(rename);
        if (!device.IsThisDevice)
        {
            var remove = new MenuFlyoutItem { Text = "Remove…", Icon = new FontIcon { Glyph = "" } };
            remove.Click += (_, _) => _ = Run(ct => RemoveAsync(device, ct));
            menu.Items.Add(remove);
        }

        more.Flyout = menu;
        return Row(device.Label, sub, more, PlatformGlyph(device.Platform));
    }

    private UIElement StalePrompt(CloudDevice device, long seenMs)
    {
        var remove = new Button { Content = "Remove" };
        remove.Click += (_, _) => _ = Run(ct => RemoveAsync(device, ct));
        var later = new Button { Content = "Not now" };
        later.Click += (_, _) =>
        {
            _dismissed[device.Id] = seenMs;
            SaveDismissals();
            RenderAccount();
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(remove);
        buttons.Children.Add(later);
        return new InfoBar
        {
            Message = $"Your {device.Label} hasn't been seen in 90 days. Remove it?",
            Severity = InfoBarSeverity.Informational,
            IsClosable = false,
            IsOpen = true,
            Content = buttons,
            Margin = new Thickness(16, 0, 16, 12),
        };
    }

    private async Task RenameAsync(CloudDevice device, CancellationToken ct)
    {
        var input = new TextBox { Text = device.Label, MaxLength = 64, SelectionStart = 0, SelectionLength = device.Label.Length };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = device.IsThisDevice ? "Name this PC" : "Name this device",
            Content = input,
            PrimaryButtonText = "Rename",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await ShowDialog(dialog) != ContentDialogResult.Primary || input.Text.Trim() is not { Length: > 0 } name)
        {
            return;
        }

        await _cloud!.RenameAsync(device.Id, name, device.Platform, ct);
        await CloudHost.RefreshAccountAsync(ct);
    }

    private async Task RemoveAsync(CloudDevice device, CancellationToken ct)
    {
        if (!await Confirm($"Remove “{device.Label}”?",
                "It won't be able to read anything synced from now on, and it stops syncing. What it already has stays on it.",
                "Remove"))
        {
            return;
        }

        await _cloud!.RemoveAsync(device.Id, ct);
        await CloudHost.RefreshAccountAsync(ct);
        App.Shell?.Note($"Removed {device.Label}.");
    }

    // Account ----------------------------------------------------------------------------------

    private UIElement AccountSection()
    {
        var rows = new StackPanel();
        var auto = new ToggleSwitch { IsOn = CloudHost.BackgroundEnabled, OnContent = "", OffContent = "", MinWidth = 0 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(auto, "Sync automatically");
        auto.Toggled += (_, _) =>
        {
            if (auto.IsOn == CloudHost.BackgroundEnabled)
            {
                return;
            }

            if (_busy)
            {
                auto.IsOn = CloudHost.BackgroundEnabled;
                return;
            }

            _ = Run(ct => CloudHost.ToggleBackgroundAsync(auto.IsOn, ct));
        };
        rows.Children.Add(Row("Sync automatically",
            "Every few minutes and soon after a change, and keeps Play here, device controls and Send to Device working", auto));
        rows.Children.Add(Divider());

        var replace = new Button { Content = "Replace" };
        replace.Click += (_, _) => _ = Run(async ct =>
        {
            if (!await Confirm("Replace your recovery words?",
                    "You'll get 24 new words to write down. The words you have now stop working.", "Make new words"))
            {
                return;
            }

            ShowWords(await _cloud!.ReplaceRecoveryWordsAsync(ct), replaced: true);
        });
        rows.Children.Add(Row("Replace recovery words", "New words; the old ones stop working", replace));
        rows.Children.Add(Divider());

        var leave = new Button { Content = "Leave" };
        leave.Click += (_, _) => _ = Run(async ct =>
        {
            if (!await Confirm("Leave Koda Cloud on this PC?",
                    "This PC stops syncing and forgets the account's keys. Your library here stays, and your other devices carry on. To come back, add this PC again from another device.",
                    "Leave"))
            {
                return;
            }

            await CloudHost.LeaveAsync(ct);
            await LoadAsync(ct);
        });
        rows.Children.Add(Row("Leave on this PC", "The account and your other devices carry on", leave));
        rows.Children.Add(Divider());

        var delete = new Button { Content = "Delete" };
        delete.Click += (_, _) => _ = Run(async ct =>
        {
            if (!await Confirm("Delete your Koda Cloud account?",
                    "Everything the server holds for the account is deleted, and every device stops syncing. The library on each device stays as it is. This can't be undone.",
                    "Delete account"))
            {
                return;
            }

            await _cloud!.DeleteCloudAccountAsync(ct);
            await CloudHost.StopBackgroundAsync();
            await LoadAsync(ct);
        });
        rows.Children.Add(Row("Delete Koda Cloud account", "For every device. Libraries stay where they are", delete));

        return Section("Account", Card(rows, padding: 0),
            "Syncs liked songs, saved albums and playlists, followed artists, your playlists and the profile's name. Listening history goes too when it's on in Settings. Downloads stay on each device.");
    }

    // Recovery words ----------------------------------------------------------------------------

    private void ShowWords(string words, bool replaced)
    {
        _inFlow = true;
        RenderHeader();
        Body.Children.Clear();
        var list = words.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var grid = new Grid { ColumnSpacing = 24, RowSpacing = 10 };
        const int columns = 4;
        for (var c = 0; c < columns; c++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        for (var r = 0; r < (list.Length + columns - 1) / columns; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        var shown = new List<TextBlock>();
        for (var i = 0; i < list.Length; i++)
        {
            var number = new TextBlock
            {
                Text = (i + 1).ToString(CultureInfo.CurrentCulture),
                Width = 24,
                Style = Themed.Text(null, "TextFillColorTertiaryBrush"),
            };
            var word = new TextBlock { Text = "••••••", FontFamily = new FontFamily("Cascadia Mono, Consolas") };
            shown.Add(word);
            var cell = new StackPanel { Orientation = Orientation.Horizontal };
            cell.Children.Add(number);
            cell.Children.Add(word);
            Grid.SetRow(cell, i / columns);
            Grid.SetColumn(cell, i % columns);
            grid.Children.Add(cell);
        }

        // Covered until asked for, so they never sit on screen while nobody's writing them down.
        var wordsBox = new Border
        {
            Padding = new Thickness(20),
            CornerRadius = new CornerRadius(8),
            Style = Themed.Ground("SubtleFillColorSecondaryBrush"),
            Child = grid,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(wordsBox, "Recovery words, hidden");

        var reveal = new Button { Content = "Show the words" };
        var done = new Button { Content = "I've written them down", Style = Res<Style>("AccentButtonStyle"), IsEnabled = false };
        var revealed = false;
        reveal.Click += (_, _) =>
        {
            revealed = !revealed;
            for (var i = 0; i < shown.Count; i++)
            {
                shown[i].Text = revealed ? list[i] : "••••••";
            }

            reveal.Content = revealed ? "Hide the words" : "Show the words";
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(wordsBox, revealed ? "Recovery words" : "Recovery words, hidden");
            done.IsEnabled = true;
        };
        done.Click += (_, _) =>
        {
            Array.Clear(list);
            RenderAccount();
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(reveal);
        buttons.Children.Add(done);

        Body.Children.Add(Card(Stack(16,
            Title(replaced ? "Your new recovery words" : "Your recovery words"),
            Body2("If you lose every device, these 24 words bring the account back. Write them down and keep them somewhere safe. They are shown only now, and anyone with them can open your account."),
            wordsBox,
            buttons)));
    }

    private Task ShowRecoverAsync(CancellationToken ct)
    {
        _inFlow = true;
        RenderHeader();
        Body.Children.Clear();
        CloudWordList? list = null;
        try
        {
            list = new CloudWordList(_cloud!.RecoveryWordList());
        }
        catch (CloudException)
        {
            // Without the list each word is taken as typed, and the server checks them.
        }

        const int count = 24;
        const int columns = 4;
        var boxes = new TextBox[count];
        var matched = new string?[count];
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        for (var c = 0; c < columns; c++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        for (var r = 0; r < count / columns; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        var go = new Button { Content = "Recover", Style = Res<Style>("AccentButtonStyle"), IsEnabled = false };
        var filling = false;
        // A box being typed in keeps its style, so the colour for a right word is read off this.
        var success = new Border { Style = Themed.Ground("SystemFillColorSuccessBrush"), Visibility = Visibility.Collapsed };
        grid.Children.Add(success);

        void Check(int i)
        {
            var typed = boxes[i].Text.Trim().ToLowerInvariant();
            matched[i] = typed.Length == 0 ? null : list is null ? typed : list.Match(typed);
            if (matched[i] is { } word)
            {
                boxes[i].BorderBrush = success.Background;
                boxes[i].Description = word == typed ? "✓" : "✓ " + word;
            }
            else
            {
                boxes[i].ClearValue(Microsoft.UI.Xaml.Controls.Control.BorderBrushProperty);
                boxes[i].Description = null;
            }

            go.IsEnabled = matched.All(m => m is not null);
        }

        for (var i = 0; i < count; i++)
        {
            var index = i;
            var box = new TextBox
            {
                Header = $"Word {i + 1}",
                IsSpellCheckEnabled = false,
                IsTextPredictionEnabled = false,
                MaxLength = 1000,
            };
            box.TextChanged += (_, _) =>
            {
                if (filling)
                {
                    return;
                }

                // A paste of all the words (or several) fills the boxes from here on.
                var parts = CloudWordList.Split(box.Text);
                if (parts.Length > 1)
                {
                    filling = true;
                    for (var k = 0; k < parts.Length && index + k < count; k++)
                    {
                        boxes[index + k].Text = parts[k];
                        Check(index + k);
                    }

                    filling = false;
                    var next = Math.Min(index + parts.Length, count - 1);
                    boxes[next].Focus(FocusState.Programmatic);
                    return;
                }

                Check(index);
            };
            boxes[i] = box;
            Grid.SetRow(box, i / columns);
            Grid.SetColumn(box, i % columns);
            grid.Children.Add(box);
        }

        go.Click += (_, _) => _ = Run(async token =>
        {
            go.IsEnabled = false;
            StatusText.Text = "Opening your account…";
            try
            {
                await _cloud!.RecoverAsync(_server, string.Join(" ", matched), Environment.MachineName, token);
            }
            catch (Exception e) when (e is CloudException or HttpRequestException)
            {
                // The words stay in their boxes, so a slip (or the network) costs one fix, not 24 words.
                go.IsEnabled = matched.All(m => m is not null);
                ShowError(CloudHost.Error(e));
                return;
            }

            foreach (var box in boxes)
            {
                box.Text = "";
            }

            Array.Clear(matched);
            _recovered = true;
            await LoadAsync(token);
            _ = SyncAfterJoining();
        });
        var back = new Button { Content = "Cancel" };
        back.Click += (_, _) => RenderAccount();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(go);
        buttons.Children.Add(back);

        Body.Children.Add(Card(Stack(16,
            Title("Recover with words"),
            Body2("Type the 24 words in order. Each turns green once it's a word on the list; four letters are usually enough. You can also paste all of them."),
            grid,
            buttons)));
        boxes[0].Focus(FocusState.Programmatic);
        return Task.CompletedTask;
    }

    // Pairing ----------------------------------------------------------------------------------

    private void ShowJoin()
    {
        _inFlow = true;
        RenderHeader();
        Body.Children.Clear();
        var server = ServerBox();
        var code = new TextBox
        {
            Header = "Code",
            PlaceholderText = "The letters, or the pairing link",
            MaxLength = 1024,
            IsSpellCheckEnabled = false,
            IsTextPredictionEnabled = false,
        };
        var preview = new Image { Width = 280, Height = 190, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
        var scanHint = Caption("");
        scanHint.Visibility = Visibility.Collapsed;
        var scanning = new CancellationTokenSource();
        var scan = new Button { Content = IconLabel("", "Scan the code") };
        scan.Click += async (_, _) =>
        {
            scan.IsEnabled = false;
            preview.Visibility = Visibility.Visible;
            scanHint.Visibility = Visibility.Visible;
            scanHint.Text = "Point the camera at the code on your other device.";
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(_leave.Token, scanning.Token);
                if (await CloudQr.ScanAsync(preview, linked.Token) is { } link)
                {
                    code.Text = link;
                    scanHint.Text = "Got it. Choose Join to carry on.";
                }
                else
                {
                    scanHint.Text = "No code found. Try again, or type it.";
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e) when (e is UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            {
                scanHint.Text = "The camera isn't available. You can still type the code or paste the link.";
            }
            finally
            {
                preview.Visibility = Visibility.Collapsed;
                scan.IsEnabled = true;
            }
        };

        var join = new Button { Content = "Join", Style = Res<Style>("AccentButtonStyle") };
        join.Click += (_, _) =>
        {
            var value = code.Text.Trim();
            if (value.Length == 0)
            {
                return;
            }

            scanning.Cancel();
            _server = server.Text.Trim();
            _ = Run(async ct =>
            {
                using var pairing = CancellationTokenSource.CreateLinkedTokenSource(ct);
                ShowWaiting("Waiting for the other device", "Keep Koda Cloud open on the other device.", ct, pairing);
                try
                {
                    await _cloud!.JoinAsync(_server, value, CompareDigits, pairing.Token);
                }
                catch (OperationCanceledException) when (pairing.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    RenderAccount();
                    return;
                }

                await LoadAsync(ct);
                App.Shell?.Note("Joined. Your library is syncing.");
                _ = SyncAfterJoining();
            });
        };
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) =>
        {
            scanning.Cancel();
            RenderAccount();
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(join);
        buttons.Children.Add(scan);
        buttons.Children.Add(cancel);

        Body.Children.Add(Card(Stack(16,
            Title("Join with a code"),
            Body2("On a device already in your account, open Koda Cloud and choose Add a device. Scan the code it shows, or type its letters and the server it names."),
            server,
            code,
            preview,
            scanHint,
            buttons)));
    }

    private async Task AddDeviceAsync(CancellationToken ct)
    {
        using var pairing = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ShowWaiting("Opening a pairing…", "", pairing.Token, pairing);
        try
        {
            await AddDevice(pairing);
        }
        catch (OperationCanceledException) when (pairing.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            RenderAccount();
            return;
        }

        await CloudHost.RefreshAccountAsync(ct);
        RenderAccount();
        App.Shell?.Note("Added. It syncs from now on.");
    }

    private Task AddDevice(CancellationTokenSource pairing) =>
        _cloud!.AddDeviceAsync((code, link) =>
        {
            _inFlow = true;
            Body.Children.Clear();
            var qr = new Image { Width = 200, Height = 200, HorizontalAlignment = HorizontalAlignment.Left };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(qr, "Pairing code to scan");
            _ = CloudQr.SetCodeAsync(qr, link);
            var letters = new TextBlock
            {
                Text = code,
                Style = Res<Style>("SubtitleTextBlockStyle"),
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                IsTextSelectionEnabled = true,
            };
            var cancel = new Button { Content = "Cancel" };
            cancel.Click += (_, _) => pairing.Cancel();
            Body.Children.Add(Card(Stack(16,
                Title("Scan this with the other device"),
                Body2($"On the device you're adding, open Koda Cloud, choose Join with a code and scan this. Or type these letters there; the server is {ServerName()}."),
                qr,
                letters,
                cancel)));
        }, CompareDigits, pairing.Token);

    private string ServerName()
    {
        var origin = _info?["origin"] is JsonValue v && v.TryGetValue<string>(out var text) ? text : _server;
        return Uri.TryCreate(origin, UriKind.Absolute, out var uri) ? uri.Host : origin;
    }

    private void ShowWaiting(string title, string body, CancellationToken ct, CancellationTokenSource? cancellable = null)
    {
        _inFlow = true;
        RenderHeader();
        Body.Children.Clear();
        var ring = new ProgressRing { IsActive = true, Width = 24, Height = 24, HorizontalAlignment = HorizontalAlignment.Left };
        var content = Stack(16, Title(title));
        if (body.Length > 0)
        {
            content.Children.Add(Body2(body));
        }

        content.Children.Add(ring);
        if (cancellable is not null)
        {
            var cancel = new Button { Content = "Cancel" };
            cancel.Click += (_, _) => cancellable.Cancel();
            content.Children.Add(cancel);
        }

        Body.Children.Add(Card(content));
    }

    private async Task<bool> CompareDigits(string digits, CancellationToken ct)
    {
        _inFlow = true;
        Body.Children.Clear();
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var match = new Button { Content = "They match", Style = Res<Style>("AccentButtonStyle") };
        match.Click += (_, _) => decision.TrySetResult(true);
        var differ = new Button { Content = "They don't" };
        differ.Click += (_, _) => decision.TrySetResult(false);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(match);
        buttons.Children.Add(differ);
        var shown = digits.Length == 6 ? digits[..3] + " " + digits[3..] : digits;
        Body.Children.Add(Card(Stack(16,
            Title("Do the digits match?"),
            Body2("Both screens show six digits. If they're the same, the two devices are talking to each other and nobody else."),
            new TextBlock { Text = shown, Style = Res<Style>("TitleLargeTextBlockStyle"), FontFamily = new FontFamily("Cascadia Mono, Consolas") },
            buttons)));
        var same = await decision.Task.WaitAsync(ct);
        ShowWaiting(same ? "Handing over the keys…" : "Stopping the pairing…", "", ct);
        return same;
    }

    private async Task<bool> Confirm(string title, string body, string action)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = action,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        return await ShowDialog(dialog) == ContentDialogResult.Primary;
    }

    // Only one ContentDialog can be open: with another up (a song or video sent to this PC asking
    // whether to play), this one steps aside instead of failing the action with a wrong message.
    private static async Task<ContentDialogResult> ShowDialog(ContentDialog dialog)
    {
        try
        {
            return await dialog.OpenAsync();
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return ContentDialogResult.None;
        }
    }

    // Stale-device dismissals: "Not now" holds until the device is seen again.

    private void LoadDismissals()
    {
        _dismissed.Clear();
        _dismissalsPath = Path.Combine(Koda.Services.Profiles.ActiveFolder, "cloud-stale-dismissals.json");
        try
        {
            if (File.Exists(_dismissalsPath)
                && System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(_dismissalsPath)) is { } saved)
            {
                foreach (var (key, value) in saved)
                {
                    _dismissed[key] = value;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
        }
    }

    private void SaveDismissals()
    {
        if (_dismissalsPath is null)
        {
            return;
        }

        try
        {
            File.WriteAllText(_dismissalsPath, System.Text.Json.JsonSerializer.Serialize(_dismissed));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    // Building blocks, in Last.fm's and Settings' styles ------------------------------------------

    private static T Res<T>(string key) => (T)Application.Current.Resources[key];

    private static Border Card(UIElement child, double padding = 24) => new()
    {
        Style = Themed.Card(),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(padding),
        Child = child,
    };

    private static StackPanel Section(string title, UIElement card, string? footer = null)
    {
        var section = Stack(8, new TextBlock { Text = title, Style = Res<Style>("BodyStrongTextBlockStyle"), Margin = new Thickness(0, 4, 0, 0) }, card);
        if (footer is not null)
        {
            var note = Caption(footer);
            note.Margin = new Thickness(4, 0, 4, 0);
            section.Children.Add(note);
        }

        return section;
    }

    private static StackPanel Stack(double spacing, params UIElement[] children)
    {
        var stack = new StackPanel { Spacing = spacing };
        foreach (var child in children)
        {
            stack.Children.Add(child);
        }

        return stack;
    }

    private static TextBlock Title(string text) => new()
    {
        Text = text,
        Style = Res<Style>("SubtitleTextBlockStyle"),
        TextWrapping = TextWrapping.Wrap,
    };

    private static TextBlock Body2(string text) => new()
    {
        Text = text,
        Style = Res<Style>("BodyTextBlockStyle"),
        TextWrapping = TextWrapping.Wrap,
    };

    private static TextBlock Caption(string text) => new()
    {
        Text = text,
        Style = Themed.Text("CaptionTextBlockStyle", "TextFillColorSecondaryBrush"),
        TextWrapping = TextWrapping.Wrap,
    };

    private static TextBlock Value(string text) => new()
    {
        Text = text,
        Style = Themed.Text(null, "TextFillColorSecondaryBrush"),
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static Border Divider() => new()
    {
        Height = 1,
        Style = Themed.Ground("DividerStrokeColorDefaultBrush"),
        Margin = new Thickness(16, 0, 16, 0),
    };

    private static Border Padded(UIElement child) => new() { Padding = new Thickness(16, 12, 16, 12), Child = child };

    // A Settings row: title and a line under it on the left, the control on the right.
    private static Grid Row(string title, string? sub, UIElement? control, string? glyph = null)
    {
        var grid = new Grid { Padding = new Thickness(16, 12, 16, 12), ColumnSpacing = 16, MinHeight = 64 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (glyph is not null)
        {
            grid.Children.Add(new FontIcon { Glyph = glyph, FontSize = 20, VerticalAlignment = VerticalAlignment.Center });
        }

        var text = Stack(2, new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
        if (sub is not null)
        {
            text.Children.Add(Caption(sub));
        }

        text.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        if (control is FrameworkElement element)
        {
            element.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(element, 2);
            grid.Children.Add(element);
        }

        return grid;
    }

    private static Button IconButton(string glyph, string name) => IconButton(new FontIcon { Glyph = glyph, FontSize = 14 }, name);

    private static Button IconButton(FontIcon icon, string name)
    {
        var button = new Button
        {
            Content = icon,
            Width = 36,
            Height = 36,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, name);
        return button;
    }

    private static string PlatformGlyph(string platform) => platform switch
    {
        "ios" or "android" => "",
        "macos" => "",
        "windows" => "",
        _ => "",
    };

    private static StackPanel IconLabel(string glyph, string text)
    {
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        label.Children.Add(new FontIcon { Glyph = glyph, FontSize = 14 });
        label.Children.Add(new TextBlock { Text = text });
        return label;
    }
}
