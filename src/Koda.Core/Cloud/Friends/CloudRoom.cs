using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Koda.Core.Cloud;

/// <summary>What a room needs of friends: to ask, to say, and to do.</summary>
internal interface IRoomLink
{
    Task<JsonObject?> AskAsync(string action, JsonObject? args = null);
    Task SayAsync(string action, JsonObject args);
    void Send(string action, JsonObject? args = null);
    long ServerNow { get; }
    /// <summary>The client's positions are already ahead by the time this device's player takes to start.</summary>
    bool ClientLeads { get; }
    /// <summary>This account's id.</summary>
    string Me { get; }
}

internal enum RoomRole
{
    /// <summary>It plays as ever and the room follows it.</summary>
    Hosting,
    /// <summary>It does what the room does: it never moves on, skips or adds by itself.</summary>
    Following,
}

/// <summary>A song or video in a room, under its place in the queue (its occurrence, 16 bytes in hex).</summary>
internal sealed record RoomRow(string Id, CloudItem Item);

/// <param name="Position">In seconds.</param>
/// <param name="IsPlaying">It means to play, whether or not it sounds yet.</param>
/// <param name="IsStarting">It is loading or buffering, so its position doesn't move.</param>
internal sealed record RoomNow(RoomRow Row, double Position, bool IsPlaying, bool IsStarting);

/// <summary>A player a room can be on: the songs' or the videos'.</summary>
internal interface IRoomDeck
{
    bool IsVideo { get; }
    RoomNow? Now { get; }
    bool HasFailed { get; }
    /// <summary>A live stream, which a room can't share.</summary>
    bool IsLive { get; }
    IReadOnlyList<RoomRow> Upcoming(int limit);
    /// <summary>Its part in a room: its buttons are asked of the room first while following.</summary>
    void SetRole(RoomRole? role);

    // Following: what the client says to do.
    void Load(RoomRow row, IReadOnlyList<RoomRow> next, double position, bool playing);
    /// <summary>The room's queue changed around what is playing.</summary>
    void Arrange(RoomRow current, IReadOnlyList<RoomRow> next);
    void SetPlaying(bool playing);
    void Seek(double position);
    void SetRate(double rate);

    // Hosting: what someone in the room asked for.
    void Press(bool play);
    void Skip(bool forward);
    void Jump(double position);
    /// <summary>Adds <paramref name="item"/> and answers its row.</summary>
    string? Add(CloudItem item, bool playNext);
    /// <summary>Plays <paramref name="item"/> now, keeping the queue after it.</summary>
    string? PlayNow(CloudItem item);
    void Move(string row, int index);
    void Remove(string row);
    /// <summary>Plays a row of the queue now.</summary>
    void Start(string row);
}

/// <summary>What was asked of a player here, which a room this device follows answers first.</summary>
internal abstract record RoomAsk
{
    internal sealed record Play : RoomAsk;
    internal sealed record Pause : RoomAsk;
    internal sealed record Next : RoomAsk;
    internal sealed record Previous : RoomAsk;
    internal sealed record Seek(double Position) : RoomAsk;
    /// <summary>Something else altogether; <paramref name="Go"/> plays it on this device alone.</summary>
    internal sealed record Start(IReadOnlyList<CloudItem> Items, Action Go) : RoomAsk;
    internal sealed record Enqueue(IReadOnlyList<CloudItem> Items, bool PlayNext) : RoomAsk;
    internal sealed record Jump(string Row) : RoomAsk;
    internal sealed record Remove(IReadOnlyList<string> Rows) : RoomAsk;
    internal sealed record Move(string Row, int To) : RoomAsk;
    /// <summary>Shuffle, repeat, clearing the queue: the host's own.</summary>
    internal sealed record HostOnly : RoomAsk;
    /// <summary>Another device's queue comes here: this one goes its own way.</summary>
    internal sealed record Replace : RoomAsk;
    /// <summary>The video was closed here.</summary>
    internal sealed record Close : RoomAsk;
}

/// <summary>Something to say in passing.</summary>
internal abstract record RoomNote
{
    /// <summary>Only the host can do what was asked.</summary>
    internal sealed record HostOnly(string? Host) : RoomNote;
    internal sealed record Ended(string Title, bool WasLost) : RoomNote;
    /// <summary>This device asked to come in, and there is no space.</summary>
    internal sealed record Full : RoomNote;
    /// <summary>To the host: someone else did.</summary>
    internal sealed record TurnedAway(string Name) : RoomNote;
    internal sealed record NowHosting : RoomNote;
    internal sealed record Added(string Title) : RoomNote;
}

/// <summary>
/// The room this device is in, and its player kept with everyone else's: Listen Together with
/// songs, Watch Together with videos (koda-cloud spec/v1/friends.md, "Rooms").
/// </summary>
/// <remarks>
/// Whoever hosts plays as ever, and says what plays on every change and every ten seconds.
/// Everyone else asks the client every second what to do to be with the host (<c>room_follow</c>)
/// and does it; their own buttons then go to the host instead of the player here
/// (<see cref="Takes"/>), when the host lets them. A follower can stop without leaving: a pause of
/// their own holds the player until they press play, which goes to where the room is by then.
/// </remarks>
internal sealed class CloudRoom(IRoomLink link, IRoomDeck songs, IRoomDeck films)
{
    /// <summary>A song or video of the room as its panel lists it.</summary>
    /// <param name="AddedBy">The account that added it; null for the host's own or when it isn't said.</param>
    internal sealed record Row(string Id, CloudItem Item, string? AddedBy);

    /// <param name="From">The account that sent it.</param>
    internal sealed record Reaction(int Id, string From, string Emoji, bool IsMine);

    private const int QueueSent = 50;
    /// <summary>A list played for everyone brings this many songs after the first.</summary>
    private const int PlayBrings = 10;
    /// <summary>Something starting is given this long before it is asked whether it is in step.</summary>
    private static readonly TimeSpan Settling = TimeSpan.FromSeconds(12);
    /// <summary>How long the host's word for something done here already may take.</summary>
    private static readonly TimeSpan AheadFor = TimeSpan.FromSeconds(4);

    /// <summary>The room, once this device is in it.</summary>
    public Room? Room { get; private set; }
    /// <summary>One this device asked to join and hasn't been let into yet.</summary>
    public Room? Joining { get; private set; }
    public RoomRole? Role { get; private set; }
    /// <summary>Paused here alone: the room plays on.</summary>
    public bool IsHeld { get; private set; }
    /// <summary>The YouTube id of what is on in the room but wouldn't play here.</summary>
    public string? Unplayable { get; private set; }
    /// <summary>The host's: a live stream is on, which a room can't share.</summary>
    public bool IsOnlyHere { get; private set; }
    /// <summary>Chat lines that came while the chat wasn't on screen.</summary>
    public int Unread { get; private set; }

    public bool IsFollowing => Role == RoomRole.Following;
    /// <summary>What this device may do to what everyone hears.</summary>
    public bool CanControl => Role == RoomRole.Hosting || Room?.CanControl == true;

    /// <summary>Anything a room's panel shows changed.</summary>
    public event Action? Changed;
    public event Action<RoomNote>? Noted;
    public event Action<Reaction>? Reacted;
    /// <summary>The room is on a video now, here too: for the app to bring its page up.</summary>
    public event Action<CloudItem>? Watching;
    /// <summary>
    /// The listener picked something that isn't the room's, which only its host may change: they
    /// say whether to leave for it. The title, and what to do when they do.
    /// </summary>
    public event Action<string, Action>? WayOut;

    /// <summary>Off for tests, which take each step themselves.</summary>
    internal bool RunsByItself { get; init; } = true;
    /// <summary>A clock that only goes forward.</summary>
    internal Func<TimeSpan> Clock { get; init; } = Monotonic;
    private static TimeSpan Monotonic() => Stopwatch.GetElapsedTime(0);

    /// <summary>The player the room is on.</summary>
    private IRoomDeck? _active;
    private CancellationTokenSource? _running, _saying;
    private bool _isStepping;
    /// <summary>What wouldn't play here is loaded once more, wherever the player still stands.</summary>
    private bool _loadsAgain;
    private RoomPace _pace = new();
    private TimeSpan _loadedAt = TimeSpan.MinValue;
    /// <summary>
    /// Set when the player here is ahead of the host's last word on purpose: it did at once what the
    /// listener asked the host for. Nothing is corrected until the host has spoken again.
    /// </summary>
    private (TimeSpan Since, long Version, bool? Plays)? _ahead;
    /// <summary>The room this device just left, while the state still names it.</summary>
    private string? _left;
    /// <summary>Who added each row of the host's queue, by row id.</summary>
    private readonly Dictionary<string, string> _addedBy = new(StringComparer.Ordinal);
    /// <summary>Everyone may control: the host's word, sent with every state.</summary>
    private bool _isOpenToAll;
    private HostSaid? _said;
    private int _reactions;
    private string _lastTitle = "";
    private bool _isChatOnScreen;

    /// <summary>
    /// How long a player takes to sound after a load or a jump, learned from where the last one
    /// landed and added to the next, for a client that doesn't do this itself.
    /// </summary>
    private readonly Dictionary<(bool Video, bool Load), double> _lead = [];
    private (bool Video, bool Load)? _learning;

    public bool IsChatOnScreen
    {
        get => _isChatOnScreen;
        set { _isChatOnScreen = value; if (value && Unread > 0) { Unread = 0; Changed?.Invoke(); } }
    }

    // MARK: The room

    /// <summary>The state's room, whenever the state is read.</summary>
    public void RoomChanged(Room? given)
    {
        // A room just left stays in the state until the server has heard: it is over here already.
        if (given?.Id != _left) _left = null;
        var present = _left is null ? given : null;
        // Not in it until the host let this device in: the players stay the listener's own till then.
        var now = present?.IsJoined == true ? present : null;
        var before = Room;
        if (before is null && now is null && Joining is null && present is null) return;
        Joining = present?.IsJoined == false ? present : null;
        Room = now;
        if (now is { Title.Length: > 0 }) _lastTitle = now.Title;
        RoomRole? role = now is null ? null : now.IsHosting ? RoomRole.Hosting : RoomRole.Following;
        if (role != Role || (now is not null && before?.Id != now.Id)) Enter(role);
        else if (role == RoomRole.Following && now!.Playback is var playback)
        {
            var playing = playback?.Current?.Item.Id;
            if (playing != before?.Playback?.Current?.Item.Id) Unplayable = null;
            if (playback?.Current is { } current && !Same(playback.Queue, before?.Playback?.Queue) && _active is { } deck && deck.Now?.Row.Item.Id == playing)
                deck.Arrange(new(current.Id, current.Item), Rows(playback.Queue));
        }
        Changed?.Invoke();
    }

    private static bool Same(IReadOnlyList<Room.Entry> a, IReadOnlyList<Room.Entry>? b) => b is not null && a.Select(e => e.Id).SequenceEqual(b.Select(e => e.Id));
    private static RoomRow[] Rows(IEnumerable<Room.Entry> entries) => [.. entries.Select(entry => new RoomRow(entry.Id, entry.Item))];

    private void Enter(RoomRole? role)
    {
        var was = Role;
        _running?.Cancel();
        _running = null;
        _saying?.Cancel();
        _addedBy.Clear();
        _ahead = null;
        _said = null;
        _pace = new();
        _learning = null;
        _loadedAt = TimeSpan.MinValue;
        IsHeld = IsOnlyHere = _loadsAgain = false;
        Unplayable = null;
        if (role != RoomRole.Hosting || was is null) _active = null;
        if (role is null || was is null) Unread = 0;
        Role = role;
        songs.SetRole(role);
        films.SetRole(role);
        if (role is null) return;
        if (role == RoomRole.Hosting)
        {
            _isOpenToAll = Room?.IsOpen ?? false;
            _active ??= Playing ?? (songs.Now is null && films.Now is not null ? films : songs);
        }
        if (RunsByItself) _ = role == RoomRole.Hosting ? Every(TimeSpan.FromSeconds(10), SayAsync) : Every(TimeSpan.FromSeconds(1), StepAsync);
    }

    private async Task Every(TimeSpan period, Func<Task> step)
    {
        var running = _running = new();
        try
        {
            while (!running.IsCancellationRequested)
            {
                // One step that failed isn't the end of keeping in step.
                try { await step(); }
                catch (Exception e) when (e is not OperationCanceledException) { Debug.WriteLine($"Koda Cloud: a step in the room failed: {e}"); }
                await Task.Delay(period, running.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>The player that sounds now, a video before a song.</summary>
    private IRoomDeck? Playing => films.Now?.IsPlaying == true ? films : songs.Now?.IsPlaying == true ? songs : null;

    /// <summary>Something happened; the state has it already.</summary>
    public void Happened(FriendsEvent happened)
    {
        switch (happened)
        {
            case FriendsEvent.RoomJoined: _left = null; break;
            case FriendsEvent.RoomChanged when IsFollowing && RunsByItself: _ = StepAsync(); break;
            case FriendsEvent.CommandReceived command: CarryOut(command.Command, command.From); break;
            case FriendsEvent.RoomReaction reaction: Show(reaction.Emoji, reaction.From, isMine: false); break;
            case FriendsEvent.RoomMessage message when !IsChatOnScreen && message.From != link.Me:
                Unread++;
                Changed?.Invoke();
                break;
            case FriendsEvent.RoomHost { IsHosting: true }: Noted?.Invoke(new RoomNote.NowHosting()); break;
            case FriendsEvent.RoomEnded { Reason: "full" }: Noted?.Invoke(new RoomNote.Full()); break;
            case FriendsEvent.RoomEnded { Reason: not "left" } ended: Noted?.Invoke(new RoomNote.Ended(_lastTitle, ended.Reason == "lost")); break;
            case FriendsEvent.RoomFull full: Noted?.Invoke(new RoomNote.TurnedAway(full.Name)); break;
        }
    }

    // MARK: Following

    /// <summary>Asks the client what keeps this player with the host, and does it.</summary>
    internal async Task StepAsync()
    {
        if (_isStepping) return;
        _isStepping = true;
        try
        {
            // Told to play, it is asked again at once: where from is the next answer.
            if (await StepOnceAsync()) await StepOnceAsync();
        }
        finally { _isStepping = false; }
    }

    /// <summary>One answer carried out. True when the next is worth asking for right away.</summary>
    private async Task<bool> StepOnceAsync()
    {
        if (!IsFollowing || IsHeld || Room is not { } room) return false;
        var current = room.Playback?.Current;
        if (Unplayable is not null && current?.Item.Id == Unplayable) return false;
        var deck = _active ?? (room.IsWatching ? films : songs);
        var asked = Clock();
        var now = deck.Now;
        if (_loadsAgain) now = null;
        else if (now is not null && deck.HasFailed && now.Row.Item.Id == current?.Item.Id)
        {
            Unplayable = now.Row.Item.Id;
            Changed?.Invoke();
            return false;
        }
        // Still starting: its position says nothing yet, and correcting it would only start it again.
        if (now is { IsStarting: true, IsPlaying: true } && _loadedAt != TimeSpan.MinValue && asked - _loadedAt < Settling) return false;
        // The host's next word is on its way.
        if (IsAhead) return false;
        _ahead = null;
        // Where the room is, while both play the same thing and it isn't over.
        double? expected = null;
        if (room.Playback is { IsPlaying: true } playback && now is { IsPlaying: true, IsStarting: false } && now.Row.Item.Id == current?.Item.Id)
        {
            var there = playback.Position(link.ServerNow);
            if (current.Item.DurationMs is not > 0 || there < current.Item.DurationMs / 1000.0 - 1) expected = there;
        }
        Learn(expected - now?.Position);
        var answer = await link.AskAsync("room_follow", new()
        {
            ["position_ms"] = (long)((now?.Position ?? 0) * 1000), ["playing"] = now?.IsPlaying ?? false, ["item_id"] = now?.Row.Item.Id,
            ["leads"] = link.ClientLeads, ["now_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        });
        // Left, or paused here, while it was asked.
        if (answer is null || !IsFollowing || IsHeld || Room?.Id != room.Id) return false;
        // The client waits a few seconds before it says to load the same thing twice: asked until it does.
        if (answer.Text("do") == "load") _loadsAgain = false;
        if (_active is null && now is not null) _active = deck;
        // The answer is for the moment it was asked.
        var late = (Clock() - asked).TotalSeconds;
        switch (_pace.Adjust(RoomStep.Read(answer)))
        {
            case RoomStep.SetRate rate:
                deck.SetRate(rate.Rate);
                break;
            case RoomStep.Seek seek:
                // It loads again there: judged meanwhile, it would only be told to jump once more.
                _loadedAt = Clock();
                deck.Seek(seek.Position + (now?.IsPlaying == true ? late + Lead(deck, load: false) : 0));
                break;
            case RoomStep.Play:
                _loadedAt = Clock();
                deck.SetPlaying(true);
                return true;
            case RoomStep.Pause or RoomStep.Stop:
                deck.SetPlaying(false);
                break;
            case RoomStep.Load load:
                LoadItem(load.Item, load.Position, load.Playing, late);
                break;
        }
        return false;
    }

    private double Lead(IRoomDeck deck, bool load)
    {
        if (link.ClientLeads) return 0;
        _learning = (deck.IsVideo, load);
        return _lead.GetValueOrDefault((deck.IsVideo, load));
    }

    /// <summary>The first look at a player that sounds again after a jump says how far short it fell.</summary>
    private void Learn(double? behind)
    {
        if (_learning is not { } kind || behind is not { } gap) return;
        _learning = null;
        // Further off than this it wasn't slow to start, the room moved.
        if (Math.Abs(gap) < 6) _lead[kind] = Math.Clamp(_lead.GetValueOrDefault(kind) + gap, 0, 5);
    }

    private void LoadItem(CloudItem item, double position, bool playing, double late)
    {
        var target = item.Kind == "video" ? films : songs;
        var row = new RoomRow(Convert.ToHexStringLower(Guid.NewGuid().ToByteArray(bigEndian: true)), item);
        IReadOnlyList<Room.Entry> next = Room?.Playback?.Queue ?? [];
        if (Room?.Playback?.Current is { } current && current.Item.Id == item.Id) row = new(current.Id, current.Item);
        else if (next.FirstOrDefault(entry => entry.Item.Id == item.Id) is { } queued)
        {
            row = new(queued.Id, queued.Item);
            next = [.. next.SkipWhile(entry => entry != queued).Skip(1)];
        }
        var switched = _active != target;
        if (switched) _active?.SetPlaying(false);
        // Set first: a video starting pauses the songs, which isn't the listener's doing.
        _active = target;
        _loadedAt = Clock();
        var ahead = playing ? late + Lead(target, load: true) : 0;
        target.Load(row, Rows(next), position + ahead, playing);
        if (target.IsVideo && switched) Watching?.Invoke(item);
        Changed?.Invoke();
    }

    /// <summary>The player stopped without the room or a button here asking, as when the sleep timer runs out: the room goes on without it.</summary>
    public void StoppedHere(bool video)
    {
        if (!IsFollowing || IsHeld || _active is null || _active.IsVideo != video) return;
        IsHeld = true;
        Changed?.Invoke();
    }

    /// <summary>Pauses this device alone, whoever may control.</summary>
    public void PauseHere()
    {
        if (!IsFollowing || IsHeld) return;
        IsHeld = true;
        _active?.SetPlaying(false);
        Changed?.Invoke();
    }

    /// <summary>Back into step: what the room plays, where it is by now. Also tries once more what wouldn't play here.</summary>
    public void Rejoin()
    {
        if (!IsFollowing) return;
        IsHeld = false;
        Unplayable = null;
        _loadsAgain = _active?.HasFailed == true;
        _loadedAt = TimeSpan.MinValue;
        Changed?.Invoke();
        if (RunsByItself) _ = StepAsync();
    }

    // MARK: A follower's buttons

    /// <summary>What was asked of a player here while it follows; true when it was dealt with in the room.</summary>
    public bool Takes(RoomAsk ask, bool video)
    {
        if (!IsFollowing) return false;
        var deck = video ? films : songs;
        switch (ask)
        {
            case RoomAsk.Start start: return StartInstead(start);
            case RoomAsk.Enqueue add:
                return Control(() =>
                {
                    // Play Next goes in backwards, so several land in their order.
                    var sent = add.Items.Take(QueueSent).ToArray();
                    if (add.PlayNext) Array.Reverse(sent);
                    foreach (var item in sent) Command(new RoomCommand.Add(item, add.PlayNext));
                    if (add.Items.Count > 0) Noted?.Invoke(new RoomNote.Added(add.Items[0].Title));
                });
            case RoomAsk.Replace:
                Leave();
                return false;
        }
        if (!IsOn(deck))
        {
            // Play on the other player means that, not the room's: without this the room would take
            // the sound back within a second. The room goes on, and Play on its own player rejoins.
            if (ask is RoomAsk.Play && deck.Now is not null) PauseHere();
            return false;
        }
        switch (ask)
        {
            case RoomAsk.Play: return Play();
            case RoomAsk.Pause: return Pause();
            case RoomAsk.Next: return Control(() => Command(new RoomCommand.Next()));
            case RoomAsk.Previous: return Control(() => Command(new RoomCommand.Previous()));
            case RoomAsk.Seek seek:
                return Control(() =>
                {
                    var target = Math.Max(0, seek.Position);
                    Command(new RoomCommand.Seek((long)(target * 1000)));
                    if (IsHeld) return;
                    GoAhead();
                    _loadedAt = Clock();
                    _active?.Seek(target);
                });
            case RoomAsk.Jump jump: return JumpTo(jump.Row);
            case RoomAsk.Remove remove: return Control(() => { foreach (var row in remove.Rows) Command(new RoomCommand.Remove(row)); });
            case RoomAsk.Move move: return Control(() => Command(new RoomCommand.Move(move.Row, Math.Max(0, move.To))));
            case RoomAsk.HostOnly:
                Noted?.Invoke(new RoomNote.HostOnly(Room?.HostName));
                return true;
            case RoomAsk.Close:
                // Closed here; the room is watched on without it.
                if (!IsHeld) { IsHeld = true; Changed?.Invoke(); }
                return false;
            default: return false;
        }
    }

    /// <summary>The room is on <paramref name="deck"/>, or will be once something plays.</summary>
    private bool IsOn(IRoomDeck deck) => (_active ?? (Room?.IsWatching == true ? films : songs)) == deck;

    private bool Play()
    {
        if (IsHeld || Unplayable is not null) Rejoin();
        else if (!WillPlay)
            Control(() =>
            {
                Command(new RoomCommand.Play());
                GoAhead(plays: true);
                _active?.SetPlaying(true);
            });
        return true;
    }

    private bool Pause()
    {
        if (IsHeld) return true;
        // Not theirs to pause for everyone: it pauses here.
        if (!CanControl) { PauseHere(); return true; }
        Command(new RoomCommand.Pause());
        GoAhead(plays: false);
        _active?.SetPlaying(false);
        return true;
    }

    private bool JumpTo(string row) => Control(() =>
    {
        Command(new RoomCommand.Move(row, 0));
        Command(new RoomCommand.Next());
    });

    /// <summary>Something else altogether: for everyone when that is allowed, else once out of the room.</summary>
    private bool StartInstead(RoomAsk.Start start)
    {
        if (start.Items.Count == 0) return false;
        if (!CanControl)
        {
            WayOut?.Invoke(start.Items[0].Title, () => { Leave(); start.Go(); });
            return true;
        }
        // Paused here before: what they pick themselves they mean to hear.
        if (IsHeld || Unplayable is not null)
        {
            IsHeld = false;
            Unplayable = null;
            GoAhead();
        }
        Command(new RoomCommand.PlayItem(start.Items[0]));
        foreach (var item in start.Items.Skip(1).Take(PlayBrings).Reverse()) Command(new RoomCommand.Add(item, PlayNext: true));
        return true;
    }

    /// <summary>
    /// Runs <paramref name="act"/> when this device may control the room, else says whose it is.
    /// True either way: the player here doesn't do it by itself.
    /// </summary>
    private bool Control(Action act)
    {
        if (CanControl) act(); else Noted?.Invoke(new RoomNote.HostOnly(Room?.HostName));
        return true;
    }

    /// <param name="plays">What was just asked for, which the room's state doesn't say yet.</param>
    private void GoAhead(bool? plays = null) => _ahead = (Clock(), Room?.Playback?.Version ?? -1, plays ?? (IsAhead ? _ahead?.Plays : null));

    /// <summary>The host hasn't answered what was asked here last.</summary>
    private bool IsAhead => _ahead is { } ahead && (Room?.Playback?.Version ?? -1) == ahead.Version && Clock() - ahead.Since < AheadFor;

    /// <summary>Whether the room plays, or will once the host hears what was asked here.</summary>
    private bool WillPlay => (IsAhead ? _ahead?.Plays : null) ?? Room?.Playback?.IsPlaying ?? false;

    private void Command(RoomCommand command) => link.Send("room_command", command.Params());

    // MARK: Hosting

    private sealed record HostSaid(RoomRow? Current, string Queue, bool IsPlaying, double Position, TimeSpan At)
    {
        public bool Covers(HostSaid other) => Current?.Id == other.Current?.Id && Queue == other.Queue && IsPlaying == other.IsPlaying
            && Math.Abs(Position + (IsPlaying ? (other.At - At).TotalSeconds : 0) - other.Position) < 0.4;
    }

    /// <summary>What plays here changed: the room hears of it after a short pause, once for a burst.</summary>
    public void PlayingChanged()
    {
        if (Role != RoomRole.Hosting) return;
        // The one that plays is the room's; a paused one only while nothing else took over.
        if (films.IsLive) _active = films;
        else if (Playing is { } playing) _active = playing;
        if (_said?.Covers(WhatPlays()) == true) return;
        SaySoon();
        Changed?.Invoke();
    }

    private async void SaySoon()
    {
        if (!RunsByItself) return;
        _saying?.Cancel();
        var saying = _saying = new();
        try { await Task.Delay(200, saying.Token); await SayAsync(); }
        catch (OperationCanceledException) { }
    }

    private HostSaid WhatPlays()
    {
        var now = _active?.Now;
        var queue = now is null ? "" : string.Join(' ', _active!.Upcoming(QueueSent).Select(row => row.Id));
        // Everyone waits while it loads here, and then starts together.
        return new(now?.Row, queue, now is { IsPlaying: true, IsStarting: false }, now?.Position ?? 0, Clock());
    }

    /// <summary>What plays here, for everyone in the room (<c>room_state</c>).</summary>
    internal async Task SayAsync()
    {
        if (Role != RoomRole.Hosting) return;
        var now = WhatPlays();
        var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _said = now;
        var onlyHere = _active == films && films.IsLive;
        if (IsOnlyHere != onlyHere) { IsOnlyHere = onlyHere; Changed?.Invoke(); }
        await link.SayAsync("room_state", new()
        {
            ["current"] = now.Current is { } current ? Write(current) : null,
            ["queue"] = new JsonArray([.. now.Current is null ? [] : _active!.Upcoming(QueueSent).Select(row => (JsonNode?)Write(row))]),
            ["position_ms"] = (long)(Math.Max(0, now.Position) * 1000), ["playing"] = now.IsPlaying, ["rate_permille"] = 1000,
            ["open_control"] = _isOpenToAll, ["now_ms"] = at,
        });
    }

    private JsonObject Write(RoomRow row) => new() { ["occurrence_id"] = row.Id, ["item"] = row.Item.Write(), ["added_by"] = _addedBy.GetValueOrDefault(row.Id) };

    /// <summary>Someone in the room pressed a button: it is done here, where it plays for everyone.</summary>
    private void CarryOut(RoomCommand command, string from)
    {
        if (Role != RoomRole.Hosting) return;
        var deck = _active ?? songs;
        switch (command)
        {
            case RoomCommand.Play: deck.Press(play: true); break;
            case RoomCommand.Pause: deck.Press(play: false); break;
            case RoomCommand.Next: deck.Skip(forward: true); break;
            case RoomCommand.Previous: deck.Skip(forward: false); break;
            case RoomCommand.Seek seek: deck.Jump(seek.PositionMs / 1000.0); break;
            case RoomCommand.Add add: if (deck.Add(add.Item, add.PlayNext) is { } added) _addedBy[added] = from; break;
            case RoomCommand.Move move: deck.Move(move.Entry, move.To); break;
            case RoomCommand.Remove remove: deck.Remove(remove.Entry); break;
            case RoomCommand.PlayItem play:
                var target = play.Item.Kind == "video" ? films : songs;
                if (target != deck) deck.Press(play: false);
                _active = target;
                if (target.PlayNow(play.Item) is { } row) _addedBy[row] = from;
                if (target.IsVideo) Watching?.Invoke(play.Item);
                break;
        }
        SaySoon();
        Changed?.Invoke();
    }

    /// <summary>Whether everyone in the room may control it; the host's to say.</summary>
    public void SetOpenToAll(bool open)
    {
        _isOpenToAll = open;
        _ = SayAsync();
    }

    // MARK: The queue, in the room's own panel

    /// <summary>What is on: the host's own player's word, so its panel never waits for the server.</summary>
    public Row? OnNow
    {
        get
        {
            if (Role == RoomRole.Hosting) return _active?.Now?.Row is { } row ? new(row.Id, row.Item, _addedBy.GetValueOrDefault(row.Id)) : null;
            return Room?.Playback?.Current is { } current ? new(current.Id, current.Item, current.AddedBy) : null;
        }
    }

    public IReadOnlyList<Row> UpNext => Role == RoomRole.Hosting
        ? [.. (_active?.Upcoming(QueueSent) ?? []).Select(row => new Row(row.Id, row.Item, _addedBy.GetValueOrDefault(row.Id)))]
        : [.. (Room?.Playback?.Queue ?? []).Select(entry => new Row(entry.Id, entry.Item, entry.AddedBy))];

    public void PlayNow(Row row) { if (Role == RoomRole.Hosting) _active?.Start(row.Id); else JumpTo(row.Id); }

    public void Remove(Row row) { if (Role == RoomRole.Hosting) _active?.Remove(row.Id); else Control(() => Command(new RoomCommand.Remove(row.Id))); }

    /// <param name="index">Where it is once moved.</param>
    public void Move(Row row, int index)
    {
        if (Role == RoomRole.Hosting) _active?.Move(row.Id, index);
        else Control(() => Command(new RoomCommand.Move(row.Id, Math.Max(0, index))));
    }

    // MARK: Being in one

    public void React(string emoji)
    {
        Show(emoji, link.Me, isMine: true);
        link.Send("room_react", new() { ["emoji"] = emoji });
    }

    private void Show(string emoji, string from, bool isMine) => Reacted?.Invoke(new(++_reactions, from, emoji, isMine));

    /// <summary>
    /// Leaves the room, or ends it for everyone when this device hosts it and says so. Out here at
    /// once, whatever the server hears and when; what plays plays on.
    /// </summary>
    public void Leave(bool endingForAll = false)
    {
        if ((Room ?? Joining) is not { } leaving) return;
        _left = leaving.Id;
        Room = Joining = null;
        Enter(null);
        Changed?.Invoke();
        link.Send(endingForAll ? "room_end" : "room_leave");
    }
}
