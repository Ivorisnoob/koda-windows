using System.Diagnostics;
using Koda.Core.Cloud;
using Koda.Core.Video;
using Koda.Services;

namespace Koda.Playback;

/// <summary>A video waiting in the queue, under its own id: the row it has in a room's list too.</summary>
public sealed record VideoQueueItem(Guid Id, Video Video);

/// <summary>
/// The videos' queue, and the videos' player in a room (<see cref="CloudRoom"/>): hosting, it
/// plays as ever and the room follows it; following, it does what the room does and its buttons
/// are asked of the room first.
/// </summary>
public sealed partial class VideoPlaybackService
{
    private readonly List<VideoQueueItem> _videoQueue = [];
    /// <summary>The video on now, as a room's list names it.</summary>
    private (Guid Id, string Video) _occurrence;
    private RoomRole? _roomRole;
    private bool _byRoom;
    private double _speedBeforeRoom = 1;
    /// <summary>The video ran to its end here, and the room says what comes next.</summary>
    private bool _endedInRoom;
    /// <summary>When a room's video began to load here: it goes on without this PC meanwhile.</summary>
    private long? _keepUpSince;

    // MARK: The queue

    /// <summary>What the listener lined up. It plays before YouTube's own pick, each video once.</summary>
    public IReadOnlyList<VideoQueueItem> Queue => _videoQueue;

    /// <summary>Right after the video playing; with none on, it plays now.</summary>
    public void PlayNext(Video video) => Enqueue(video, next: true);

    public void AddToQueue(Video video) => Enqueue(video, next: false);

    private void Enqueue(Video video, bool next)
    {
        if (Asks(new RoomAsk.Enqueue([CloudItem.Of(video)], next))) return;
        if (Current is null)
        {
            App.Shell?.OpenVideo(video);
            return;
        }

        if (Current.Id == video.Id) return;
        var had = _videoQueue.FindIndex(item => item.Video.Id == video.Id);
        var item = had >= 0 ? _videoQueue[had] : new(Guid.NewGuid(), video);
        if (had >= 0) _videoQueue.RemoveAt(had);
        _videoQueue.Insert(next ? 0 : _videoQueue.Count, item);
        Changed?.Invoke();
    }

    public void RemoveFromQueue(Guid id)
    {
        if (Asks(new RoomAsk.Remove([id.ToString("N")]))) return;
        if (_videoQueue.RemoveAll(item => item.Id == id) > 0) Changed?.Invoke();
    }

    public void ClearQueue()
    {
        if (Asks(new RoomAsk.HostOnly())) return;
        _videoQueue.Clear();
        Changed?.Invoke();
    }

    /// <param name="to">Where it is once moved.</param>
    public void MoveInQueue(Guid id, int to)
    {
        if (Asks(new RoomAsk.Move(id.ToString("N"), to))) return;
        var from = _videoQueue.FindIndex(item => item.Id == id);
        if (from < 0) return;
        var item = _videoQueue[from];
        _videoQueue.RemoveAt(from);
        _videoQueue.Insert(Math.Clamp(to, 0, _videoQueue.Count), item);
        Changed?.Invoke();
    }

    /// <summary>Plays a queued video now. The ones before it stay for later.</summary>
    public async Task PlayFromQueueAsync(Guid id)
    {
        if (Asks(new RoomAsk.Jump(id.ToString("N")))) return;
        if (_videoQueue.FirstOrDefault(item => item.Id == id) is not { } item) return;
        _occurrence = (item.Id, item.Video.Id);
        await PlayAsync(item.Video);
    }

    // MARK: In a room

    /// <summary>Answers what is asked of the player here; true when it was dealt with in a room.</summary>
    internal Func<RoomAsk, bool>? RoomTakes { get; set; }

    public bool IsFollowing => _roomRole == RoomRole.Following;
    public bool IsInRoom => _roomRole is not null;

    internal IRoomDeck Deck => field ??= new VideoDeck(this);

    private bool Asks(RoomAsk ask) => !_byRoom && RoomTakes?.Invoke(ask) == true;

    /// <summary>Opening another video than the room's is asked of the room; true when it was dealt with there.</summary>
    internal bool AsksToStart(Video video, double? startAt = null) =>
        IsFollowing && Current?.Id != video.Id && Asks(new RoomAsk.Start([CloudItem.Of(video)], () => App.Shell?.OpenVideo(video, startAt)));

    private void ByRoom(Action action)
    {
        _byRoom = true;
        try { action(); }
        finally { _byRoom = false; }
    }

    private void SetRoomRole(RoomRole? role)
    {
        if (_roomRole == role) return;
        if (_roomRole is null)
        {
            // Everyone watches at the same speed; the listener's own comes back after.
            _speedBeforeRoom = Speed;
            SetSpeed(1);
        }

        _roomRole = role;
        _keepUpSince = null;
        CancelAutoplay();
        if (_endedInRoom)
        {
            _endedInRoom = false;
            _shouldPlay = false;
        }

        SetSpeed(role is null ? _speedBeforeRoom : 1);
    }

    /// <summary>The room's video is open here: it starts where it has got to by now.</summary>
    private void KeepUp()
    {
        if (_keepUpSince is not { } since) return;
        _keepUpSince = null;
        if (!IsFollowing || !_shouldPlay) return;
        var gone = Stopwatch.GetElapsedTime(since).TotalSeconds;
        if (gone > 1) ByRoom(() => Seek(_pendingPosition + gone, precise: true));
    }

    private void SetRoomRate(double rate)
    {
        // Told every second while following: set only when it differs, a change costs the player a moment.
        try { if (Math.Abs(_player.PlaybackSession.PlaybackRate - rate) > 0.0001) _player.PlaybackSession.PlaybackRate = rate; }
        catch (Exception) { } // a source that refuses a rate plays on at 1x
    }

    private void Follow(IEnumerable<RoomRow> next)
    {
        _videoQueue.Clear();
        _videoQueue.AddRange(next.Where(row => row.Item.Kind is "song" or "video").DistinctBy(row => row.Item.Id).Select(Item));
        Changed?.Invoke();
    }

    private static VideoQueueItem Item(RoomRow row) => new(RowId(row.Id), CloudHost.ToVideo(row.Item));
    private static Guid RowId(string row) => Guid.TryParseExact(row, "N", out var id) ? id : Guid.NewGuid();

    private sealed class VideoDeck(VideoPlaybackService player) : IRoomDeck
    {
        public bool IsVideo => true;
        public bool HasFailed => player.Error is not null;
        public bool IsLive => player.Current?.IsLive == true && player.IsPlaying;

        public RoomNow? Now
        {
            get
            {
                if (player.Current is not { IsLive: false } video) return null;
                var item = CloudItem.Of(video);
                if (item.DurationMs is not > 0 && player.Duration > 0) item = item with { DurationMs = (long)(player.Duration * 1000) };
                return new(new(player._occurrence.Id.ToString("N"), item), player.Position, player.IsPlaying, player.IsLoading || player.IsWaiting);
            }
        }

        public IReadOnlyList<RoomRow> Upcoming(int limit) =>
            [.. player._videoQueue.Where(item => !item.Video.IsLive).Take(limit).Select(item => new RoomRow(item.Id.ToString("N"), CloudItem.Of(item.Video)))];

        public void SetRole(RoomRole? role) => player.SetRoomRole(role);

        public void Load(RoomRow row, IReadOnlyList<RoomRow> next, double position, bool playing)
        {
            var video = CloudHost.ToVideo(row.Item);
            player._occurrence = (RowId(row.Id), video.Id);
            if (player.Current?.Id == video.Id && player.Error is null)
            {
                Seek(position);
                SetPlaying(playing);
            }
            else
            {
                player._keepUpSince = playing ? Stopwatch.GetTimestamp() : null;
                player.ByRoom(() => _ = player.PlayAsync(video, position));
                if (!playing) SetPlaying(false);
            }

            player.Follow(next);
        }

        public void Arrange(RoomRow current, IReadOnlyList<RoomRow> next) => player.Follow(next);

        public void SetPlaying(bool playing)
        {
            if (playing == player.IsPlaying) return;
            // Still opening: it starts, or stays, as soon as it can.
            if (player.IsLoading)
            {
                if (!playing) player._keepUpSince = null;
                player._shouldPlay = playing;
                player.Changed?.Invoke();
                return;
            }

            player.ByRoom(player.TogglePlay);
        }

        public void Seek(double position) => player.ByRoom(() => player.Seek(position, precise: true));
        public void SetRate(double rate) => player.SetRoomRate(rate);

        public void Press(bool play) { if (play != player.IsPlaying) player.TogglePlay(); }

        public void Skip(bool forward)
        {
            if (forward) _ = player.NextAsync();
            else player.Seek(0);
        }

        public void Jump(double position) => player.Seek(position, precise: true);

        public string? Add(CloudItem item, bool playNext)
        {
            if (item.Kind is not ("song" or "video") || item.Id == player.Current?.Id) return null;
            var video = CloudHost.ToVideo(item);
            if (playNext) player.PlayNext(video); else player.AddToQueue(video);
            return player._videoQueue.FirstOrDefault(queued => queued.Video.Id == item.Id)?.Id.ToString("N");
        }

        public string? PlayNow(CloudItem item)
        {
            if (item.Kind is not ("song" or "video")) return null;
            if (Add(item, playNext: true) is { } row) Start(row);
            else _ = player.PlayAsync(CloudHost.ToVideo(item));
            return player._occurrence.Id.ToString("N");
        }

        private Guid? Find(string row) => player._videoQueue.FirstOrDefault(item => item.Id.ToString("N") == row)?.Id;
        public void Move(string row, int index) { if (Find(row) is { } id) player.MoveInQueue(id, index); }
        public void Remove(string row) { if (Find(row) is { } id) player.RemoveFromQueue(id); }
        public void Start(string row) { if (Find(row) is { } id) _ = player.PlayFromQueueAsync(id); }
    }
}
