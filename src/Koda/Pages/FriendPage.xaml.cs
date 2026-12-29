using Koda.Core.Cloud;
using Koda.Friends;
using Koda.Helpers;
using Koda.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;

namespace Koda.Pages;

/// <summary>A friend: their card, what they play and played, what the two keep together, and what they see of here.</summary>
public sealed partial class FriendPage : Page
{
    private string _id = "";
    private Action? _update;
    private bool _isGone;

    public FriendPage()
    {
        InitializeComponent();
        Loaded += (_, _) => { CloudHost.FriendsChanged += Draw; Draw(); };
        Unloaded += (_, _) => CloudHost.FriendsChanged -= Draw;
    }

    protected override void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args);
        if (args.Parameter is not string id || id == _id) return;
        _id = id;
        _update = null;
        Draw();
    }

    private Friend? Friend => FriendsUi.State.Find(_id);

    private void Draw()
    {
        if (Friend is null)
        {
            if (_isGone) return;
            _isGone = true;
            _update = null;
            Body.Children.Clear();
            Body.Children.Add(Kit.Title(FriendsUi.Access == FriendsAccess.Open ? "You aren't friends any more" : "Friends are closed for now"));
            Body.Children.Add(Kit.Text("You can add each other again any time.", brush: "TextFillColorSecondaryBrush"));
            var back = Kit.Button("Back to Friends", null, () => FriendsUi.Go(new("friends")));
            back.HorizontalAlignment = HorizontalAlignment.Left;
            Body.Children.Add(back);
            return;
        }

        _isGone = false;
        if (_update is null)
        {
            Body.Children.Clear();
            _update = Build();
        }

        _update();
    }

    private Action Build()
    {
        List<Action<Friend>> updates = [];
        var id = _id;

        // Their card
        var face = new PersonPicture { Width = 112, Height = 112 };
        var name = Kit.Text("", "TitleLargeTextBlockStyle");
        AutomationProperties.SetHeadingLevel(name, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1);
        var byline = Kit.Text("", brush: "TextFillColorSecondaryBrush");
        var bio = Kit.Text("");
        bio.IsTextSelectionEnabled = true;
        var listen = Kit.Button("Listen together", "\uE902", () => FriendsUi.StartRoom([id]), accent: true);
        var send = Kit.Button("Send a song", "\uE724", () => _ = FriendDialogs.SendAsync(null, [id]));
        var more = Kit.IconButton("\uE712", "More");
        var menu = new MenuFlyout();
        menu.Opening += (_, _) => FillMenu(menu);
        more.Flyout = menu;
        Body.Children.Add(Kit.Columns(24, (null, face), (1, Kit.Stack(4, name, byline, bio, new Border { Height = 4 }, Kit.Row(8, listen, send, more)))));
        updates.Add(friend =>
        {
            Face.Of(friend).Show(face);
            name.Text = friend.Name;
            byline.Text = string.Join(" · ", new[] { friend.Username is { Length: > 0 } at ? "@" + at : "", friend.Since is { } since ? $"Friends since {since.ToLocalTime():MMMM yyyy}" : "" }.Where(s => s.Length > 0));
            bio.Text = friend.Bio;
            bio.Visibility = Any(friend.Bio.Length > 0);
            listen.IsEnabled = send.IsEnabled = !friend.IsForked;
        });

        // Their account changed in a way it must not
        var warning = new InfoBar
        {
            Severity = InfoBarSeverity.Warning, IsClosable = false, Title = "Something changed",
            ActionButton = Kit.Button("Compare safety code", null, () => _ = FriendDialogs.SafetyCodeAsync(id)),
        };
        Body.Children.Add(warning);
        updates.Add(friend =>
        {
            warning.IsOpen = friend.IsForked;
            warning.Visibility = Any(friend.IsForked);
            warning.Message = $"{friend.Name}'s account changed in a way it shouldn't. Koda sends nothing there for now. Ask them about it another way, and compare your safety code. If it differs, remove each other and add each other again.";
        });

        // What is on
        var cover = new ContentControl();
        var what = Kit.Caption("");
        var title = Kit.Text("", "SubtitleTextBlockStyle", lines: 2);
        title.TextWrapping = TextWrapping.Wrap;
        var artist = Kit.Text("", brush: "TextFillColorSecondaryBrush", lines: 1);
        var bar = new ActivityBar();
        CloudItem? on = null;
        var play = Kit.Button("Play this too", "\uE768", () => { if (on is not null) FriendsUi.Play(on); }, accent: true);
        play.HorizontalAlignment = HorizontalAlignment.Left;
        var now = Kit.Card(Kit.Columns(20, (null, cover), (1, Kit.Stack(6, what, title, artist, bar, play))));
        now.ContextRequested += (_, args) => { if (on is null) return; args.Handled = true; Items.Menu(on).ShowAt(now); };
        Body.Children.Add(now);
        updates.Add(friend =>
        {
            var playing = friend.Activity?.Playing;
            now.Visibility = Any(playing is not null);
            bar.Now = playing;
            if (playing is null) { on = null; return; }
            if (on?.Id != playing.Item.Id) cover.Content = Items.Cover(playing.Item, 120, 8);
            on = playing.Item;
            what.Text = on.Kind == "video" ? "Watching now" : "Listening now";
            title.Text = on.Title;
            artist.Text = on.Artist;
        });

        // Favourite and what was on lately
        var favourite = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var favourites = Kit.Stack(8, Kit.Title("Favourite song"), favourite);
        string? liked = null;
        updates.Add(friend =>
        {
            favourites.Visibility = Any(friend.Favourite is not null);
            if (friend.Favourite is { } item && item.Id != liked) { liked = item.Id; favourite.Content = Items.Row(item, item.Artist.Length == 0 ? null : ""); }
        });

        var recentRows = new StackPanel { Spacing = 2 };
        var nothing = Kit.Caption("");
        var recent = Kit.Stack(8, Kit.Title("Played lately"), recentRows, nothing);
        string? played = null;
        updates.Add(friend =>
        {
            var items = friend.Activity?.Recent ?? [];
            var signature = string.Join('|', items.Select(i => $"{i.Item.Id}{i.Played?.ToUnixTimeSeconds() / 60}"));
            if (signature != played)
            {
                played = signature;
                recentRows.Children.Clear();
                foreach (var item in items) recentRows.Children.Add(Items.Row(item.Item, FriendsText.Ago(item.Played, DateTimeOffset.UtcNow)));
            }

            nothing.Visibility = Any(items.Count == 0);
            nothing.Text = friend.SharesWithMe ? $"{friend.FirstName} hasn't played anything lately. A song from you might change that." : $"{friend.FirstName} doesn't show you what they play.";
        });

        // Together
        var together = Kit.Stack(8, Kit.Title("Together"));
        var tiles = new StackPanel { Spacing = 8 };
        var kept = new Keyed<Together>(tiles, t => t.Key, Together.Make);
        var work = new Work();
        var blend = work.Hold(Kit.Pressable(Kit.TextRow(Kit.Tile("\uE8AB"), "Make a blend", "One mix of what you both play, new every week. Each gets the other's most played songs for it.", work.Ring), "Make a blend", () => _ = BlendAsync(work), 14, card: true));
        var playlist = Kit.Pressable(Kit.TextRow(Kit.Tile("\uE710"), "New shared playlist", "You both add to it."), "New shared playlist", () => _ = FriendDialogs.NewPlaylistAsync("", "", [], [id]), 14, card: true);
        var sentText = Kit.Caption("", 1);
        var sentTitle = Kit.Text("", lines: 1);
        var sent = Kit.Pressable(Kit.Columns(14, (null, Kit.Tile("\uE724")), (1, Kit.Stack(1, sentTitle, sentText)), (null, Kit.Icon("\uE76C", 12))), "What they sent you", () => FriendsUi.Go(new("received")), 14, card: true);
        foreach (var child in new UIElement[] { tiles, blend, work.Problem, playlist, sent }) together.Children.Add(child);
        updates.Add(friend =>
        {
            var state = FriendsUi.State;
            kept.Show(Together.Of(state, id));
            tiles.Visibility = Any(tiles.Children.Count > 0);
            var asked = state.BlendInvites.Any(b => b.From == id);
            blend.Visibility = Any(!asked && state.Blends.All(b => b.With != id));
            if (!work.IsBusy) blend.IsEnabled = !friend.IsForked;
            playlist.IsEnabled = !friend.IsForked;
            var gifts = state.Received.Where(item => item.From == id).ToArray();
            sent.Visibility = Any(gifts.Length > 0);
            if (gifts.Length == 0) return;
            sentTitle.Text = gifts.Length == 1 ? "Sent you 1 thing" : $"Sent you {gifts.Length} things";
            sentText.Text = $"Last: {gifts[0].Item.Title}";
        });

        // What they see of here
        var seesTitle = Kit.Title("");
        var showsText = Kit.Text("");
        var explains = Kit.Caption("");
        var isDrawing = false;
        var shows = Kit.Switch("Show what I play", false, on =>
        {
            if (!isDrawing) CloudHost.Friends?.Send("set_sharing", new() { ["account_id"] = id, ["share"] = on });
        });
        var codeText = Kit.Caption("");
        var shield = Kit.Icon("\uEA18", 18);
        var code = Kit.Pressable(Kit.Columns(14, (null, shield), (1, Kit.Stack(1, Kit.Text("Safety code"), codeText)), (null, Kit.Icon("\uE76C", 12))), "Safety code", () => _ = FriendDialogs.SafetyCodeAsync(id), 8);
        var sees = Kit.Stack(8, seesTitle, Kit.Card(Kit.Stack(12, Kit.Columns(12, (1, Kit.Stack(2, showsText, explains)), (null, shows)), Kit.Divider(), code)));
        updates.Add(friend =>
        {
            seesTitle.Text = $"What {friend.FirstName} sees";
            showsText.Text = $"Show {friend.FirstName} what I play";
            AutomationProperties.SetName(shows, showsText.Text);
            isDrawing = true;
            shows.IsOn = friend.IsSharing;
            isDrawing = false;
            shows.IsEnabled = !friend.IsForked;
            explains.Text = !App.Settings.SavesListeningHistory ? "Koda isn't keeping your listening history, so nobody sees what you play for now."
                : FriendsUi.State.Me.IsHidden ? "You're hiding from everyone for now. This is kept for when you stop."
                : friend.IsSharing ? $"{friend.FirstName} sees what you're playing, how far you are, and the last few songs."
                : $"{friend.FirstName} sees your name, picture and favourite song, and nothing you play.";
            codeText.Text = friend.IsVerified ? $"Compared. It's really {friend.FirstName}." : $"Compare it to be sure it's really {friend.FirstName}.";
            shield.Glyph = friend.IsVerified ? "\uE73E" : "\uEA18";
        });

        // Two columns where there is room, as the page is read: what they play beside what you share.
        var left = Kit.Stack(24, favourites, recent);
        var right = Kit.Stack(24, together, sees);
        var both = new Grid { ColumnSpacing = 32, RowSpacing = 24 };
        both.ColumnDefinitions.Add(new ColumnDefinition());
        both.ColumnDefinitions.Add(new ColumnDefinition());
        both.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        both.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        both.Children.Add(left);
        both.Children.Add(right);
        both.SizeChanged += (_, args) =>
        {
            var isWide = args.NewSize.Width >= 720;
            Grid.SetColumnSpan(left, isWide ? 1 : 2);
            Grid.SetColumnSpan(right, isWide ? 1 : 2);
            Grid.SetColumn(right, isWide ? 1 : 0);
            Grid.SetRow(right, isWide ? 0 : 1);
        };
        Body.Children.Add(both);
        return () => { if (Friend is { } friend) foreach (var update in updates) update(friend); };
    }

    private async Task BlendAsync(Work work)
    {
        var outcome = await work.RunAsync(friends => friends.PerformAsync("blend_start", new() { ["account_id"] = _id }));
        if (outcome is null or { IsRefused: true }) return;
        App.Shell?.Note(outcome.IsWaiting ? "Goes out when you're back online." : $"Asked {FriendsText.FirstName(Friend?.Name ?? "them")} to blend.");
    }

    private void FillMenu(MenuFlyout menu)
    {
        menu.Items.Clear();
        if (Friend is not { } friend) return;
        menu.Items.Add(SongMenu.Item("Safety code…", "\uEA18", () => _ = FriendDialogs.SafetyCodeAsync(friend.Id)));
        if (friend.Username is { Length: > 0 } username) menu.Items.Add(SongMenu.Item($"Copy @{username}", "\uE8C8", () =>
        {
            var data = new DataPackage();
            data.SetText("@" + username);
            Clipboard.SetContent(data);
        }));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(SongMenu.Item("Remove friend…", "\uE8F8", () => _ = RemoveAsync(friend, false)));
        menu.Items.Add(SongMenu.Item("Block…", "\uE8F8", () => _ = RemoveAsync(friend, true)));
    }

    private static async Task RemoveAsync(Friend friend, bool blocks)
    {
        if (!await (blocks
            ? Dialogs.ConfirmAsync($"Block {friend.Name}?", "You won't be friends any more, and they can't ask again until you unblock them on your card.", "Block")
            : Dialogs.ConfirmAsync($"Remove {friend.Name}?", "You won't see what each other plays any more, or send each other songs. Your blend ends too. They aren't told.", "Remove"))) return;
        if (CloudHost.Friends is not { } friends) return;
        var outcome = await friends.PerformAsync("remove_friend", new() { ["account_id"] = friend.Id, ["block"] = blocks });
        if (outcome.IsRefused) { App.Shell?.Note(outcome.Problem!); return; }
        App.Shell?.Note(outcome.IsWaiting ? "It's done once you're back online." : blocks ? $"Blocked {friend.FirstName}." : $"Removed {friend.FirstName}.");
        FriendsUi.Go(new("friends"));
    }

    private static Visibility Any(bool any) => any ? Visibility.Visible : Visibility.Collapsed;
}
