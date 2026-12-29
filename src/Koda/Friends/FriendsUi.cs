using System.Text.Json.Nodes;
using Koda.Core;
using Koda.Core.Cloud;
using Koda.Helpers;
using Koda.Pages;
using Koda.Playback;
using Koda.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Koda.Friends;

/// <summary>How friends stand for this profile, before there is anything to draw.</summary>
internal enum FriendsAccess
{
    /// <summary>The profile is on no Koda Cloud account.</summary>
    NoAccount,
    /// <summary>The server, or this build's client, has none.</summary>
    Unavailable,
    /// <summary>The first look is under way.</summary>
    Opening,
    Open,
}

/// <summary>Where a notice leads. Its text form travels in the notification.</summary>
internal sealed record FriendsPlace(string Kind, string Id = "")
{
    public override string ToString() => Id.Length == 0 ? Kind : $"{Kind}:{Id}";

    public static FriendsPlace? Read(string text)
    {
        var parts = text.Split(':', 2);
        return parts[0] is "friends" or "received" or "room" ? new(parts[0])
            : parts is ["friend" or "safety" or "playlist" or "blend" or "join", { Length: > 0 } id] ? new(parts[0], id) : null;
    }
}

/// <summary>Something from a friend, said once: a bar in the window, a notification while it isn't in front.</summary>
/// <param name="Key">A second about the same thing takes the first one's place.</param>
internal sealed record FriendsNotice(Face? Face, string Title, string Text, FriendsPlace Place, string Key, string Action = "Open", bool Notifies = true);

/// <summary>What Friends does from anywhere in the app: open, play, send, start a room, and what it has to say.</summary>
internal static class FriendsUi
{
    private static CloudFriends? Friends => CloudHost.Friends;
    internal static FriendsState State => Friends?.State ?? FriendsState.Empty;
    private static void Note(string text) => App.Shell?.Note(text);

    internal static FriendsAccess Access
    {
        get
        {
            if (Friends is { IsReady: true }) return FriendsAccess.Open;
            if (Friends is { IsOpen: true }) return FriendsAccess.Opening;
            if (!CloudHost.IsConnected) return CloudHost.IsAccountKnown ? FriendsAccess.NoAccount : FriendsAccess.Opening;
            return CloudHost.FriendsMayCome ? FriendsAccess.Opening : FriendsAccess.Unavailable;
        }
    }

    /// <summary>There is somebody to send to.</summary>
    internal static bool CanSend => Access == FriendsAccess.Open && State.Friends.Count > 0;

    // MARK: Going places

    internal static void Go(FriendsPlace place)
    {
        switch (place.Kind)
        {
            case "received": App.Shell?.NavigateRoot(typeof(FriendsPage), "received", "friends", fresh: true); break;
            case "friend": Navigator.Go(typeof(FriendPage), place.Id); break;
            case "safety": _ = FriendDialogs.SafetyCodeAsync(place.Id); break;
            case "playlist": Navigator.Go(typeof(SharedPlaylistPage), place.Id); break;
            case "blend": Navigator.Go(typeof(BlendPage), place.Id); break;
            case "room": App.Shell?.ShowRoom(true); break;
            case "join": Join(place.Id); break;
            default: App.Shell?.NavigateRoot(typeof(FriendsPage), null, "friends"); break;
        }
    }

    internal static void OpenFriend(string account) => Go(new("friend", account));

    // MARK: What friends play and send

    /// <summary>Plays it: a song with its radio after it, a video on its page, anything else from its first song.</summary>
    internal static void Play(CloudItem item)
    {
        if (item.Kind == "video" && App.Settings.ShowsVideos) App.Shell?.OpenVideo(CloudHost.ToVideo(item));
        else if (Items.IsSong(item)) _ = PlaybackService.Instance.StartRadioAsync(CloudHost.ToSong(item));
        else _ = CloudHost.CarryOutAsync("play_item", item);
    }

    /// <summary>Its page; a song or a video has none, and plays.</summary>
    internal static void Open(CloudItem item)
    {
        if (Items.IsSong(item)) Play(item); else _ = CloudHost.CarryOutAsync("open_item", item);
    }

    internal static MenuFlyoutItem SendMenuItem(CloudItem item) =>
        SongMenu.Item("Send to a friend…", "\uE724", () => _ = FriendDialogs.SendAsync(item, []));

    /// <summary>A page's Send button: to another device, or to a friend where there is one.</summary>
    internal static async Task SendFromAsync(FrameworkElement? button, CloudItem item)
    {
        if (!CanSend || button is null) { await CloudSendDialog.ShowAsync(item); return; }
        var menu = new MenuFlyout();
        menu.Items.Add(SongMenu.Item("Send to Device…", "\uE8B6", () => _ = CloudSendDialog.ShowAsync(item)));
        menu.Items.Add(SendMenuItem(item));
        menu.ShowAt(button);
    }

    /// <summary>What can be done with a friend, for a right click anywhere they are listed.</summary>
    internal static MenuFlyout Menu(Friend friend)
    {
        var menu = new MenuFlyout();
        if (friend.Activity?.Playing is { } now)
            menu.Items.Add(SongMenu.Item(now.Item.Kind == "video" ? "Watch this too" : "Play this too", "\uE768", () => Play(now.Item)));
        if (!friend.IsForked)
        {
            menu.Items.Add(SongMenu.Item("Listen together…", "\uE902", () => StartRoom([friend.Id])));
            menu.Items.Add(SongMenu.Item("Send a song…", "\uE724", () => _ = FriendDialogs.SendAsync(null, [friend.Id])));
        }

        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(SongMenu.Item($"Show {friend.FirstName}", "\uE77B", () => OpenFriend(friend.Id)));
        return menu;
    }

    // MARK: Rooms

    /// <summary>The song or the video that is on: whichever sounds, else the one the listener is at.</summary>
    internal static CloudItem? OnNow
    {
        get
        {
            var songs = PlaybackService.Instance;
            var films = VideoPlaybackService.Instance;
            if (films.Current is { IsLive: false } video && (films.IsPlaying || (!songs.IsPlaying && (App.Shell?.IsWatching == true || songs.CurrentSong is null))))
                return CloudItem.Of(video);
            return songs.CurrentSong is { } song ? CloudItem.Of(song) : null;
        }
    }

    internal static void StartRoom(IReadOnlyList<string> invite)
    {
        // One room at a time: the one it is in opens, and people are invited from there.
        if (CloudHost.Room is { Room: not null } or { Joining: not null }) App.Shell?.ShowRoom(true);
        else if (CloudHost.RoomProblem is { } problem) Note(problem);
        else _ = FriendDialogs.StartRoomAsync(invite);
    }

    /// <summary>Into a room somebody else has, out of the one this PC is in first: there is only ever one.</summary>
    internal static async Task<FriendsOutcome> JoinAsync(CloudFriends friends, string id)
    {
        if (CloudHost.RoomProblem is { } problem) return new(FriendsOutcomeKind.Refused, new(), Problem: problem);
        if (friends.Room.Room is not null || friends.Room.Joining is not null)
        {
            friends.Room.Leave();
            // The client refuses a second one until it has left the first.
            for (var tries = 0; tries < 50 && friends.State.Room is not null; tries++) await Task.Delay(100);
        }

        var outcome = await friends.PerformAsync("room_answer", new() { ["room"] = id, ["join"] = true });
        if (outcome.IsDone && friends.State.Room is not null) App.Shell?.ShowRoom(true);
        return outcome;
    }

    /// <summary>From a notice, with no button left to show how it goes.</summary>
    internal static async void Join(string id)
    {
        if (Friends is not { } friends) return;
        var outcome = await JoinAsync(friends, id);
        if (outcome.IsWaiting) Note("You join once you're back online.");
        else if (outcome.IsRefused) Note(outcome.Problem!);
    }

    internal static string Words(RoomNote note) => note switch
    {
        RoomNote.HostOnly only => $"Only {Host(only.Host)} can do that here.",
        RoomNote.Ended { WasLost: true } => "The room ended: its host has been gone too long.",
        RoomNote.Ended { Title.Length: > 0 } ended => $"“{ended.Title}” has ended.",
        RoomNote.Ended => "The room has ended.",
        RoomNote.Full => "The room is full.",
        RoomNote.TurnedAway away => $"{FriendsText.FirstName(away.Name)} couldn't come in, the room is full.",
        RoomNote.NowHosting => "You're the host now. Everyone hears what plays here.",
        RoomNote.Added added => $"Added “{added.Title}” for everyone.",
        _ => "",
    };

    private static string Host(string? name) => name is { Length: > 0 } ? FriendsText.FirstName(name) : "the host";

    // MARK: Notices

    internal static FriendsNotice? Notice(FriendsEvent happened)
    {
        var state = State;
        Face By(string account, string name) => state.Find(account) is { } friend ? Face.Of(friend) : new(account, name.Length > 0 ? name : "A friend", null);
        switch (happened)
        {
            case FriendsEvent.RequestReceived request:
                var asking = state.Incoming.FirstOrDefault(r => r.Id == request.Request);
                return new(new(request.Request, request.Name, asking?.Picture), $"{(request.Name.Length > 0 ? request.Name : "Someone")} wants to be friends", "Open Friends to answer.", new("friends"), $"request:{request.Request}");
            case FriendsEvent.FriendAdded added when !FriendDialogs.IsAdding:
                var friend = By(added.Account, added.Name);
                return new(friend, $"You and {friend.FirstName} are friends now", "Send a song, or listen together.", new("friend", added.Account), $"friend:{added.Account}");
            case FriendsEvent.ItemReceived item:
                var line = item.Item.Artist.Length == 0 ? item.Item.Title : $"{item.Item.Title} · {item.Item.Artist}";
                var from = By(item.From, item.Name);
                return new(from, $"{from.FirstName} sent you {Items.InWords(item.Item)}", item.Note.Length == 0 ? line : $"“{item.Note}”", new("received"), $"item:{item.Letter}");
            case FriendsEvent.RoomInvited invited:
                var watches = state.RoomInvites.FirstOrDefault(r => r.Id == invited.Room)?.Item?.Kind == "video";
                var host = By(invited.From, invited.Name);
                return new(host, $"{host.FirstName} wants you to {(watches ? "watch" : "listen")} along", invited.Title.Length == 0 ? "Join while it's on." : invited.Title,
                    new("join", invited.Room), $"room:{invited.Room}", "Join");
            case FriendsEvent.PlaylistInvited playlist:
                var sharer = By(playlist.From, playlist.Name);
                return new(sharer, $"{sharer.FirstName} shared a playlist with you", playlist.Title, new("friends"), $"playlist:{playlist.Playlist}");
            case FriendsEvent.BlendInvited blend:
                var other = By(blend.From, blend.Name);
                return new(other, $"{other.FirstName} wants to blend with you", "One mix of what you both play.", new("friends"), $"blend:{blend.Blend}");
            case FriendsEvent.BlendReady ready:
                var with = By(ready.With, state.NameOf(ready.With) ?? "");
                return new(with, $"Your blend with {with.FirstName} is ready", "See how much you have in common.", new("blend", ready.Blend), $"blend:{ready.Blend}", Notifies: false);
            case FriendsEvent.PlaylistGone gone:
                Note($"“{gone.Name}” isn't shared with you any more.");
                return null;
            case FriendsEvent.SecurityWarning warning:
                var changed = By(warning.Account, warning.Name);
                return new(changed, $"Something changed about {changed.FirstName}", "Compare your safety codes.", new("safety", warning.Account), $"safety:{warning.Account}", "Compare", Notifies: false);
            case FriendsEvent.Refused { Action: "playlist_edit" } refused:
                // Nobody waits for an edit's answer, so its refusal is said from here.
                Note(FriendsText.Problem(refused.Code, refused.Action));
                return null;
            default: return null;
        }
    }

    internal static string Songs(long count) => FriendsText.Songs(count);
    internal static JsonArray Ids(IEnumerable<string> ids) => new([.. ids.Select(id => (JsonNode?)JsonValue.Create(id))]);
}
