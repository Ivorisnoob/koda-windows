using Koda.Core;
using Koda.Core.Cloud;
using Koda.Services;

namespace Koda.Playback;

/// <summary>
/// The songs' player in a room (<see cref="CloudRoom"/>). Hosting, it plays as ever and the room
/// follows it. Following, it does what the room does: every button is asked of the room first
/// (<see cref="RoomTakes"/>), and it never moves on, adds songs or saves the queue by itself.
/// </summary>
public sealed partial class PlaybackService
{
    private RoomRole? _roomRole;
    /// <summary>The room itself is moving the player: nothing is asked of it again.</summary>
    private bool _byRoom;
    /// <summary>The current song couldn't be played, as far as anyone knows until it is loaded again.</summary>
    private bool _failed;
    /// <summary>The song ended here a moment before the room moved on.</summary>
    private bool _waitsForRoom;

    /// <summary>Answers what is asked of the player here; true when it was dealt with in a room.</summary>
    internal Func<RoomAsk, bool>? RoomTakes { get; set; }

    /// <summary>The sleep timer stopped the song: a room goes on without this PC.</summary>
    internal event Action? RoomStopped;

    /// <summary>What plays here is someone else's to choose.</summary>
    public bool IsFollowing => _roomRole == RoomRole.Following;

    internal IRoomDeck Deck => field ??= new SongDeck(this);

    private bool Asks(RoomAsk ask) => !_byRoom && RoomTakes?.Invoke(ask) == true;

    private bool AsksHost()
    {
        if (!Asks(new RoomAsk.HostOnly())) return false;
        QueueChanged?.Invoke(); // the button that was pressed goes back
        return true;
    }

    private bool AsksToStart(IEnumerable<Song> songs, Func<Task> go) =>
        IsFollowing && Asks(new RoomAsk.Start([.. songs.Select(CloudItem.Of)], () => _ = go()));

    private bool AsksToAdd(IReadOnlyList<Song> songs, bool playNext) =>
        IsFollowing && Asks(new RoomAsk.Enqueue([.. songs.Select(CloudItem.Of)], playNext));

    /// <summary>Does what the room says, without asking it again.</summary>
    private void ByRoom(Action action)
    {
        _byRoom = true;
        try { action(); }
        finally { _byRoom = false; }
    }

    private void SetRoomRole(RoomRole? role)
    {
        if (_roomRole == role) return;
        var followed = IsFollowing;
        _roomRole = role;
        _player.Rate = 1;
        _player.DiscardStandby();
        ApplyAudioSettings(Koda.Core.Settings.Current);
        if (followed)
        {
            // What plays plays on, now with a queue of the listener's own.
            if (_waitsForRoom)
            {
                _waitsForRoom = false;
                _ = OnEndedAsync();
            }

            if (_queue.Current is not null) SaveQueue();
            _ = TopUpAsync();
        }

        QueueChanged?.Invoke();
        TrackChanged?.Invoke();
    }

    private void EndedInRoom()
    {
        if (!_sleepAtEnd)
        {
            // The host's next song is on its way.
            _waitsForRoom = true;
            return;
        }

        _wantsToPlay = false;
        _player.Pause();
        RoomStopped?.Invoke();
        CancelSleep();
        PlayStateChanged?.Invoke();
        StatusRaised?.Invoke(StatusTone.Pacing, "Sleep timer ended: stopped after the song.");
    }

    private void FollowLoad(PlayQueue queue, double position, bool playing)
    {
        var next = queue.Current!;
        // The next song of the room is usually loaded already, and starts at once.
        if (playing && _loaded && position < 1.5 && _player.StandbyOccurrence is { } waiting && _queue.Items.FirstOrDefault(i => i.Id == waiting)?.Song.Id == next.Song.Id)
        {
            _queue = PlayQueue.FromCloud([next with { Id = waiting }, .. queue.Upcoming], waiting, RepeatMode.Off, false, []);
            _wantsToPlay = true;
            _failed = _waitsForRoom = false;
            BeginStandby(0);
            return;
        }

        _queue = queue;
        if (playing)
        {
            _ = PlayCurrentAsync(position, fade: false, keepUp: true);
            return;
        }

        // Shown where it is, and loaded when the room plays: a paused room costs nothing.
        ++_generation;
        _player.Leave(0);
        _currentStream = null;
        _loaded = _resolving = _wantsToPlay = _failedOnce = _failed = _waitsForRoom = false;
        _stalledSince = null;
        _resumeAt = Math.Max(0, position);
        _cloudInherited = null;
        _cloudPausedCarry = null;
        _cloudStartedAt = default;
        UpdateSmtcTrack(next.Song);
        TrackChanged?.Invoke();
        QueueChanged?.Invoke();
        PlayStateChanged?.Invoke();
        _ = WarmAsync(next.Song.Id);

        static async Task WarmAsync(string id)
        {
            try { await EngineHost.Music.StreamAsync(id); }
            catch (Exception) { } // asked again, and answered for, when it plays
        }
    }

    private void FollowQueue(IReadOnlyList<QueueItem> next)
    {
        if (_queue.Current is not { } current) return;
        _queue = PlayQueue.FromCloud([current, .. next], current.Id, RepeatMode.Off, false, []);
        QueueEdited();
        TrackChanged?.Invoke();
    }

    private void FollowPlaying(bool playing)
    {
        if (playing != _wantsToPlay) ByRoom(Toggle);
    }

    private void FollowSeek(double position)
    {
        ByRoom(() => SeekSeconds(position));
        if (!_waitsForRoom) return;
        // It had run to its end here: Windows needs telling to go on.
        _waitsForRoom = false;
        if (_wantsToPlay) _player.Play();
    }

    private sealed class SongDeck(PlaybackService player) : IRoomDeck
    {
        public bool IsVideo => false;
        public bool IsLive => false;
        public bool HasFailed => player._failed;

        public RoomNow? Now
        {
            get
            {
                if (player._queue.Current is not { } item) return null;
                var row = Row(item);
                if (row.Item.DurationMs is not > 0 && player.DurationSeconds > 0)
                    row = row with { Item = row.Item with { DurationMs = (long)(player.DurationSeconds * 1000) } };
                return new(row, player.PositionSeconds, player._wantsToPlay, player.IsLoading);
            }
        }

        private static RoomRow Row(QueueItem item) => new(item.Id.ToString("N"), CloudItem.Of(item.Song));
        private static QueueItem Item(RoomRow row) => new(Guid.TryParseExact(row.Id, "N", out var id) ? id : Guid.NewGuid(), CloudHost.ToSong(row.Item));
        private QueueItem? Find(string row) => player._queue.Upcoming.FirstOrDefault(i => i.Id.ToString("N") == row);

        public IReadOnlyList<RoomRow> Upcoming(int limit) => [.. player._queue.Upcoming.Take(limit).Select(Row)];
        public void SetRole(RoomRole? role) => player.SetRoomRole(role);

        public void Load(RoomRow row, IReadOnlyList<RoomRow> next, double position, bool playing)
        {
            var item = Item(row);
            player.FollowLoad(PlayQueue.FromCloud([item, .. next.Select(Item)], item.Id, RepeatMode.Off, false, []), position, playing);
        }

        public void Arrange(RoomRow current, IReadOnlyList<RoomRow> next) => player.FollowQueue([.. next.Select(Item)]);
        public void SetPlaying(bool playing) => player.FollowPlaying(playing);
        public void Seek(double position) => player.FollowSeek(position);
        public void SetRate(double rate) => player._player.Rate = rate;

        public void Press(bool play) { if (play) player.Play(); else player.Pause(); }
        public void Skip(bool forward) => _ = forward ? player.NextAsync() : player.PreviousAsync();
        public void Jump(double position) => player.SeekSeconds(position);

        public string? Add(CloudItem item, bool playNext)
        {
            if (item.Kind is not ("song" or "video")) return null;
            var song = CloudHost.ToSong(item);
            var before = player._queue.Items.Select(i => i.Id).ToHashSet();
            if (playNext) _ = player.PlayNextAsync(song); else player.AddToQueue([song], announce: false);
            return player._queue.Items.FirstOrDefault(i => !before.Contains(i.Id))?.Id.ToString("N");
        }

        public string? PlayNow(CloudItem item)
        {
            var wasEmpty = player.CurrentSong is null;
            if (Add(item, playNext: true) is not { } row) return null;
            if (!wasEmpty) Start(row);
            return row;
        }

        public void Move(string row, int index)
        {
            var upcoming = player._queue.Upcoming;
            for (var from = 0; from < upcoming.Count; from++)
            {
                if (upcoming[from].Id.ToString("N") != row) continue;
                player.MoveUpcoming(from, Math.Clamp(index, 0, upcoming.Count - 1));
                return;
            }
        }

        public void Remove(string row) { if (Find(row) is { } item) player.Remove(item.Id); }
        public void Start(string row) { if (Find(row) is { } item) _ = player.JumpAsync(item.Id); }
    }
}
