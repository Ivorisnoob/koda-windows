using System.Text.Json.Nodes;
using Koda.Core;
using Koda.Core.Cloud;
using Koda.Playback;

namespace Koda.Services;

/// <summary>Friends of the active profile's account, and the players a room moves.</summary>
internal static partial class CloudHost
{
    private sealed partial class Session
    {
        internal CloudFriends? Friends;
    }

    /// <summary>Friends of the active profile; null before Koda Cloud has started, or while profiles change.</summary>
    internal static CloudFriends? Friends => _session?.Friends;

    /// <summary>The room this PC is in, or is about to be.</summary>
    internal static CloudRoom? Room => _session?.Friends?.Room;

    internal static bool ClientHasFriends => _session?.Account.ClientHasFriends == true;

    /// <summary>On an account, and the server hasn't said yet whether it has friends.</summary>
    internal static bool FriendsMayCome => ClientHasFriends && LastSynced is null;

    /// <summary>Friends' state changed, or the profile did. On the UI thread.</summary>
    internal static event Action? FriendsChanged;
    internal static event Action<FriendsEvent>? FriendsHappened;
    internal static event Action? RoomChanged;
    internal static event Action<RoomNote>? RoomNoted;
    internal static event Action<CloudRoom.Reaction>? RoomReacted;
    internal static event Action<string, Action>? RoomWayOut;

    /// <summary>The players, once: what they do is told to whichever profile's friends are open.</summary>
    private static void StartFriends()
    {
        var songs = PlaybackService.Instance;
        var films = VideoPlaybackService.Instance;
        songs.TrackChanged += PlayingChanged;
        songs.PlayStateChanged += PlayingChanged;
        songs.QueueChanged += PlayingChanged;
        songs.Sought += PlayingChanged;
        films.Changed += PlayingChanged;
        films.Sought += PlayingChanged;
        songs.RoomTakes = ask => Room?.Takes(ask, video: false) == true;
        films.RoomTakes = ask => Room?.Takes(ask, video: true) == true;
        songs.RoomStopped += () => Room?.StoppedHere(video: false);
        // Friends hear at once that this device went private, also with nothing playing.
        var wasKept = App.Settings.SavesListeningHistory;
        App.Settings.Changed += settings =>
        {
            if (settings.SavesListeningHistory == wasKept) return;
            wasKept = settings.SavesListeningHistory;
            _queue?.TryEnqueue(PlayingChanged);
        };
    }

    /// <summary>Why nothing said in a room would arrive now, or null: rooms live on the connection that Sync Automatically keeps.</summary>
    internal static string? RoomProblem => _session is not { } session ? null
        : !session.Auto ? "Turn on Sync Automatically in Koda Cloud to listen or watch together."
        : session.LiveElsewhere ? ElsewhereStatus : null;

    /// <summary>Plays or opens something a friend plays, sent or likes, as if it came from another device.</summary>
    internal static Task CarryOutAsync(string action, CloudItem item) => ReceiveItem(action, item, _session?.Lifetime.Token ?? default);

    private static void PlayingChanged() => Friends?.PlayingChanged();

    private static Session WithFriends(Session session)
    {
        var friends = session.Friends = new CloudFriends(session.Account, new FriendsHost(session), PlaybackService.Instance.Deck, VideoPlaybackService.Instance.Deck);
        friends.Changed += () => FriendsChanged?.Invoke();
        friends.Happened += happened => FriendsHappened?.Invoke(happened);
        friends.Failed += problem => App.Shell?.Note(problem);
        friends.Room.Changed += () => RoomChanged?.Invoke();
        friends.Room.Noted += note => RoomNoted?.Invoke(note);
        friends.Room.Reacted += reaction => RoomReacted?.Invoke(reaction);
        friends.Room.WayOut += (title, leave) => RoomWayOut?.Invoke(title, leave);
        friends.Room.Watching += item => App.Shell?.OpenVideo(ToVideo(item));
        return session;
    }

    private sealed class FriendsHost(Session session) : IFriendsHost
    {
        /// <summary>A video that is on, before a song: what friends would see over a shoulder.</summary>
        public JsonObject? Presence(long serverNow)
        {
            var songs = PlaybackService.Instance;
            var films = VideoPlaybackService.Instance;
            var video = films.Current is not null && (films.IsPlaying || songs.CurrentSong is null) ? films.Current : null;
            var item = video is not null ? CloudItem.Of(video) : songs.CurrentSong is { } song ? CloudItem.Of(song) : null;
            if (item is null) return null;
            return new()
            {
                ["kind"] = "presence", ["mode"] = video is null ? "music" : "video", ["item"] = item.Write(),
                ["position_ms"] = Milliseconds(video is null ? songs.PositionSeconds : films.Position), ["at_server_ms"] = serverNow,
                ["playing"] = video is null ? songs.IsPlaying : films.IsPlaying, ["rate_permille"] = 1000,
                ["queue_length"] = 0, ["volume_percent"] = 0,
            };
        }

        public IReadOnlyList<PlayEvent> RecentPlays(int count) => [.. App.Library.History.Take(count)];
        public IReadOnlyList<PlayEvent> AllPlays() => App.Library.History;
        public bool IsHidden(Song song) => App.Library.IsUnwanted(song);
        // Not keeping a history is what being private is here.
        public bool IsPrivate => !App.Settings.SavesListeningHistory;
        public void Send(IReadOnlyList<byte[]> frames) => session.Live?.Pass(frames);
        public void SyncSoon() => Hinted(session);
    }
}
