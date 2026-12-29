using Koda.Core.Cloud;
using Koda.Friends;
using Koda.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace Koda.Pages;

/// <summary>The listener's own card: what friends see of them, the name others find them by, and who sees what plays here.</summary>
public sealed partial class MyCardPage : Page
{
    private Action? _update;
    private readonly DispatcherTimer _rest = new() { Interval = TimeSpan.FromSeconds(1.2) };
    private TextBox? _name, _bio;
    /// <summary>What the boxes held when they last agreed with the account.</summary>
    private (string Name, string Bio) _kept;
    private InfoBar? _problem;

    public MyCardPage()
    {
        InitializeComponent();
        _rest.Tick += (_, _) => { _rest.Stop(); _ = SaveAsync(); };
        Loaded += (_, _) => { CloudHost.FriendsChanged += Draw; Draw(); };
        Unloaded += (_, _) => { CloudHost.FriendsChanged -= Draw; _rest.Stop(); _ = SaveAsync(); };
    }

    private static Visibility Any(bool any) => any ? Visibility.Visible : Visibility.Collapsed;

    private void Draw()
    {
        if (FriendsUi.Access != FriendsAccess.Open)
        {
            if (_update is null) { Body.Children.Clear(); Body.Children.Add(Kit.Title("Friends are closed for now")); }
            return;
        }

        if (_update is null)
        {
            Body.Children.Clear();
            _update = Build();
        }

        _update();
    }

    private Action Build()
    {
        List<Action<FriendsState>> updates = [];
        var heading = Kit.Text("Your card", "TitleTextBlockStyle");
        AutomationProperties.SetHeadingLevel(heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1);
        Body.Children.Add(heading);
        BuildCard(updates);
        BuildUsername(updates);
        BuildPrivacy(updates);
        return () => { var state = FriendsUi.State; foreach (var update in updates) update(state); };
    }

    // MARK: The card

    private void BuildCard(List<Action<FriendsState>> updates)
    {
        var state = FriendsUi.State;
        // Before there is a card, the profile's name is a good first word.
        _kept = (state.Me.Name, state.Me.Bio);
        _name = Kit.Box("Name", "What friends call you", FriendsText.NameBytes, state.Me.Name.Length > 0 ? state.Me.Name : Profiles.Roster.Active.DisplayName);
        _bio = Kit.Box("About you", "A few words about you", FriendsText.BioBytes, state.Me.Bio, lines: true);
        _name.TextChanged += (_, _) => { _rest.Stop(); _rest.Start(); };
        _bio.TextChanged += (_, _) => { _rest.Stop(); _rest.Start(); };
        _problem = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = true };

        var face = new PersonPicture { Width = 96, Height = 96 };
        var picture = Kit.Pressable(face, "Change your picture", () => { }, 4);
        picture.HorizontalAlignment = HorizontalAlignment.Left;
        ToolTipService.SetToolTip(picture, "Change your picture, or drop one here");
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            menu.Items.Add(Helpers.SongMenu.Item("Choose a picture…", "\uE8B9", () => _ = PickAsync()));
            if (FriendsUi.State.Me.Picture is not null) menu.Items.Add(Helpers.SongMenu.Item("Remove picture", "\uE74D", () => Set("picture", null)));
        };
        picture.Flyout = menu;
        picture.AllowDrop = true;
        picture.DragOver += (_, args) => { if (args.DataView.Contains(StandardDataFormats.StorageItems)) args.AcceptedOperation = DataPackageOperation.Copy; };
        picture.Drop += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try { if ((await args.DataView.GetStorageItemsAsync()).OfType<StorageFile>().FirstOrDefault() is { } file) await UseAsync(file); }
            catch (Exception) { }
            finally { deferral.Complete(); }
        };

        var favourite = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var choose = Kit.Button("Choose a song…", null, async () => { if (await FriendDialogs.PickSongAsync("Your favourite song") is { } item) Set("favourite", item.Write()); });
        var clear = Kit.Button("Remove", null, () => Set("favourite", null));
        Body.Children.Add(Kit.Card(Kit.Stack(16,
            Kit.Columns(20, (null, picture), (1, Kit.Stack(12, _name, _bio))), _problem,
            Kit.Divider(), Kit.Strong("Favourite song"), favourite, Kit.Row(8, choose, clear),
            Kit.Caption("Your friends see this, and anyone you ask to be one. The server can't read it.")), 20));
        string? shown = null;
        updates.Add(now =>
        {
            Face.Me(now).Show(face);
            // Changed on another device: what isn't being changed here follows.
            if (_name.Text == _kept.Name && now.Me.Name != _kept.Name) _name.Text = now.Me.Name;
            if (_bio.Text == _kept.Bio && now.Me.Bio != _kept.Bio) _bio.Text = now.Me.Bio;
            _kept = (now.Me.Name, now.Me.Bio);
            var id = now.Me.Favourite?.Id ?? "";
            favourite.Visibility = clear.Visibility = Any(id.Length > 0);
            if (id == shown) return;
            shown = id;
            favourite.Content = now.Me.Favourite is { } item ? Items.Row(item) : null;
        });
    }

    private async Task SaveAsync()
    {
        if (_name is null || _bio is null || CloudHost.Friends is not { IsReady: true } friends) return;
        var (name, bio) = (_name.Text.Trim(), _bio.Text.Trim());
        // A card without a name shows nobody who asks.
        if (name.Length == 0 || (name == friends.State.Me.Name && bio == friends.State.Me.Bio)) return;
        var outcome = await friends.PerformAsync("set_profile", new() { ["name"] = name, ["bio"] = bio });
        Say(outcome.Problem);
    }

    private void Say(string? problem)
    {
        if (_problem is null) return;
        _problem.Message = problem ?? "";
        _problem.IsOpen = problem is not null;
    }

    private static void Set(string key, System.Text.Json.Nodes.JsonNode? value) => CloudHost.Friends?.Send("set_profile", new() { [key] = value });

    private async Task PickAsync()
    {
        if (App.Shell is not { } shell) return;
        var picker = new Windows.Storage.Pickers.FileOpenPicker { ViewMode = Windows.Storage.Pickers.PickerViewMode.Thumbnail, SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.PicturesLibrary };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(shell));
        foreach (var type in new[] { ".jpg", ".jpeg", ".png", ".webp", ".heic", ".bmp", ".gif" }) picker.FileTypeFilter.Add(type);
        if (await picker.PickSingleFileAsync() is { } file) await UseAsync(file);
    }

    private async Task UseAsync(StorageFile file)
    {
        Say(null);
        if (await FriendPicture.ReadAsync(file) is { } picture) Set("picture", picture);
        else Say("That picture couldn't be used. Try another one.");
    }

    // MARK: Username

    private void BuildUsername(List<Action<FriendsState>> updates)
    {
        var work = new Work();
        var box = work.Hold(new TextBox { PlaceholderText = "yourname", Width = 240 });
        AutomationProperties.SetName(box, "Username");
        var hint = Kit.Caption("");
        const string about = "Friends can find you by it, on the same Koda Cloud server. Without one, they need your link or code.";
        hint.Text = about;
        var isEditing = false;
        var isGood = false;
        var take = Kit.Button("Take it", null, async () =>
        {
            var name = FriendsText.Username(box.Text);
            if (!isGood || name.Length == 0) return;
            if (await work.RunAsync(friends => friends.PerformAsync("set_username", new() { ["username"] = name })) is { IsRefused: false }) { isEditing = false; _update?.Invoke(); }
        }, accent: true);
        var keep = Kit.Button("Cancel", null, () => { isEditing = false; _update?.Invoke(); });
        var typing = Kit.Row(8, Kit.Text("@", brush: "TextFillColorSecondaryBrush"), box, take, keep, work.Ring);
        var name = Kit.Text("");
        name.IsTextSelectionEnabled = true;
        var change = work.Hold(Kit.Button("Change…", null, () => { isEditing = true; box.Text = FriendsUi.State.Me.Username ?? ""; _update?.Invoke(); box.Focus(FocusState.Programmatic); }));
        var giveUp = work.Hold(Kit.Button("Give it up…", null, async () =>
        {
            if (await Helpers.Dialogs.ConfirmAsync($"Give up @{FriendsUi.State.Me.Username}?", "Nobody can find you by it any more, and after 30 days someone else can take it. Your friends stay.", "Give it up"))
                await work.RunAsync(friends => friends.PerformAsync("clear_username"));
        }));
        var has = Kit.Columns(12, (1, name), (null, change), (null, giveUp));
        CancellationTokenSource checking = new();
        async void Check()
        {
            checking.Cancel();
            var token = (checking = new()).Token;
            isGood = take.IsEnabled = false;
            var typed = FriendsText.Username(box.Text);
            if (typed.Length == 0 || typed == FriendsUi.State.Me.Username) { hint.Text = about; return; }
            try { await Task.Delay(300, token); } catch (OperationCanceledException) { return; }
            if (CloudHost.Friends is not { } friends) return;
            var answer = await friends.AskAsync("check_username", new() { ["username"] = typed });
            if (token.IsCancellationRequested || answer is null) return;
            isGood = take.IsEnabled = answer.Bool("ok");
            hint.Text = answer.Text("problem") switch
            {
                "short" => "At least 3 characters.", "long" => "At most 20 characters.", "letters" => "Only the letters a to z, numbers and _.", "start" => "It starts with a letter.", _ => about,
            };
        }

        box.TextChanged += (_, _) => Check();
        box.KeyDown += (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter && take.IsEnabled) { args.Handled = true; new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(take).Invoke(); } };
        take.IsEnabled = false;
        Body.Children.Add(Kit.Card(Kit.Stack(10, Kit.Strong("Username"), has, typing, work.Problem, hint), 20));
        updates.Add(state =>
        {
            var current = state.Me.Username;
            var edits = isEditing || current is null;
            has.Visibility = Any(!edits);
            typing.Visibility = Any(edits);
            keep.Visibility = Any(current is not null);
            name.Text = "@" + current;
        });
    }

    // MARK: Who sees what plays here

    private void BuildPrivacy(List<Action<FriendsState>> updates)
    {
        var isDrawing = false;
        var hides = Kit.Switch("Hide from everyone", false, on => { if (!isDrawing) CloudHost.Friends?.Send("set_hidden", new() { ["hidden"] = on }); });
        var hidesText = Kit.Caption("");
        var paused = new InfoBar { Severity = InfoBarSeverity.Informational, IsClosable = false, Message = "Koda isn't keeping your listening history, so nobody sees what you play for now. You can turn it on in Settings." };
        var rows = new StackPanel { Spacing = 4 };
        var nobody = Kit.Caption("Your friends show up here, each turned off to start with.");
        var one = new Keyed<Friend>(rows, f => f.Id, friend =>
        {
            var face = new PersonPicture { Width = 32, Height = 32 };
            var name = Kit.Text("", lines: 1);
            var sets = false;
            var shows = Kit.Switch("", false, on => { if (!sets) CloudHost.Friends?.Send("set_sharing", new() { ["account_id"] = friend.Id, ["share"] = on }); });
            return (Kit.Columns(12, (null, face), (1, name), (null, shows)), now =>
            {
                Face.Of(now).Show(face);
                name.Text = now.Name;
                AutomationProperties.SetName(shows, $"Show {now.Name} what I play");
                sets = true;
                shows.IsOn = now.IsSharing;
                sets = false;
                shows.IsEnabled = !now.IsForked;
            });
        });
        Body.Children.Add(Kit.Card(Kit.Stack(12, Kit.Strong("Who sees what you play"), paused,
            Kit.Columns(12, (1, Kit.Stack(1, Kit.Text("Hide from everyone"), hidesText)), (null, hides)), Kit.Divider(), rows, nobody,
            Kit.Caption("They see the song or video, how far you are, and the last few you played. It's locked before it leaves this PC, so the server can't read it. Turning someone off clears what they had.")), 20));

        var blockedRows = new StackPanel { Spacing = 4 };
        var blocked = Kit.Card(Kit.Stack(10, Kit.Strong("Blocked"), blockedRows, Kit.Caption("They can't ask to be friends, and aren't told.")), 20);
        Body.Children.Add(blocked);
        var people = new Keyed<BlockedPerson>(blockedRows, p => p.Id, person =>
        {
            Button free = null!;
            free = Kit.Button("Unblock", null, () => { free.IsEnabled = false; CloudHost.Friends?.Send("unblock", new() { ["account_id"] = person.Id }); });
            return (Kit.TextRow(null, person.Name.Length == 0 ? "Someone" : person.Name, null, free), _ => { });
        });
        updates.Add(state =>
        {
            isDrawing = true;
            hides.IsOn = state.Me.IsHidden;
            isDrawing = false;
            hidesText.Text = state.Me.IsHidden ? "Nobody sees what you play. The switches below are kept for when you stop hiding." : "One switch over all the ones below.";
            paused.IsOpen = !App.Settings.SavesListeningHistory;
            paused.Visibility = Any(paused.IsOpen);
            one.Show(state.Friends);
            nobody.Visibility = Any(state.Friends.Count == 0);
            people.Show(state.Blocked);
            blocked.Visibility = Any(state.Blocked.Count > 0);
        });
    }
}
