using System.Text.Json.Nodes;
using Koda.Core;
using Koda.Core.Cloud;
using Koda.Helpers;
using Koda.Pages;
using Koda.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Koda.Friends;

/// <summary>Friends' questions, each a dialog over the window that stays until what it asked for is done, or says why it can't be.</summary>
internal static class FriendDialogs
{
    /// <summary>Someone is being added in a dialog that says so itself.</summary>
    internal static bool IsAdding { get; private set; }

    private static void Note(string text) => App.Shell?.Note(text);

    /// <summary>
    /// Shows a form. <paramref name="submit"/> runs while the dialog stays open, and closes it
    /// only when it answers true. False when the listener backed out, or another dialog is up.
    /// </summary>
    private static async Task<bool> FormAsync(string title, FrameworkElement content, string action, Work work, Func<Task<bool>> submit,
        Func<bool>? ready = null, Action<Action>? watch = null)
    {
        if (App.Shell?.Content?.XamlRoot is not { } root) return false;
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = title, PrimaryButtonText = action, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            Content = Kit.Stack(12, work.Problem, new ScrollViewer { Content = content, Padding = new Thickness(0, 0, 12, 0) }),
        };
        content.MinWidth = 380;
        void Update() => dialog.IsPrimaryButtonEnabled = !work.IsBusy && ready?.Invoke() != false;
        watch?.Invoke(Update);
        Update();
        var done = false;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            dialog.IsPrimaryButtonEnabled = false;
            dialog.PrimaryButtonText = action + "…";
            done = await submit();
            dialog.PrimaryButtonText = action;
            Update();
            if (done) dialog.Hide();
        };
        try { await OpenAsync(dialog); }
        catch (Exception) { return false; } // another question is up already
        return done;
    }

    /// <summary>A dialog with nothing to submit: its own buttons do things.</summary>
    /// <summary>A dialog opens over the window, not in it, so the theme chosen in Settings has to be handed to it.</summary>
    private static async Task OpenAsync(ContentDialog dialog)
    {
        if (dialog.XamlRoot?.Content is FrameworkElement { ActualTheme: var theme }) dialog.RequestedTheme = theme;
        await dialog.ShowAsync();
    }

    private static async Task ShowAsync(ContentDialog dialog, string close = "Close")
    {
        if (App.Shell?.Content?.XamlRoot is not { } root) return;
        dialog.XamlRoot = root;
        dialog.CloseButtonText = close;
        try { await OpenAsync(dialog); }
        catch (Exception) { }
    }

    private static string Names(IReadOnlyList<Friend> friends) => friends.Count == 1 ? friends[0].FirstName : $"{friends.Count} friends";

    // MARK: Sending

    /// <summary>Sends something with a few words. Without an item a song is picked first.</summary>
    internal static async Task SendAsync(CloudItem? item, IReadOnlyList<string> to)
    {
        item ??= await PickSongAsync("Send a song");
        if (item is null) return;
        var picker = new FriendsPicker(to);
        var note = Kit.Box(null, "Say something (optional)", FriendsText.SendNoteBytes, lines: true);
        var work = new Work();
        await FormAsync("Send to a friend", Kit.Stack(16, Kit.TextRow(Items.Cover(item, 56), item.Title, Items.Line(item)), note, picker), "Send", work, async () =>
        {
            var chosen = picker.Chosen;
            var outcome = await work.RunAsync(friends => friends.PerformAsync("send_item", new() { ["to"] = FriendsUi.Ids(picker.Ids), ["item"] = item.Write(), ["note"] = note.Text.Trim() }));
            if (outcome is null or { IsRefused: true }) return false;
            Note(outcome.IsWaiting ? $"Goes to {Names(chosen)} when you're back online." : $"Sent to {Names(chosen)}.");
            return true;
        }, () => picker.Chosen.Length > 0, update => picker.Changed += update);
    }

    /// <summary>One song, from what is on, was played or is liked, or from a search.</summary>
    internal static async Task<CloudItem?> PickSongAsync(string title)
    {
        if (App.Shell?.Content?.XamlRoot is not { } root) return null;
        CloudItem? picked = null;
        var find = new AutoSuggestBox { PlaceholderText = "Search songs", QueryIcon = new SymbolIcon(Symbol.Find) };
        AutomationProperties.SetName(find, "Search songs");
        var list = new ListView { SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true, Height = 380, ItemTemplate = Kit.Res<DataTemplate>("SongRowTemplate"), ItemContainerStyle = Kit.Res<Style>("CatalogRowStyle") };
        AutomationProperties.SetName(list, "Songs");
        var status = Kit.Caption("");
        var dialog = new ContentDialog { XamlRoot = root, Title = title, CloseButtonText = "Cancel", Content = Kit.Stack(12, find, status, list) };
        var searching = new CancellationTokenSource();
        void ShowOwn()
        {
            Song?[] own = [Playback.PlaybackService.Instance.CurrentSong, .. App.Library.History.Take(40).Select(play => play.Song), .. App.Library.Liked.Take(60)];
            Song[] songs = [.. own.OfType<Song>().DistinctBy(song => song.Id).Take(60)];
            list.ItemsSource = songs;
            status.Text = songs.Length == 0 ? "Search for a song." : "Played lately and liked";
        }

        async Task LookAsync(string query)
        {
            searching.Cancel();
            var token = (searching = new()).Token;
            if (query.Trim().Length == 0) { ShowOwn(); return; }
            try
            {
                await Task.Delay(350, token);
                status.Text = "Searching…";
                var results = await EngineHost.Music.SearchAsync(query.Trim(), SearchFilter.Songs, token);
                if (token.IsCancellationRequested) return;
                Song[] songs = [.. results.TopSongs.Concat(results.Songs).DistinctBy(song => song.Id)];
                list.ItemsSource = songs;
                status.Text = songs.Length == 0 ? "No songs by that name." : "";
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { if (!token.IsCancellationRequested) status.Text = Errors.Describe(error); }
        }

        find.TextChanged += (sender, args) => { if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) _ = LookAsync(find.Text); };
        list.ItemClick += (_, args) =>
        {
            if (args.ClickedItem is not Song song) return;
            picked = CloudItem.Of(song);
            dialog.Hide();
        };
        dialog.Opened += (_, _) => find.Focus(FocusState.Programmatic);
        ShowOwn();
        try { await OpenAsync(dialog); }
        catch (Exception) { return null; }
        searching.Cancel();
        return picked;
    }

    // MARK: Rooms

    internal static async Task StartRoomAsync(IReadOnlyList<string> invite)
    {
        if (!FriendsUi.CanSend) { FriendsUi.Go(new("friends")); return; }
        var item = FriendsUi.OnNow;
        var watches = item?.Kind == "video";
        var me = FriendsText.FirstName(FriendsUi.State.Me.Name);
        var usual = me.Length > 0 ? $"{me}'s room" : watches ? "Watching together" : "Listening together";
        var name = Kit.Box("Name", usual, FriendsText.RoomTitleBytes);
        var picker = new FriendsPicker(invite);
        var open = Kit.Switch("Everyone can control", true, _ => { });
        var work = new Work();
        await FormAsync(watches ? "Watch together" : "Listen together", Kit.Stack(16,
            item is null ? Kit.TextRow(Kit.Tile("\uE8D6"), "Nothing is on yet", "Whatever you play next, everyone hears.") : Kit.TextRow(Items.Cover(item, 56), item.Title, item.Artist),
            name, Kit.Stack(4, Kit.Strong("Who's coming"), picker,
                Kit.Caption("They can join as long as the room is on, and hear everything at the same moment as you. Each of you plays it on your own device.")),
            Kit.TextRow(null, "Everyone can control", "Anyone in the room can play, pause, skip and add to the queue. You can change it any time.", open)), "Start", work, async () =>
        {
            var outcome = await work.RunAsync(friends => friends.PerformAsync("room_start", new()
            {
                ["title"] = name.Text.Trim() is { Length: > 0 } title ? title : usual, ["item"] = item?.Write(), ["invite"] = FriendsUi.Ids(picker.Ids), ["open_control"] = open.IsOn,
            }));
            if (outcome is null or { IsRefused: true }) return false;
            if (outcome.IsWaiting) Note("The room starts once you're online."); else App.Shell?.ShowRoom(true);
            return true;
        }, () => picker.Chosen.Length > 0, update => picker.Changed += update);
    }

    internal static Task InviteToRoomAsync()
    {
        var room = CloudHost.Room?.Room;
        return InviteAsync("Invite to the room", (room?.Members.Select(m => m.Id) ?? []).Concat(room?.Invited ?? []),
            ids => ("room_invite", new() { ["invite"] = ids }));
    }

    private static async Task InviteAsync(string title, IEnumerable<string> already, Func<JsonArray, (string Action, JsonObject Args)> call)
    {
        var picker = new FriendsPicker([], already);
        var work = new Work();
        await FormAsync(title, picker, "Invite", work, async () =>
        {
            var chosen = picker.Chosen;
            var (action, args) = call(FriendsUi.Ids(picker.Ids));
            var outcome = await work.RunAsync(friends => friends.PerformAsync(action, args));
            if (outcome is null or { IsRefused: true }) return false;
            Note(outcome.IsWaiting ? $"Goes to {Names(chosen)} when you're back online." : $"Asked {Names(chosen)}.");
            return true;
        }, () => picker.Chosen.Length > 0, update => picker.Changed += update);
    }

    // MARK: Shared playlists

    /// <summary>A new one, empty or with the songs of one of the listener's own, which stays as it is.</summary>
    internal static async Task NewPlaylistAsync(string name, string summary, IReadOnlyList<Song> songs, IReadOnlyList<string> invite)
    {
        var title = Kit.Box("Name", "Playlist name", FriendsText.PlaylistNameBytes, name);
        var about = Kit.Box("Description", "Optional", 1000, summary, lines: true);
        var picker = new FriendsPicker(invite);
        var work = new Work();
        await FormAsync("New shared playlist", Kit.Stack(16,
            Kit.Caption(songs.Count == 0 ? "It starts empty. Everyone in it can add, move and remove songs."
                : $"{FriendsUi.Songs(songs.Count)}. This makes a new playlist you all keep together, and everyone in it can add, move and remove songs. Yours stays as it is."),
            title, about, Kit.Stack(4, Kit.Strong("Share with"), picker)), "Create", work, async () =>
        {
            var outcome = await work.RunAsync(friends => friends.PerformAsync("playlist_create", new()
            {
                ["name"] = title.Text.Trim(), ["summary"] = about.Text.Trim(), ["songs"] = SharedPlaylistSongs.Write(songs), ["invite"] = FriendsUi.Ids(picker.Ids),
            }));
            if (outcome is null or { IsRefused: true }) return false;
            if (outcome.IsWaiting) Note("Your friends get it once you're online.");
            else if (outcome.Answer.Text("playlist") is { } id) FriendsUi.Go(new("playlist", id));
            return true;
        }, () => picker.Chosen.Length > 0 && title.Text.Trim().Length > 0, update => { picker.Changed += update; title.TextChanged += (_, _) => update(); });
    }

    internal static Task InviteToPlaylistAsync(SharedPlaylist playlist) => InviteAsync("Invite friends", playlist.Everyone.Concat(playlist.Invited),
        ids => ("playlist_invite", new() { ["playlist"] = playlist.Id, ["invite"] = ids }));

    /// <summary>The name and description, which everyone in it sees. Null when nothing changed.</summary>
    internal static async Task<(string Name, string Summary)?> EditPlaylistAsync(string name, string summary)
    {
        var title = Kit.Box("Name", "Playlist name", FriendsText.PlaylistNameBytes, name);
        var about = Kit.Box("Description", "Optional", 1000, summary, lines: true);
        var saved = await FormAsync("Edit details", Kit.Stack(16, title, about, Kit.Caption("Everyone in the playlist sees these.")), "Save", new Work(),
            () => Task.FromResult(true), () => title.Text.Trim().Length > 0, update => title.TextChanged += (_, _) => update());
        return saved && (title.Text.Trim() != name || about.Text.Trim() != summary) ? (title.Text.Trim(), about.Text.Trim()) : null;
    }

    /// <summary>Who is in a shared playlist, for whoever made it to change.</summary>
    internal static async Task PeopleAsync(string id)
    {
        var rows = new StackPanel { Spacing = 4, MinWidth = 340 };
        var work = new Work();
        var dialog = new ContentDialog { Title = "People", Content = Kit.Stack(12, work.Problem, new ScrollViewer { Content = rows, MaxHeight = 380 }) };
        var invites = false;
        string? removing = null;
        void Draw()
        {
            rows.Children.Clear();
            var state = FriendsUi.State;
            if (state.Playlists.FirstOrDefault(p => p.Id == id) is not { } playlist) { dialog.Hide(); return; }
            foreach (var account in playlist.Everyone)
            {
                var face = PlaylistFace(state, playlist, account);
                FrameworkElement? remove = null;
                if (playlist.IsMine && account != state.Me.Account)
                {
                    // Asked for twice, in place: a second dialog can't open over this one.
                    remove = removing == account
                        ? work.Hold(Kit.Button("Remove", null, async () =>
                        {
                            await work.RunAsync(friends => friends.PerformAsync("playlist_remove_member", new() { ["playlist"] = id, ["account_id"] = account }));
                            removing = null;
                            Draw();
                        }, accent: true))
                        : work.Hold(Kit.IconButton("\uE738", $"Remove {face.FirstName}", () => { removing = account; Draw(); }));
                }

                rows.Children.Add(Kit.TextRow(face.Draw(36), account == state.Me.Account ? "You" : face.Name,
                    removing == account ? "The songs they added stay." : account == playlist.Owner ? "Made it" : null, remove));
            }

            foreach (var account in playlist.Invited.Except(playlist.Everyone))
            {
                var face = Face.Of(state, account);
                rows.Children.Add(Kit.TextRow(face.Draw(36), face.Name, "Invited"));
            }

            rows.Children.Add(Kit.Caption(playlist.IsMine ? "Everyone here can add, move and remove songs. Only you decide who is in it." : "Everyone here can add, move and remove songs."));
            if (playlist.IsMine) dialog.PrimaryButtonText = "Invite friends…";
        }

        dialog.PrimaryButtonClick += (_, _) => invites = true;
        Draw();
        CloudHost.FriendsChanged += Redraw;
        await ShowAsync(dialog);
        CloudHost.FriendsChanged -= Redraw;
        if (invites && FriendsUi.State.Playlists.FirstOrDefault(p => p.Id == id) is { } playlist) await InviteToPlaylistAsync(playlist);
        void Redraw() { if (!work.IsBusy) Draw(); }
    }

    /// <summary>Someone in a playlist, who needn't be a friend: the playlist brings their name.</summary>
    internal static Face PlaylistFace(FriendsState state, SharedPlaylist? playlist, string account) =>
        account == state.Me.Account ? Face.Me(state)
        : new(account, state.NameOf(account) is { Length: > 0 } name ? name : playlist?.Names.GetValueOrDefault(account) is { Length: > 0 } known ? known : "Someone", state.PictureOf(account));

    // MARK: Safety codes

    internal static async Task SafetyCodeAsync(string account)
    {
        if (CloudHost.Friends is not { } friends || friends.State.Find(account) is not { } friend) return;
        var answer = await friends.AskAsync("safety_code", new() { ["account_id"] = account });
        if (answer?.Text("digits") is not { } digits)
        {
            Note("The safety code couldn't be made. Try again in a moment.");
            return;
        }

        var groups = FriendsText.Groups(digits);
        var numbers = new Grid { ColumnSpacing = 24, RowSpacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        for (var column = 0; column < 3; column++) numbers.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (var at = 0; at < groups.Length; at++)
        {
            if (at % 3 == 0) numbers.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var group = Kit.Text(groups[at], "SubtitleTextBlockStyle");
            group.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas");
            group.IsTextSelectionEnabled = true;
            // Read out digit by digit, as they are compared.
            AutomationProperties.SetName(group, string.Join(" ", groups[at].ToCharArray()));
            Grid.SetRow(group, at / 3);
            Grid.SetColumn(group, at % 3);
            numbers.Children.Add(group);
        }

        var code = new Image { Width = 168, Height = 168 };
        AutomationProperties.SetName(code, "Your safety code, for your friend's camera");
        if (answer.Text("qr") is { } qr) await CloudQr.SetCodeAsync(code, qr);
        var explains = Kit.Text(friend.IsVerified
            ? "You compared this, and it was the same on both sides. It only changes if one of you starts a new account."
            : $"Open this on {friend.FirstName}'s device too. If both show the same numbers, nobody is in between you. If they differ, remove each other and add each other again with an invite link.");
        var white = new Border { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White), CornerRadius = new CornerRadius(8), Padding = new Thickness(8), HorizontalAlignment = HorizontalAlignment.Center, Child = code };
        var work = new Work();
        var verified = await FormAsync(friend.IsVerified ? $"It's really {friend.FirstName}" : $"You and {friend.FirstName}", Kit.Stack(16, explains, white, Kit.Card(numbers)),
            friend.IsVerified ? "Not compared after all" : "The numbers are the same", work, async () =>
            {
                var outcome = await work.RunAsync(f => f.PerformAsync("set_verified", new() { ["account_id"] = account, ["verified"] = !friend.IsVerified }));
                return outcome is { IsRefused: false };
            });
        if (verified && !friend.IsVerified) Note($"Compared. It's really {friend.FirstName}.");
    }

    // MARK: Adding a friend

    internal static async Task AddFriendAsync()
    {
        if (CloudHost.Friends is not { IsReady: true } friends) return;
        var body = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, MinWidth = 400 };
        var dialog = new ContentDialog { Title = "Add a friend", Content = new ScrollViewer { Content = body, Padding = new Thickness(0, 0, 12, 0) } };
        IsAdding = true;
        void Result(FrameworkElement view) { dialog.Title = ""; body.Content = view; }

        body.Content = Kit.Stack(20, OwnCode(friends), Kit.Divider(), TheirLink(Result), Kit.Divider(), ByUsername(Result), OpenInvites(friends));
        void Happened(FriendsEvent happened) { if (happened is FriendsEvent.FriendAdded added) Result(Added(added.Account)); }
        CloudHost.FriendsHappened += Happened;
        await ShowAsync(dialog);
        CloudHost.FriendsHappened -= Happened;
        IsAdding = false;
    }

    /// <summary>The code to show and the link to send: one good for one friend, made when it is first looked at and kept until it is used.</summary>
    private static FrameworkElement OwnCode(CloudFriends friends)
    {
        // The code brings its own white edge, so it takes the whole square.
        var code = new Image { Width = 196, Height = 196 };
        var ring = new ProgressRing { Width = 28, Height = 28, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var square = new Grid { Width = 196, Height = 196 };
        square.Children.Add(new Border { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White), CornerRadius = new CornerRadius(8), Child = code });
        square.Children.Add(ring);
        AutomationProperties.SetName(code, "Your code to become friends, for another device's camera");
        var name = friends.State.Me.Name;
        var caption = Kit.Caption("");
        var problem = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false };
        var copy = Kit.Button("Copy link", "\uE8C8", () => { }, accent: true);
        var message = Kit.Button("Copy message", "\uE8BD", () => { });
        var again = Kit.IconButton("\uE72C", "Make a new code");
        string? link = null;
        void Copy(string text, string said)
        {
            var data = new DataPackage();
            data.SetText(text);
            Clipboard.SetContent(data);
            Kit.Announce(said);
            caption.Text = said;
        }

        copy.Click += (_, _) => { if (link is not null) Copy(link, "Link copied. Send it to your friend."); };
        message.Click += (_, _) => { if (link is not null) Copy(FriendsText.InviteMessage(link), "Message copied. Paste it to your friend."); };
        ToolTipService.SetToolTip(message, "The link in a few words, with what to do if it doesn't open");
        again.Click += (_, _) => _ = MakeAsync();

        async Task DrawAsync(FriendInvite? invite, bool waiting)
        {
            link = invite?.Link;
            copy.IsEnabled = message.IsEnabled = link is not null;
            caption.Text = link is null ? "Your code needs a connection. Try again once you're online."
                : "For one friend." + (invite!.Expires is { } until ? $" Works until {until.ToLocalTime():dddd d MMMM}." : "") + (waiting ? " It starts working once you're online." : "");
            if (link is not null) await CloudQr.SetCodeAsync(code, link);
        }

        async Task MakeAsync()
        {
            problem.IsOpen = false;
            copy.IsEnabled = message.IsEnabled = again.IsEnabled = false;
            ring.IsActive = true;
            code.Opacity = 0.15;
            caption.Text = "Making your code…";
            // The link comes at once and works a moment later, when the server has it.
            var outcome = await friends.PerformAsync("create_invite", null, happened => happened is FriendsEvent.InviteReady);
            ring.IsActive = false;
            code.Opacity = 1;
            again.IsEnabled = true;
            if (outcome.IsRefused) { problem.Message = outcome.Problem; problem.IsOpen = true; }
            // The answer has the link itself: the state lists the invite only once it is read from the server again.
            var made = FriendInvite.Read(outcome.Answer) is { Link: not null } fresh ? fresh with { UsesLeft = 1 } : null;
            await DrawAsync(made ?? Usable(friends).FirstOrDefault(), outcome.IsWaiting);
        }

        if (Usable(friends).FirstOrDefault() is { } ready) _ = DrawAsync(ready, false); else _ = MakeAsync();
        return Kit.Columns(20, (null, square), (1, Kit.Stack(10,
            Kit.Columns(8, (1, Kit.Strong(name.Length == 0 ? "Let a friend scan this" : $"Be friends with {name}")), (null, again)), caption, problem,
            Kit.Row(8, copy, message))));
    }

    private static IEnumerable<FriendInvite> Usable(CloudFriends friends) => friends.State.Invites.Where(invite => invite.IsUsable(DateTimeOffset.UtcNow));

    private static FrameworkElement TheirLink(Action<FrameworkElement> result)
    {
        var work = new Work();
        var box = work.Hold(new TextBox { PlaceholderText = "Paste their link, or the whole message" });
        AutomationProperties.SetName(box, "Their link");
        Button add = null!;
        add = work.Hold(Kit.Button("Add", null, async () =>
        {
            if (FriendsText.InviteLink(box.Text) is not { } link) { work.Say("There's no Koda invite in what you pasted."); return; }
            await AddAsync(work, "add_by_link", new() { ["link"] = link, ["note"] = "" }, null, result);
        }));
        box.KeyDown += (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter) { args.Handled = true; Press(add); } };
        return Kit.Stack(8, Kit.Strong("Someone gave you a link"), Kit.Columns(8, (1, box), (null, work.Ring), (null, add)), work.Problem);
    }

    private static FrameworkElement ByUsername(Action<FrameworkElement> result)
    {
        var work = new Work();
        var name = work.Hold(new TextBox { PlaceholderText = "@theirname" });
        AutomationProperties.SetName(name, "Their username");
        var note = work.Hold(Kit.Box(null, "A few words, so they know it's you", FriendsText.NoteBytes));
        var ask = work.Hold(Kit.Button("Send request", null, async () =>
        {
            var username = FriendsText.Username(name.Text);
            if (username.Length > 0) await AddAsync(work, "add_by_username", new() { ["username"] = username, ["note"] = note.Text.Trim() }, username, result);
        }));
        note.KeyDown += (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter) { args.Handled = true; Press(ask); } };
        return Kit.Stack(8, Kit.Strong("By username"), name, Kit.Columns(8, (1, note), (null, work.Ring), (null, ask)), work.Problem,
            Kit.Caption("They have to be on the same Koda Cloud server as you."));
    }

    private static void Press(Button button)
    {
        if (button.IsEnabled) new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button).Invoke();
    }

    /// <summary>Adds by link or username, and says how it ended.</summary>
    private static async Task AddAsync(Work work, string action, JsonObject args, string? username, Action<FrameworkElement> result)
    {
        string? account = null;
        var outcome = await work.RunAsync(friends => friends.PerformAsync(action, args, happened =>
        {
            if (happened is FriendsEvent.FriendAdded added) account = added.Account;
            return happened is FriendsEvent.FriendAdded or FriendsEvent.RequestSent;
        }));
        if (outcome is null or { IsRefused: true }) return;
        result(account is not null ? Added(account)
            : outcome.IsWaiting ? Said("\uE823", "On its way", "You're offline, or the connection is slow. It goes out by itself once you're back.")
            : Said("\uE724", "Sent", username is null ? "You'll be friends as soon as they say yes." : $"You'll be friends as soon as @{username} says yes."));
    }

    private static FrameworkElement Said(string glyph, string title, string text)
    {
        var said = Kit.Stack(12, Kit.Icon(glyph, 40, "AccentTextFillColorPrimaryBrush"), Kit.Title(title), Kit.Text(text));
        said.Margin = new Thickness(0, 24, 0, 24);
        foreach (var child in said.Children.OfType<FrameworkElement>()) child.HorizontalAlignment = HorizontalAlignment.Center;
        return said;
    }

    private static FrameworkElement Added(string account)
    {
        var state = FriendsUi.State;
        var face = Face.Of(state, account);
        var faces = Face.Stack([Face.Me(state), face], 96, 2);
        faces.HorizontalAlignment = HorizontalAlignment.Center;
        var title = Kit.Title($"You and {face.FirstName} are friends");
        title.HorizontalAlignment = HorizontalAlignment.Center;
        var text = Kit.Text("You can send each other songs and listen together now.", brush: "TextFillColorSecondaryBrush");
        text.HorizontalAlignment = HorizontalAlignment.Center;
        var shows = Kit.Switch($"Show {face.FirstName} what I play", state.Find(account)?.IsSharing == true,
            on => CloudHost.Friends?.Send("set_sharing", new() { ["account_id"] = account, ["share"] = on }));
        return Kit.Stack(16, faces, title, text, Kit.Card(Kit.TextRow(null, $"Show {face.FirstName} what I play", "What you're playing and the last few songs. You can change this any time.", shows)));
    }

    /// <summary>The links given out and not used yet, to take back.</summary>
    private static FrameworkElement? OpenInvites(CloudFriends friends)
    {
        if (friends.State.Invites.Count < 2) return null;
        var rows = Kit.Stack(8, Kit.Strong("Links you've given out"));
        foreach (var invite in friends.State.Invites)
        {
            Button back = null!;
            back = Kit.Button("Take back", null, () => { friends.Send("withdraw_invite", new() { ["invite_id"] = invite.Id }); back.IsEnabled = false; back.Content = "Taken back"; });
            rows.Children.Add(Kit.TextRow(null, "Invite link", invite.Expires is { } until ? $"Works until {until.ToLocalTime():ddd d MMM, t}" : null, back));
        }

        rows.Children.Add(Kit.Caption("A link taken back stops working at once."));
        return new Expander { Header = "Links you've given out", Content = rows, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    }

    // MARK: An invite opened from outside

    /// <summary>A link opened before this profile could answer it: it goes on once friends are open.</summary>
    private static string? _waiting;
    /// <summary>It was said that this takes an account, and one is being made.</summary>
    private static bool _isSettingUp;

    internal static async void OpenInvite(string link)
    {
        _isSettingUp = false;
        if (App.Shell?.Content?.XamlRoot is null) { _waiting = link; return; }
        switch (FriendsUi.Access)
        {
            case FriendsAccess.Open: await AnswerAsync(link); break;
            case FriendsAccess.Opening: _waiting = link; Note("Getting things ready for the invite…"); break;
            case FriendsAccess.Unavailable: Note("The Koda Cloud server this profile uses doesn't have friends."); break;
            case FriendsAccess.NoAccount:
                if (await Dialogs.ConfirmAsync("Someone wants to be friends",
                    "Friends live in Koda Cloud. Make an account, no email needed, and Koda goes on with the invite. If another of your devices has an account, join that one instead, so you don't end up with two.", "Set up Koda Cloud"))
                {
                    (_waiting, _isSettingUp) = (link, true);
                    Navigator.Go(typeof(CloudPage));
                }
                break;
        }
    }

    /// <summary>Friends opened, or closed: an invite that waited for it is answered now.</summary>
    internal static void GoOn()
    {
        if (_waiting is not { } link || FriendsUi.Access is FriendsAccess.Opening || App.Shell?.Content?.XamlRoot is null) return;
        if (FriendsUi.Access != FriendsAccess.Open && _isSettingUp) return;
        _waiting = null;
        OpenInvite(link);
    }

    private static async Task AnswerAsync(string link)
    {
        if (CloudHost.Friends is not { } friends) return;
        var read = await friends.AskAsync("read_link", new() { ["link"] = link });
        if (read is null) { Note(FriendsText.Problem("bad_link", "add_by_link")); return; }
        if (!read.Bool("same_server")) { Note(FriendsText.Problem("other_server", "add_by_link")); return; }
        var state = friends.State;
        // Without a card yet, they'd see nobody's name.
        var name = state.Me.Name.Length == 0 ? Kit.Box("Your name, as they'll see it", "Your name", FriendsText.NameBytes, Profiles.Roster.Active.DisplayName) : null;
        var note = Kit.Box("A few words (optional)", "Say who you are", FriendsText.NoteBytes);
        var work = new Work();
        string? account = null;
        FriendsOutcome? outcome = null;
        IsAdding = true;
        var done = await FormAsync("Someone wants to be friends", Kit.Stack(16,
            Kit.Text("Koda can't tell who sent this link until you say yes, so only go on if you know. You'll be able to send each other songs and listen together. What you play stays yours until you choose to show it."),
            name, note), "Become friends", work, async () =>
        {
            // Before the request, which carries the card.
            if (name?.Text.Trim() is { Length: > 0 } mine) friends.Send("set_profile", new() { ["name"] = mine });
            outcome = await work.RunAsync(f => f.PerformAsync("add_by_link", new() { ["link"] = link, ["note"] = note.Text.Trim() }, happened =>
            {
                if (happened is FriendsEvent.FriendAdded added) account = added.Account;
                return happened is FriendsEvent.FriendAdded or FriendsEvent.RequestSent;
            }));
            return outcome is { IsRefused: false };
        });
        if (done && account is not null) await ShowAsync(new ContentDialog { Content = Added(account) }, "Done");
        IsAdding = false;
        if (done && account is null) Note(outcome!.IsWaiting ? "The request goes out once you're back online." : "Sent. You'll be friends as soon as they say yes.");
    }
}
