using Koda.Core;
using Koda.Core.Cloud;
using Koda.Friends;
using Koda.Helpers;
using Koda.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Koda.Pages;

/// <summary>
/// Friends: what waits on an answer, who is listening now, everyone, and what is kept together.
/// The second tab holds what they sent. It draws from the state alone and keeps its rows as the
/// state changes, so nothing jumps while someone reads or types.
/// </summary>
public sealed partial class FriendsPage : Page
{
    private readonly StackPanel _friendsTab = new() { Spacing = 28 };
    private readonly StackPanel _receivedTab = new() { Spacing = 12, MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly InfoBar _offline = new() { Severity = InfoBarSeverity.Informational, IsClosable = false, Message = "You're offline. This is how things were when you last had a connection." };
    private readonly DispatcherTimer _seen = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private FriendsAccess? _drawn;
    private string? _drawnProblem;
    private bool _drewEmpty;
    private Action? _update;
    private string _query = "";

    public FriendsPage()
    {
        InitializeComponent();
        CardButton.Content = Kit.Label("\uE77B", "Your card");
        AddButton.Content = Kit.Label("\uE8FA", "Add friend");
        // A look, not a passing glance: what was on screen for a moment is seen.
        _seen.Tick += (_, _) =>
        {
            _seen.Stop();
            if (Tabs.SelectedItem != ReceivedTab) return;
            foreach (var item in FriendsUi.State.Received.Where(item => !item.IsSeen)) CloudHost.Friends?.Send("seen_item", new() { ["letter_id"] = item.Id });
        };
        Loaded += (_, _) => { CloudHost.FriendsChanged += Draw; CloudHost.Changed += Draw; Draw(); Interop.Notifications.ClearFriends(); };
        Unloaded += (_, _) => { CloudHost.FriendsChanged -= Draw; CloudHost.Changed -= Draw; _seen.Stop(); };
    }

    protected override void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args);
        if (args.Parameter as string == "received" && args.NavigationMode != NavigationMode.Back) Tabs.SelectedItem = ReceivedTab;
        else Tabs.SelectedItem ??= FriendsTab;
    }

    private void OnAdd(object sender, RoutedEventArgs e) => _ = FriendDialogs.AddFriendAsync();
    private void OnCard(object sender, RoutedEventArgs e) => Navigator.Go(typeof(MyCardPage));

    private void OnTab(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        Scroller.ChangeView(null, 0, null, true);
        Draw();
    }

    private void Draw()
    {
        var access = FriendsUi.Access;
        var state = FriendsUi.State;
        var isOpen = access == FriendsAccess.Open;
        AddButton.Visibility = CardButton.Visibility = Tabs.Visibility = isOpen ? Visibility.Visible : Visibility.Collapsed;
        if (!isOpen)
        {
            if (_drawn == access && _drawnProblem == CloudHost.LastError) return;
            (_drawn, _drawnProblem) = (access, CloudHost.LastError);
            _update = null;
            Body.Children.Clear();
            Body.Children.Add(Closed(access));
            return;
        }

        var unseen = state.Unseen;
        ReceivedTab.Text = unseen == 0 ? "Sent to you" : $"Sent to you ({unseen})";
        var isEmpty = state.Friends.Count + state.Waiting + state.Outgoing.Count + state.Playlists.Count == 0;
        if (_drawn != access || _drewEmpty != isEmpty)
        {
            _drawn = access;
            _drewEmpty = isEmpty;
            _friendsTab.Children.Clear();
            _update = isEmpty ? null : BuildFriends();
            if (isEmpty) _friendsTab.Children.Add(Nobody());
            BuildReceived();
        }

        var tab = Tabs.SelectedItem == ReceivedTab ? _receivedTab : _friendsTab;
        if (!Body.Children.Contains(tab))
        {
            Body.Children.Clear();
            Body.Children.Add(_offline);
            Body.Children.Add(tab);
        }

        _offline.IsOpen = CloudHost.Friends?.IsOffline == true;
        _offline.Visibility = _offline.IsOpen ? Visibility.Visible : Visibility.Collapsed;
        _update?.Invoke();
        _updateReceived?.Invoke();
        if (tab == _receivedTab && unseen > 0) { if (!_seen.IsEnabled) _seen.Start(); }
        else _seen.Stop();
    }

    // MARK: Before there is anything

    private static FrameworkElement Closed(FriendsAccess access)
    {
        if (access == FriendsAccess.Opening)
        {
            var ring = new ProgressRing { Width = 32, Height = 32 };
            AutomationProperties.SetName(ring, "Loading friends");
            return Page(ring, "Getting your friends…", CloudHost.LastError ?? "This takes a moment the first time.");
        }

        return access == FriendsAccess.Unavailable
            ? Page(Kit.Icon("\uE902", 48), "Friends aren't here yet", CloudHost.ClientHasFriends
                ? "The Koda Cloud server this profile uses doesn't have friends. They come once it's updated."
                : "This version of Koda can't open friends. They come with an update.")
            : Page(Kit.Icon("\uE902", 48, "AccentTextFillColorPrimaryBrush"), "Music is better with friends",
                "See what they're playing, send each other songs, and listen or watch together at the same moment. Friends live in Koda Cloud, end-to-end encrypted: the server can't read who you are or what you play.",
                Kit.Button("Set up Koda Cloud", null, () => Navigator.Go(typeof(CloudPage)), accent: true), Kit.Caption("No email needed."));
    }

    private static FrameworkElement Nobody()
    {
        var ideas = new CardPanel { MinWidthOfCard = 240, MaxWidthOfCard = 360 };
        foreach (var (glyph, title, text) in new[]
        {
            ("\uE8D6", "See what they play", "Only when they choose to show you, and the other way round."),
            ("\uE724", "Send songs", "Songs, videos, albums and playlists, with a few words."),
            ("\uE902", "Listen and watch together", "Everyone hears and sees the same moment."),
            ("\uE8FD", "Keep playlists together", "Everyone in one adds, moves and removes."),
        }) ideas.Children.Add(Kit.Card(Kit.Stack(8, Kit.Icon(glyph, 20, "AccentTextFillColorPrimaryBrush"), Kit.Strong(title), Kit.Caption(text))));
        return Kit.Stack(24, Page(Kit.Icon("\uE902", 48, "AccentTextFillColorPrimaryBrush"), "It's quiet in here", "Add a friend with a link, a code to scan, or their username.",
            Kit.Button("Add friend", "\uE8FA", () => _ = FriendDialogs.AddFriendAsync(), accent: true)), ideas);
    }

    private static StackPanel Page(FrameworkElement picture, string title, string text, params FrameworkElement[] after)
    {
        var heading = Kit.Title(title);
        var body = Kit.Text(text, brush: "TextFillColorSecondaryBrush");
        body.TextAlignment = TextAlignment.Center;
        var page = Kit.Stack(12, [picture, heading, body, .. after]);
        page.MaxWidth = 460;
        page.Margin = new Thickness(0, 48, 0, 0);
        foreach (var child in page.Children.OfType<FrameworkElement>()) child.HorizontalAlignment = HorizontalAlignment.Center;
        return page;
    }

    // MARK: Friends

    /// <summary>Makes the sections once; what comes back fills them from the state of the moment.</summary>
    private Action BuildFriends()
    {
        List<Action> updates = [];
        var requests = new StackPanel { Spacing = 8 };
        var rooms = new StackPanel { Spacing = 8 };
        var playlists = new StackPanel { Spacing = 8 };
        var blends = new StackPanel { Spacing = 8 };
        var waiting = Kit.Stack(8, Kit.Title("Waiting for you"), rooms, requests, playlists, blends);
        var waitingRows = (Requests: new Keyed<IncomingRequest>(requests, r => r.Id, WaitingCard.Request), Rooms: new Keyed<RoomInvite>(rooms, r => r.Id, WaitingCard.Room),
            Playlists: new Keyed<PlaylistInvite>(playlists, p => p.Id, WaitingCard.Playlist), Blends: new Keyed<BlendInvite>(blends, b => b.Id, WaitingCard.Blend));
        updates.Add(() =>
        {
            var state = FriendsUi.State;
            waitingRows.Requests.Show(state.Incoming.Where(r => r.IsReadable));
            waitingRows.Rooms.Show(state.RoomInvites);
            waitingRows.Playlists.Show(state.PlaylistInvites);
            waitingRows.Blends.Show(state.BlendInvites);
            // An empty stack still takes its share of the spacing.
            foreach (var stack in new[] { requests, rooms, playlists, blends }) stack.Visibility = Any(stack.Children.Count > 0);
            waiting.Visibility = Any(state.Waiting > 0);
        });

        var nowCards = new CardPanel();
        var now = Kit.Stack(12, Kit.Title("Listening now"), nowCards);
        var listening = new Keyed<Friend>(nowCards, f => f.Id, friend => { var card = new ListeningCard(friend); return (card.Element, card.Show); });
        updates.Add(() =>
        {
            listening.Show(FriendsUi.State.Listening);
            now.Visibility = Any(nowCards.Children.Count > 0);
        });

        var find = new TextBox { PlaceholderText = "Find a friend", Width = 240 };
        AutomationProperties.SetName(find, "Find a friend");
        var everyoneRows = new StackPanel { Spacing = 2 };
        var none = Kit.Caption("Nobody by that name here.");
        var count = Kit.Caption("");
        var everyone = Kit.Stack(8, Kit.Columns(12, (1, Kit.Row(8, Kit.Title("Everyone"), count)), (null, find)), everyoneRows, none);
        var rows = new Keyed<Friend>(everyoneRows, f => f.Id, friend => { var row = new FriendRow(friend); return (row.Element, row.Show); });
        void ShowEveryone()
        {
            var friends = FriendsUi.State.Friends;
            rows.Show(_query.Length == 0 ? friends : friends.Where(f => f.Matches(_query)));
            count.Text = friends.Count.ToString();
            find.Visibility = Any(friends.Count > 8);
            none.Visibility = Any(friends.Count > 0 && everyoneRows.Children.Count == 0);
            everyone.Visibility = Any(friends.Count > 0);
        }

        find.TextChanged += (_, _) => { _query = find.Text.Trim(); ShowEveryone(); };
        _query = "";
        updates.Add(ShowEveryone);

        var together = new CardPanel { MinWidthOfCard = 280, MaxWidthOfCard = 420 };
        var newPlaylist = Kit.Button("New shared playlist", "\uE710", () => _ = FriendDialogs.NewPlaylistAsync("", "", [], []));
        var togetherSection = Kit.Stack(12, Kit.Columns(12, (1, Kit.Title("Together")), (null, newPlaylist)), together);
        var tiles = new Keyed<Together>(together, t => t.Key, Together.Make);
        var noneYet = Kit.Caption("Make a playlist you all add to, or start a blend from a friend's page: one mix of what you both play.");
        togetherSection.Children.Add(noneYet);
        updates.Add(() =>
        {
            var state = FriendsUi.State;
            tiles.Show(Together.Of(state));
            together.Visibility = Any(together.Children.Count > 0);
            noneYet.Visibility = Any(together.Children.Count == 0);
            newPlaylist.IsEnabled = state.Friends.Count > 0;
            togetherSection.Visibility = Any(together.Children.Count + state.Friends.Count > 0);
        });

        var askedRows = new StackPanel { Spacing = 4 };
        var asked = Kit.Stack(8, Kit.Title("Asked"), askedRows);
        var outgoing = new Keyed<OutgoingRequest>(askedRows, r => r.Id, request =>
        {
            var line = Kit.Caption("");
            Button back = null!;
            back = Kit.Button("Take back", null, () => { back.IsEnabled = false; CloudHost.Friends?.Send("withdraw_request", new() { ["request_id"] = request.Id }); });
            var row = Kit.Columns(14, (null, Kit.Tile("\uE724")), (1, Kit.Stack(1, Kit.Text(request.Username is { Length: > 0 } name ? $"@{name}" : "Through an invite link"), line)), (null, back));
            return (row, r => line.Text = r.IsSending ? "On its way" : $"Asked {FriendsText.Ago(r.Created, DateTimeOffset.UtcNow)}");
        });
        updates.Add(() =>
        {
            outgoing.Show(FriendsUi.State.Outgoing);
            asked.Visibility = Any(askedRows.Children.Count > 0);
        });

        foreach (var section in new UIElement[] { waiting, now, everyone, togetherSection, asked }) _friendsTab.Children.Add(section);
        return () => { foreach (var update in updates) update(); };
    }

    private static Visibility Any(bool any) => any ? Visibility.Visible : Visibility.Collapsed;

    // MARK: Sent to you

    private Action? _updateReceived;

    private void BuildReceived()
    {
        _receivedTab.Children.Clear();
        var rows = new StackPanel { Spacing = 12 };
        var nothing = Page(Kit.Icon("\uE724", 48), "Nothing yet", "Songs, videos, albums and playlists your friends send you come here.");
        nothing.HorizontalAlignment = HorizontalAlignment.Left;
        _receivedTab.Children.Add(rows);
        _receivedTab.Children.Add(nothing);
        var received = new Keyed<ReceivedItem>(rows, i => i.Id, ReceivedRow.Make);
        _updateReceived = () =>
        {
            received.Show(FriendsUi.State.Received);
            nothing.Visibility = Any(rows.Children.Count == 0);
        };
    }
}

/// <summary>What is kept with friends: a shared playlist or a blend, as one tile.</summary>
internal sealed record Together(string Key, SharedPlaylist? Playlist, Blend? Blend)
{
    public static IEnumerable<Together> Of(FriendsState state, string? friend = null) =>
        state.Blends.Where(b => friend is null || b.With == friend).Select(b => new Together("blend:" + b.Id, null, b))
            .Concat(state.Playlists.Where(p => friend is null || p.Everyone.Contains(friend)).Select(p => new Together("playlist:" + p.Id, p, null)));

    public static (FrameworkElement, Action<Together>) Make(Together made)
    {
        var faces = new ContentControl();
        var title = Kit.Strong("", 1);
        var line = Kit.Caption("", 2);
        var button = Kit.Pressable(Kit.Columns(14, (null, faces), (1, Kit.Stack(2, title, line)), (null, Kit.Icon("\uE76C", 12))), "",
            () => FriendsUi.Go(made.Blend is { } blend ? new("blend", blend.Id) : new("playlist", made.Playlist!.Id)), 14, card: true);
        string? drawn = null;
        return (button, now =>
        {
            var state = FriendsUi.State;
            Face[] who = now.Blend is { } blend ? [Face.Me(state), Face.Of(state, blend.With)]
                : [.. now.Playlist!.Everyone.Select(account => FriendDialogs.PlaylistFace(state, now.Playlist, account))];
            var signature = string.Join('|', who.Select(face => $"{face.Id}{face.Name}{face.Picture?.Length}"));
            if (drawn != signature) { drawn = signature; faces.Content = Face.Stack(who, 40, 3); }
            title.Text = now.Blend is { } b ? $"You and {Face.Of(state, b.With).FirstName}" : now.Playlist!.Name;
            line.Text = now.Blend is { } mix
                ? !mix.IsReady ? "The first mix is being made" : mix.MatchPercent is { } match ? $"Blend · {match}% in common" : "Blend"
                : $"Shared playlist · {FriendsText.Songs(now.Playlist!.Songs)}";
            AutomationProperties.SetName(button, $"{title.Text}. {line.Text}");
        });
    }
}
