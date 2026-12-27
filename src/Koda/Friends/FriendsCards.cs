using System.Text.Json.Nodes;
using Koda.Core.Cloud;
using Koda.Helpers;
using Koda.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Koda.Friends;

/// <summary>Something that waits for an answer: who asks, what for, and the two answers.</summary>
internal sealed class WaitingCard
{
    private readonly PersonPicture _face = new() { Width = 48, Height = 48 };
    private readonly TextBlock _title = Kit.Strong("");
    private readonly TextBlock _text = Kit.Caption("");
    public Border Element { get; }

    /// <param name="yes">What saying yes does; the card goes with the next state, or says what went wrong.</param>
    public WaitingCard(string yesText, string noText, Func<CloudFriends, Task<FriendsOutcome>> yes, Func<CloudFriends, Task<FriendsOutcome>> no, FrameworkElement? extra = null, string? whenOffline = null)
    {
        AutomationProperties.SetAccessibilityView(_face, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        var work = new Work();
        var accept = work.Hold(Kit.Button(yesText, null, () => _ = AnswerAsync(yes), accent: true));
        var decline = work.Hold(Kit.Button(noText, null, () => _ = AnswerAsync(no)));
        Element = Kit.Card(Kit.Stack(12, Kit.Columns(14, (null, _face), (1, Kit.Stack(2, _title, _text)), (null, work.Ring), (null, Kit.Row(8, decline, accept))), extra, work.Problem));

        async Task AnswerAsync(Func<CloudFriends, Task<FriendsOutcome>> answer)
        {
            var outcome = await work.RunAsync(answer);
            if (outcome is { IsWaiting: true }) App.Shell?.Note(whenOffline ?? "Your answer goes out once you're back online.");
        }
    }

    public void Show(Face face, string title, string text)
    {
        face.Show(_face);
        _title.Text = title;
        _text.Text = text;
        _text.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(Element, title);
    }

    // MARK: One for each kind

    public static (FrameworkElement, Action<IncomingRequest>) Request(IncomingRequest request)
    {
        var shows = false;
        var toggle = Kit.Switch($"Show {FriendsText.FirstName(request.Name)} what I play", false, on => shows = on);
        var card = new WaitingCard("Accept", "Decline",
            friends => friends.PerformAsync("accept_request", new() { ["request_id"] = request.Id, ["share"] = shows }),
            friends => friends.PerformAsync("decline_request", new() { ["request_id"] = request.Id }),
            Kit.TextRow(null, "Show them what I play", "What you're playing and the last few songs. You can change this any time.", toggle));
        return (card.Element, now => card.Show(new(now.Id, now.Name.Length > 0 ? now.Name : "Someone", now.Picture),
            now.Name.Length > 0 ? now.Name : "Someone new",
            string.Join("\n", new[] { now.Username is { Length: > 0 } name ? $"@{name} wants to be friends" : "Wants to be friends", now.Note is { Length: > 0 } note ? $"“{note}”" : "" }.Where(s => s.Length > 0))));
    }

    public static (FrameworkElement, Action<RoomInvite>) Room(RoomInvite invite)
    {
        var card = new WaitingCard("Join", "Not now", friends => FriendsUi.JoinAsync(friends, invite.Id),
            friends => friends.PerformAsync("room_answer", new() { ["room"] = invite.Id, ["join"] = false }), whenOffline: "You join once you're back online.");
        return (card.Element, now =>
        {
            var face = Face.Of(FriendsUi.State, now.From);
            card.Show(face, $"{face.FirstName} wants you to {(now.Item?.Kind == "video" ? "watch" : "listen")} along",
                string.Join(" · ", new[] { now.Title, now.Item?.Title ?? "" }.Where(s => s.Length > 0)));
        });
    }

    public static (FrameworkElement, Action<PlaylistInvite>) Playlist(PlaylistInvite invite)
    {
        var card = new WaitingCard("Join", "Not now",
            async friends =>
            {
                var outcome = await friends.PerformAsync("playlist_answer", Answer("playlist", invite.Id, true));
                if (outcome.IsDone) FriendsUi.Go(new("playlist", invite.Id));
                return outcome;
            },
            friends => friends.PerformAsync("playlist_answer", Answer("playlist", invite.Id, false)));
        return (card.Element, now =>
        {
            var face = Face.Of(FriendsUi.State, now.From);
            card.Show(face, $"{face.FirstName} shared a playlist with you", $"{now.Name} · {FriendsText.Songs(now.Songs)}");
        });
    }

    public static (FrameworkElement, Action<BlendInvite>) Blend(BlendInvite invite)
    {
        var card = new WaitingCard("Blend", "Not now", friends => friends.PerformAsync("blend_answer", Answer("blend", invite.Id, true)),
            friends => friends.PerformAsync("blend_answer", Answer("blend", invite.Id, false)));
        return (card.Element, now =>
        {
            var face = Face.Of(FriendsUi.State, now.From);
            card.Show(face, $"{face.FirstName} wants to blend with you", "One mix of what you both play, new every week. They see the songs you play most.");
        });
    }

    private static JsonObject Answer(string key, string id, bool join) => new() { [key] = id, ["join"] = join };
}

/// <summary>A friend with something on: what it is, how far in, and joining them in it.</summary>
internal sealed class ListeningCard
{
    private readonly PersonPicture _face = new() { Width = 28, Height = 28 };
    private readonly TextBlock _name = Kit.Caption("", 1);
    private readonly TextBlock _title = Kit.Strong("", 1);
    private readonly TextBlock _artist = Kit.Caption("", 1);
    private readonly ContentControl _cover = new() { Width = 72, Height = 72 };
    private readonly ActivityBar _bar = new() { Margin = new Thickness(0, 6, 0, 0) };
    private readonly Button _button;
    private Friend _friend;

    public FrameworkElement Element { get; }

    public ListeningCard(Friend friend)
    {
        _friend = friend;
        AutomationProperties.SetAccessibilityView(_face, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        var who = Kit.Columns(8, (null, _face), (1, _name));
        _button = Kit.Pressable(Kit.Columns(14, (null, _cover), (1, Kit.Stack(2, who, _title, _artist, _bar))), "", () => FriendsUi.OpenFriend(friend.Id), 12, card: true);
        _button.ContextRequested += (_, args) => { args.Handled = true; FriendsUi.Menu(_friend).ShowAt(_button); };
        var play = Kit.IconButton("\uE768", "Play this too", () => { if (_friend.Activity?.Playing is { } now) FriendsUi.Play(now.Item); }, 32);
        play.HorizontalAlignment = HorizontalAlignment.Right;
        play.VerticalAlignment = VerticalAlignment.Top;
        play.Margin = new Thickness(0, 8, 8, 0);
        var grid = new Grid();
        grid.Children.Add(_button);
        grid.Children.Add(play);
        Element = grid;
    }

    public void Show(Friend friend)
    {
        var before = _friend.Activity?.Playing?.Item.Id;
        _friend = friend;
        if (friend.Activity?.Playing is not { } now) return;
        Face.Of(friend).Show(_face);
        _name.Text = now.Item.Kind == "video" ? $"{friend.FirstName} is watching" : $"{friend.FirstName} is listening";
        _title.Text = now.Item.Title;
        _artist.Text = now.Item.Artist;
        if (_cover.Content is null || before != now.Item.Id) _cover.Content = Items.Cover(now.Item, 72, 8);
        _bar.Now = now;
        AutomationProperties.SetName(_button, $"{_name.Text}: {now.Item.Title}, {now.Item.Artist}");
    }
}

/// <summary>A friend in a list: how they are, and their page behind it.</summary>
internal sealed class FriendRow
{
    private readonly PersonPicture _face = new() { Width = 40, Height = 40 };
    private readonly TextBlock _name = Kit.Text("", lines: 1);
    private readonly TextBlock _status = Kit.Caption("", 1);
    private readonly FontIcon _mark = Kit.Icon("\uE73E", 12);
    private Friend _friend;
    public Button Element { get; }

    public FriendRow(Friend friend)
    {
        _friend = friend;
        AutomationProperties.SetAccessibilityView(_face, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        Element = Kit.Pressable(Kit.Columns(14, (null, _face), (1, Kit.Stack(1, Kit.Row(6, _name, _mark), _status)), (null, Kit.Icon("\uE76C", 12))), "", () => FriendsUi.OpenFriend(friend.Id), 10);
        Element.ContextRequested += (_, args) => { args.Handled = true; FriendsUi.Menu(_friend).ShowAt(Element); };
    }

    public void Show(Friend friend)
    {
        _friend = friend;
        Face.Of(friend).Show(_face);
        _name.Text = friend.Name;
        _status.Text = friend.IsForked ? "Something changed. Compare your safety codes." : friend.StatusLine ?? (friend.Username is { Length: > 0 } name ? $"@{name}" : "");
        _status.Style = Kit.TextStyle("CaptionTextBlockStyle", friend.IsForked ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush");
        _status.Visibility = _status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _mark.Visibility = friend.IsVerified ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(Element, $"{friend.Name}{(friend.IsVerified ? ", compared" : "")}. {_status.Text}");
    }
}

/// <summary>Something a friend sent: who, when, their words, and what it was.</summary>
internal static class ReceivedRow
{
    public static (FrameworkElement, Action<ReceivedItem>) Make(ReceivedItem item)
    {
        var face = Face.Of(FriendsUi.State, item.From);
        if (FriendsUi.State.NameOf(item.From) is null && item.Name.Length > 0) face = face with { Name = item.Name };
        var dot = new InfoBadge { VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(dot, "New");
        var more = Kit.IconButton("\uE712", $"More for {item.Item.Title}", size: 32);
        var menu = new MenuFlyout();
        menu.Items.Add(SongMenu.Item($"Send {face.FirstName} something back…", "\uE724", () => _ = FriendDialogs.SendAsync(null, [item.From])));
        menu.Items.Add(SongMenu.Item("Pass it on…", "\uE72D", () => _ = FriendDialogs.SendAsync(item.Item, [])));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(SongMenu.Item("Remove", "\uE74D", () => CloudHost.Friends?.Send("remove_item", new() { ["letter_id"] = item.Id })));
        more.Flyout = menu;
        var when = Kit.Caption("");
        var play = Items.Row(item.Item, click: () =>
        {
            CloudHost.Friends?.Send("seen_item", new() { ["letter_id"] = item.Id });
            FriendsUi.Open(item.Item);
        });
        var element = Kit.Card(Kit.Stack(8,
            Kit.Columns(10, (null, face.Draw(28)), (1, Kit.Row(8, Kit.Strong(face.Name, 1), when, dot)), (null, more)),
            item.Note.Length == 0 ? null : Kit.Text($"“{item.Note}”"), play), 12);
        return (element, now =>
        {
            when.Text = FriendsText.Ago(now.Sent, DateTimeOffset.UtcNow);
            dot.Visibility = now.IsSeen ? Visibility.Collapsed : Visibility.Visible;
        });
    }
}
