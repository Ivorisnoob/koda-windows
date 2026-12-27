using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Koda.Core;
using Koda.Core.Cloud;

/// <summary>
/// Friends between two accounts, each with the real client, the real live connection and the app's
/// own room logic, over a server on this machine. Only the players are pretend: they keep time and
/// take a while to start, as real ones do.
/// </summary>
internal static class FriendsScenario
{
    internal static void Run(string server, string scratch, CancellationToken ct) => SingleThread.Run(async () =>
    {
        await using var mia = await Device.OpenAsync(server, Path.Combine(scratch, "mia"), "Mia Lind", ct);
        await using var tom = await Device.OpenAsync(server, Path.Combine(scratch, "tom"), "Tom", ct);

        // Becoming friends: a link, used once.
        await mia.Do("set_profile", new() { ["name"] = "Mia Lind", ["bio"] = "Mostly shoegaze" });
        await tom.Do("set_profile", new() { ["name"] = "Tom" });
        var invite = await mia.Do("create_invite", null, e => e is FriendsEvent.InviteReady);
        var link = invite.Text("link")!;
        Check(FriendsText.ServerOf(link) == server, "an invite link names the server it is for");
        Check((await tom.Friends.PerformAsync("add_by_link", new() { ["link"] = "koda-cloud://invite?s=nonsense", ["note"] = "" })).Code == "bad_link", "a broken link is refused in words");
        await tom.Do("add_by_link", new() { ["link"] = link, ["note"] = "It's Tom" }, e => e is FriendsEvent.FriendAdded);
        await Until(() => mia.State.Friends.Count == 1 && tom.State.Friends.Count == 1, "both are friends through one link", ct);
        await Until(() => tom.State.Friends[0].Name == "Mia Lind" && tom.State.Friends[0].Bio == "Mostly shoegaze" && mia.State.Friends[0].Name == "Tom", "cards reach each other", ct);
        string miaId = mia.State.Me.Account, tomId = tom.State.Me.Account;
        var used = await tom.Friends.PerformAsync("add_by_link", new() { ["link"] = link, ["note"] = "" }, e => e is FriendsEvent.FriendAdded);
        Check(used is { IsRefused: true, Problem.Length: > 0 }, "a used link is refused in words");

        var digits = (await mia.Friends.AskAsync("safety_code", new() { ["account_id"] = tomId }))?.Text("digits");
        Check(digits is { Length: 60 } && digits == (await tom.Friends.AskAsync("safety_code", new() { ["account_id"] = miaId }))?.Text("digits"), "both see the same safety code");

        // What plays, only once it is shared.
        mia.Songs.Play("one", 200);
        await Task.Delay(1500, ct);
        Check(tom.State.Friends[0].Activity?.Playing is null, "nobody sees what plays until it is shared");
        await mia.Do("set_sharing", new() { ["account_id"] = tomId, ["share"] = true });
        await Until(() => tom.State.Friends[0].Activity?.Playing?.Item.Id == "one", "a friend sees what plays once it is shared", ct);
        mia.IsPrivate = true;
        mia.Friends.PlayingChanged();
        await Until(() => tom.State.Friends[0].Activity?.Playing is null, "paused listening history hides it again", ct);
        mia.IsPrivate = false;

        // Something sent.
        await tom.Do("send_item", new() { ["to"] = new JsonArray(miaId), ["item"] = Item("album1", "album").Write(), ["note"] = "Track four!" });
        await Until(() => mia.State.Unseen == 1 && mia.State.Received[0] is { Note: "Track four!", Item.Kind: "album", Name: "Tom" }, "an album arrives with its note", ct);
        await mia.Do("seen_item", new() { ["letter_id"] = mia.State.Received[0].Id });
        await Until(() => mia.State.Unseen == 0, "it counts as seen", ct);

        await Room(mia, tom, tomId, miaId, ct);
        await Playlist(mia, tom, tomId, miaId, ct);
        await Blend(mia, tom, tomId, miaId, ct);

        // What is known of friends outlives the app.
        var folder = tom.Folder;
        var secrets = tom.Secrets;
        await tom.DisposeAsync();
        await using (var again = await Device.ReopenAsync(folder, secrets, ct))
        {
            await Until(() => again.State.IsReady, "friends open again from what this device kept", ct);
            Check(again.State.Friends.Count == 1 && again.State.Playlists.Count == 1 && again.State.Me.Name == "Tom", "with the same friends and playlists");
            await again.Do("remove_friend", new() { ["account_id"] = miaId, ["block"] = false });
            await Until(() => again.State.Friends.Count == 0 && mia.State.Friends.Count == 0, "removing a friend ends it for both", ct);
            await again.Account.DisconnectAsync(ct);
            await Until(() => !File.Exists(Path.Combine(folder, "cloud-friends.json")) && !again.Friends.IsOpen && again.State.Friends.Count == 0, "leaving the account takes friends off this device", ct);
        }
        await mia.Account.DeleteCloudAccountAsync(ct);
    });

    private static async Task Room(Device mia, Device tom, string tomId, string miaId, CancellationToken ct)
    {
        mia.Songs.Queue.Add(new(Pretend.NewRow(), Item("two")));
        mia.Songs.Queue.Add(new(Pretend.NewRow(), Item("three")));
        await mia.Do("room_start", new() { ["title"] = "Friday", ["item"] = Item("one").Write(), ["invite"] = new JsonArray(tomId), ["open_control"] = true });
        await Until(() => mia.Friends.Room.Role == RoomRole.Hosting, "a room starts with its host in it", ct);
        await Until(() => tom.State.RoomInvites.Count == 1, "the invitation arrives", ct);
        tom.Songs.Play("something else", 200);
        await tom.Do("room_answer", new() { ["room"] = tom.State.RoomInvites[0].Id, ["join"] = true }, e => e is FriendsEvent.RoomJoined);
        await Until(() => tom.Friends.Room.Role == RoomRole.Following && tom.Songs.Now?.Row.Item.Id == "one", "joining plays the room's song", ct);
        await Until(() => tom.Songs.Queue.Select(r => r.Item.Id).SequenceEqual(["two", "three"]), "with what comes next", ct);
        await Until(() => Math.Abs(mia.Songs.Position - tom.Songs.Position) < 0.15 && tom.Songs.Now!.IsPlaying, "and both hear the same moment", ct, 40);

        // The member's buttons work on everyone.
        Check(tom.Friends.Room.Takes(new RoomAsk.Next(), false), "a member's Next is asked of the room");
        await Until(() => mia.Songs.Now?.Row.Item.Id == "two" && tom.Songs.Now?.Row.Item.Id == "two", "and moves everyone on", ct);
        var before = tom.Songs.Loads;
        await Until(() => !tom.Songs.Now!.IsStarting && Math.Abs(mia.Songs.Position - tom.Songs.Position) < 0.15, "still level after the change", ct, 60);
        Check(tom.Songs.Loads - before <= 1 && tom.Songs.Seeks <= 2, "without jumping about to get there");
        tom.Friends.Room.Takes(new RoomAsk.Enqueue([Item("added")], PlayNext: true), false);
        await Until(() => tom.Friends.Room.UpNext.FirstOrDefault() is { Item.Id: "added" } row && row.AddedBy == tomId, "a song a member adds shows who added it", ct);
        tom.Friends.Room.Takes(new RoomAsk.Pause(), false);
        await Until(() => mia.Songs.Now is { IsPlaying: false }, "a member's Pause pauses everyone", ct);
        await Task.Delay(2500, ct);
        Check(tom.Songs.Now is { IsPlaying: false }, "and stays paused");
        tom.Friends.Room.Takes(new RoomAsk.Play(), false);
        await Until(() => mia.Songs.Now is { IsPlaying: true } && tom.Songs.Now is { IsPlaying: true }, "Play starts everyone again", ct);
        tom.Friends.Room.Takes(new RoomAsk.Seek(120), false);
        await Until(() => mia.Songs.Position is > 118 and < 135 && tom.Songs.Position is > 118 and < 140, "a jump takes everyone along", ct);

        // Chat and reactions.
        List<string> reactions = [];
        mia.Friends.Room.Reacted += r => { if (!r.IsMine) reactions.Add(r.Emoji); };
        tom.Friends.Room.React("🔥");
        await tom.Do("room_chat", new() { ["text"] = "this part!" });
        await Until(() => reactions.Contains("🔥") && mia.State.Room!.Chat.Any(line => line.Text == "this part!" && line.From == tomId) && mia.Friends.Room.Unread == 1,
            "chat and reactions arrive", ct);

        // Only the host, now.
        mia.Friends.Room.SetOpenToAll(false);
        await Until(() => !tom.Friends.Room.CanControl, "the host takes the controls back", ct);
        tom.Friends.Room.Takes(new RoomAsk.Pause(), false);
        await Task.Delay(1500, ct);
        Check(tom.Friends.Room.IsHeld && mia.Songs.Now!.IsPlaying, "a member then pauses only for themselves");
        tom.Friends.Room.Takes(new RoomAsk.Play(), false);
        await Until(() => tom.Songs.Now!.IsPlaying && Math.Abs(mia.Songs.Position - tom.Songs.Position) < 0.3, "and comes back to where everyone is", ct, 40);

        // A video for everyone.
        mia.Songs.SetPlaying(false);
        mia.Films.Play("vid", 600);
        await Until(() => tom.Films.Now?.Row.Item.Id == "vid" && tom.Songs.Now is { IsPlaying: false }, "a video the host starts is watched by everyone", ct);
        mia.Films.SetPlaying(false);
        mia.Songs.SetPlaying(true);
        await Until(() => tom.Songs.Now is { IsPlaying: true } && tom.Films.Now is { IsPlaying: false }, "and songs again after it", ct);

        // Someone else hosts, then the room ends.
        await mia.Do("room_give_host", new() { ["account_id"] = tomId });
        await Until(() => tom.Friends.Room.Role == RoomRole.Hosting && mia.Friends.Room.Role == RoomRole.Following, "the host hands the room over", ct);
        tom.Songs.Play("tomsong", 200);
        await Until(() => mia.Songs.Now is { Row.Item.Id: "tomsong", IsPlaying: true }, "and the new host's song is everyone's", ct);
        List<RoomNote> notes = [];
        mia.Friends.Room.Noted += notes.Add;
        tom.Friends.Room.Leave(endingForAll: true);
        await Until(() => mia.Friends.Room.Role is null && mia.State.Room is null && notes.OfType<RoomNote.Ended>().Any(), "ending it ends it for everyone", ct);
        Check(mia.Songs.Now!.IsPlaying, "what plays goes on for the one left behind");
        Check(tom.Songs.Now!.IsPlaying, "and for the one who ended it");
    }

    private static async Task Playlist(Device mia, Device tom, string tomId, string miaId, CancellationToken ct)
    {
        var made = await mia.Do("playlist_create", new()
        {
            ["name"] = "Road Trip", ["summary"] = "", ["songs"] = SharedPlaylistSongs.Write([Song("a"), Song("b"), Song("c")]), ["invite"] = new JsonArray(tomId),
        });
        var id = made.Text("playlist")!;
        await Until(() => tom.State.PlaylistInvites.Count == 1, "a shared playlist's invitation arrives", ct);
        await tom.Do("playlist_answer", new() { ["playlist"] = id, ["join"] = true });
        async Task<SharedPlaylistSongs> Read(Device device) => new(await device.Friends.AskAsync("playlist_get", new() { ["playlist"] = id }) ?? new());
        async Task<string> Songs(Device device) => string.Concat((await Read(device)).Songs.Select(s => s.Id));
        await UntilAsync(async () => await Songs(tom) == "abc", "with its songs", ct);
        // Both at once: neither edit undoes the other.
        await Task.WhenAll(tom.Friends.EditAsync(id, new SharedPlaylistEdit.Add([Song("t")], tomId)),
            mia.Friends.EditAsync(id, new SharedPlaylistEdit.Remove(["b#0"]), new SharedPlaylistEdit.Move(["c#0"], "a#0")));
        await UntilAsync(async () => await Songs(tom) is var t && t == await Songs(mia) && t.Order().SequenceEqual("act") && t.IndexOf('c') < t.IndexOf('a'), "edits made at once both stay", ct);
        Check((await Read(mia)).Rows.Single(r => r.Song.Id == "t").AddedBy == tomId, "and a song says who added it");
        Check((await tom.Friends.PerformAsync("playlist_remove_member", new() { ["playlist"] = id, ["account_id"] = miaId })).Code == "not_owner", "only its owner may take someone out");
    }

    private static async Task Blend(Device mia, Device tom, string tomId, string miaId, CancellationToken ct)
    {
        foreach (var id in new[] { "both", "both", "mine" }) mia.Plays.Add(PlayEvent.New(Song(id), DateTimeOffset.UtcNow.AddDays(-2)));
        foreach (var id in new[] { "both", "theirs" }) tom.Plays.Add(PlayEvent.New(Song(id), DateTimeOffset.UtcNow.AddDays(-3)));
        await mia.Do("blend_start", new() { ["account_id"] = tomId });
        await Until(() => tom.State.BlendInvites.Count == 1, "a blend's invitation arrives", ct);
        await tom.Do("blend_answer", new() { ["blend"] = tom.State.BlendInvites[0].Id, ["join"] = true });
        await Until(() => mia.State.Blends is [{ IsReady: true }] && tom.State.Blends is [{ IsReady: true }], "a blend is made from what both play", ct);
        var blend = mia.State.Blends[0];
        Check(blend.Songs.Any(s => s is { Item.Id: "both", From: BlendPart.Both }) && blend.Songs.Any(s => s is { Item.Id: "theirs", From: BlendPart.Them }) && blend.MatchPercent > 0,
            "it says whose each song is and how much they share");
        await tom.Do("blend_end", new() { ["blend"] = blend.Id });
        await Until(() => mia.State.Blends.Count == 0, "and ends for both", ct);
    }

    private static CloudItem Item(string id, string kind = "song") => new(kind, id.Replace(' ', '_'), id, "Smoke artist", null, 200_000);
    private static Song Song(string id) => new(id, id, "Smoke artist", [], null, 200, null, false, null);

    private static void Check(bool condition, string text)
    {
        if (!condition) throw new InvalidOperationException("FAILED: " + text);
        Console.WriteLine("PASS: " + text);
    }

    private static Task Until(Func<bool> condition, string text, CancellationToken ct, int seconds = 20) => UntilAsync(() => Task.FromResult(condition()), text, ct, seconds);

    private static async Task UntilAsync(Func<Task<bool>> condition, string text, CancellationToken ct, int seconds = 20)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            if (watch.Elapsed.TotalSeconds > seconds) throw new InvalidOperationException("TIMED OUT: " + text);
            await Task.Delay(50, ct);
        }
        Console.WriteLine($"PASS: {text} ({watch.Elapsed.TotalSeconds:0.0} s)");
    }

    /// <summary>One PC of one account, wired as the app wires it.</summary>
    private sealed class Device : IFriendsHost, IAsyncDisposable
    {
        public CloudAccount Account { get; }
        public CloudFriends Friends { get; }
        public Pretend Songs { get; } = new(video: false);
        public Pretend Films { get; } = new(video: true);
        public List<PlayEvent> Plays { get; } = [];
        public string Folder { get; }
        public MemorySecrets Secrets { get; }
        public bool IsPrivate { get; set; }
        public FriendsState State => Friends.State;
        private readonly CloudLive _live;
        private readonly CancellationTokenSource _stop = new();
        private readonly Library _library;
        private readonly SynchronizationContext _thread = SynchronizationContext.Current!;
        private Task? _running;

        private Device(string folder, MemorySecrets secrets)
        {
            Folder = folder;
            Secrets = secrets;
            Directory.CreateDirectory(folder);
            _library = new(folder);
            Account = new(folder, secrets);
            Friends = new(Account, this, Songs, Films);
            _live = new(Account, (frame, _) => Friends.FrameAsync(frame));
            Songs.Changed = Films.Changed = Friends.PlayingChanged;
        }

        public static async Task<Device> OpenAsync(string server, string folder, string name, CancellationToken ct)
        {
            var device = new Device(folder, new());
            await device.Account.CreateAsync(server, name + "'s PC", ct);
            return await device.StartAsync(ct);
        }

        public static async Task<Device> ReopenAsync(string folder, MemorySecrets secrets, CancellationToken ct)
        {
            var device = new Device(folder, secrets);
            await device.Account.OpenAsync(ct);
            return await device.StartAsync(ct);
        }

        private async Task<Device> StartAsync(CancellationToken ct)
        {
            await Friends.OpenAsync();
            await Account.SyncLibraryPreviewAsync(_library, ct);
            await Friends.OpenAsync();
            _running = _live.RunAsync(_stop.Token);
            await Until(() => Friends.IsReady && _live.IsConnected, "friends open", ct);
            return this;
        }

        /// <summary>An action that has to work.</summary>
        public async Task<JsonObject> Do(string action, JsonObject? args, Func<FriendsEvent, bool>? ends = null)
        {
            var outcome = await Friends.PerformAsync(action, args, ends);
            if (!outcome.IsDone) throw new InvalidOperationException($"{action}: {outcome.Kind} {outcome.Code} {outcome.Problem}");
            return outcome.Answer;
        }

        public JsonObject? Presence(long serverNow)
        {
            var deck = Films.Now is { IsPlaying: true } ? Films : Songs;
            return deck.Now is not { } now ? null : new()
            {
                ["kind"] = "presence", ["mode"] = deck.IsVideo ? "video" : "music", ["item"] = now.Row.Item.Write(), ["position_ms"] = (long)(now.Position * 1000),
                ["at_server_ms"] = serverNow, ["playing"] = now.IsPlaying, ["rate_permille"] = 1000, ["queue_length"] = 0, ["volume_percent"] = 0,
            };
        }

        public IReadOnlyList<PlayEvent> RecentPlays(int count) => [.. Plays.Take(count)];
        public IReadOnlyList<PlayEvent> AllPlays() => Plays;
        public bool IsHidden(Song song) => false;
        public void Send(IReadOnlyList<byte[]> frames) => _live.Pass(frames);
        public async void SyncSoon()
        {
            try { await Account.SyncLibraryPreviewAsync(_library, _stop.Token); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or CloudException) { }
        }

        public async ValueTask DisposeAsync()
        {
            if (_stop.IsCancellationRequested) return;
            _stop.Cancel();
            if (_running is not null) await _running;
            Friends.Dispose();
            await Account.DisposeAsync();
        }
    }

    /// <summary>A player that keeps time: it takes 0.9 s to sound after a load or a jump, and plays at the rate it is told.</summary>
    private sealed class Pretend(bool video) : IRoomDeck
    {
        private static readonly TimeSpan StartsIn = TimeSpan.FromSeconds(0.9);
        private RoomRow? _row;
        private double _from, _rate = 1;
        private bool _plays;
        private long _soundsAt;
        public List<RoomRow> Queue { get; private set; } = [];
        public int Loads { get; private set; }
        public int Seeks { get; private set; }

        public static string NewRow() => Guid.NewGuid().ToString("N");
        private bool IsStarting => _plays && Stopwatch.GetTimestamp() < _soundsAt;
        public double Position => _from + (_plays && !IsStarting ? Stopwatch.GetElapsedTime(_soundsAt).TotalSeconds * _rate : 0);

        private void At(double position, bool plays, bool starts)
        {
            _from = position;
            _plays = plays;
            _soundsAt = Stopwatch.GetTimestamp() + (starts ? (long)(StartsIn.TotalSeconds * Stopwatch.Frequency) : 0);
            Say(starts);
        }

        /// <summary>Told of every change, and once more when it sounds.</summary>
        public Action Changed { get; set; } = () => { };
        private async void Say(bool starts)
        {
            Changed();
            if (!starts) return;
            await Task.Delay(StartsIn + TimeSpan.FromMilliseconds(50));
            Changed();
        }

        public void Play(string id, int seconds) { _row = new(NewRow(), Item(id, video ? "video" : "song") with { DurationMs = seconds * 1000 }); _rate = 1; At(0, true, true); }

        public bool IsVideo => video;
        public RoomNow? Now => _row is null ? null : new(_row, Position, _plays, IsStarting);
        public bool HasFailed => false;
        public bool IsLive => false;
        public IReadOnlyList<RoomRow> Upcoming(int limit) => [.. Queue.Take(limit)];
        public void SetRole(RoomRole? role) { if (role is null) SetRate(1); }
        public void Load(RoomRow row, IReadOnlyList<RoomRow> next, double position, bool playing) { Loads++; _row = row; Queue = [.. next]; _rate = 1; At(position, playing, true); }
        public void Arrange(RoomRow current, IReadOnlyList<RoomRow> next) => Queue = [.. next];
        public void SetPlaying(bool playing) { if (_plays != playing) At(Position, playing, false); }
        public void Seek(double position) { Seeks++; At(position, _plays, true); }
        public void SetRate(double rate) { if (IsStarting) return; At(Position, _plays, false); _rate = rate; }
        public void Press(bool play) => SetPlaying(play);
        public void Skip(bool forward) { if (Queue.Count == 0) return; _row = Queue[0]; Queue.RemoveAt(0); At(0, true, true); }
        public void Jump(double position) => At(position, _plays, true);
        public string? Add(CloudItem item, bool playNext) { var row = new RoomRow(NewRow(), item); Queue.Insert(playNext ? 0 : Queue.Count, row); return row.Id; }
        public string? PlayNow(CloudItem item) { _row = new(NewRow(), item); At(0, true, true); return _row.Id; }
        public void Move(string row, int index) { if (Queue.Find(r => r.Id == row) is { } moved) { Queue.Remove(moved); Queue.Insert(Math.Min(index, Queue.Count), moved); } }
        public void Remove(string row) => Queue.RemoveAll(r => r.Id == row);
        public void Start(string row) { while (Queue.Count > 0 && Queue[0].Id != row) Queue.RemoveAt(0); Skip(true); }
    }

    /// <summary>One thread that runs what is posted to it, as the app's UI thread does.</summary>
    private sealed class SingleThread : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback, object?)> _work = [];
        public override void Post(SendOrPostCallback d, object? state) { if (!_work.IsAddingCompleted) _work.Add((d, state)); }

        public static void Run(Func<Task> main)
        {
            var context = new SingleThread();
            SetSynchronizationContext(context);
            var done = main();
            done.ContinueWith(_ => context._work.CompleteAdding(), TaskScheduler.Default);
            foreach (var (work, state) in context._work.GetConsumingEnumerable()) work(state);
            done.GetAwaiter().GetResult();
        }
    }
}
