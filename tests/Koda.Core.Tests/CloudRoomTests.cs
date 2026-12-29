using System.Text.Json.Nodes;
using Koda.Core.Cloud;

namespace Koda.Core.Tests;

/// <summary>A room's rules on this device: what a member's player does, whose buttons go where, and what a host says.</summary>
public sealed class CloudRoomTests
{
    private static CloudItem Item(string id, string kind = "song") => new(kind, id, id.ToUpperInvariant(), "Artist", null, 200_000);
    private static string Row(string item) => item.PadRight(32, '0');

    private sealed class Deck(bool video) : IRoomDeck
    {
        public List<string> Did { get; } = [];
        public List<RoomRow> Queue { get; set; } = [];
        public RoomNow? Now { get; set; }
        public bool HasFailed { get; set; }
        public bool IsLive { get; set; }
        public RoomRole? Role { get; private set; }
        public bool IsVideo => video;
        public IReadOnlyList<RoomRow> Upcoming(int limit) => [.. Queue.Take(limit)];
        public void SetRole(RoomRole? role) => Role = role;
        public void Load(RoomRow row, IReadOnlyList<RoomRow> next, double position, bool playing)
        {
            Did.Add(FormattableString.Invariant($"load {row.Item.Id}@{position:0.#} {(playing ? "playing" : "paused")} then {string.Join(",", next.Select(n => n.Item.Id))}"));
            Now = new(row, position, playing, false);
            Queue = [.. next];
        }
        public void Arrange(RoomRow current, IReadOnlyList<RoomRow> next) { Did.Add("arrange " + string.Join(",", next.Select(n => n.Item.Id))); Queue = [.. next]; }
        public void SetPlaying(bool playing) { Did.Add(playing ? "play" : "pause"); if (Now is not null) Now = Now with { IsPlaying = playing }; }
        public void Seek(double position) { Did.Add(FormattableString.Invariant($"seek {position:0.#}")); if (Now is not null) Now = Now with { Position = position }; }
        public void SetRate(double rate) { if (rate != 1) Did.Add(FormattableString.Invariant($"rate {rate}")); }
        public void Press(bool play) => Did.Add(play ? "press play" : "press pause");
        public void Skip(bool forward) => Did.Add(forward ? "next" : "previous");
        public void Jump(double position) => Did.Add(FormattableString.Invariant($"jump {position:0.#}"));
        public string? Add(CloudItem item, bool playNext)
        {
            Did.Add($"add {item.Id}{(playNext ? " next" : "")}");
            Queue.Insert(playNext ? 0 : Queue.Count, new(CloudRoomTests.Row(item.Id), item));
            return CloudRoomTests.Row(item.Id);
        }
        public string? PlayNow(CloudItem item) { Did.Add($"play {item.Id}"); Now = new(new(CloudRoomTests.Row(item.Id), item), 0, true, false); return CloudRoomTests.Row(item.Id); }
        public void Move(string row, int index) => Did.Add($"move {row.TrimEnd('0')} {index}");
        public void Remove(string row) => Did.Add($"remove {row.TrimEnd('0')}");
        public void Start(string row) => Did.Add($"start {row.TrimEnd('0')}");
        public string[] Took() { var did = Did.ToArray(); Did.Clear(); return did; }
    }

    private sealed class Link : IRoomLink
    {
        public Queue<JsonObject> Answers { get; } = new();
        public JsonObject? Asked { get; private set; }
        public JsonObject? Said { get; private set; }
        public List<string> Sent { get; } = [];
        public long ServerNow { get; set; } = 1_000_000;
        public bool ClientLeads { get; set; }
        public string Me => "me";
        public Task<JsonObject?> AskAsync(string action, JsonObject? args = null)
        {
            Assert.Equal("room_follow", action);
            Asked = args;
            return Task.FromResult<JsonObject?>(Answers.TryDequeue(out var answer) ? answer : new() { ["do"] = "none" });
        }
        public Task SayAsync(string action, JsonObject args) { Said = JsonNode.Parse(args.ToJsonString())!.AsObject(); return Task.CompletedTask; }
        public void Send(string action, JsonObject? args = null)
        {
            var command = args.Str("command");
            Sent.Add(command switch
            {
                null => action,
                "queue_add" => $"add {args!["item"]!["youtube_id"]}{(args["play_next"]!.GetValue<bool>() ? " next" : "")}",
                "play_item" => $"play {args!["item"]!["youtube_id"]}",
                "seek" => $"seek {args!["position_ms"]}",
                "queue_move" => $"move {args!["occurrence_id"]!.GetValue<string>().TrimEnd('0')} {args["to_index"]}",
                "queue_remove" => $"remove {args!["occurrence_id"]!.GetValue<string>().TrimEnd('0')}",
                _ => command,
            });
        }
        public string[] Took() { var sent = Sent.ToArray(); Sent.Clear(); return sent; }
    }

    private readonly Deck _songs = new(false), _films = new(true);
    private readonly Link _link = new();
    private readonly List<RoomNote> _notes = [];
    private readonly CloudRoom _room;
    private TimeSpan _clock = TimeSpan.FromMinutes(1);

    public CloudRoomTests()
    {
        _room = new(_link, _songs, _films) { RunsByItself = false, Clock = () => _clock };
        _room.Noted += _notes.Add;
    }

    private static Room State(string? current = "a", string kind = "song", string queue = "", long version = 1, bool playing = true, bool canControl = true,
        bool hosting = false, bool joined = true, long position = 10_000, long at = 1_000_000)
    {
        JsonObject Entry(string id, string k) => new() { ["occurrence_id"] = Row(id), ["item"] = Item(id, k).Write() };
        return Room.Read(JsonNode.Parse(new JsonObject
        {
            ["room"] = "r1", ["title"] = "Friday", ["joined"] = joined, ["host"] = hosting ? "me" : "mia", ["hosting"] = hosting, ["can_control"] = canControl,
            ["members"] = new JsonArray(new JsonObject { ["account_id"] = "mia", ["name"] = "Mia Lind" }, new JsonObject { ["account_id"] = "me", ["me"] = true }),
            ["state"] = new JsonObject
            {
                ["version"] = version, ["current"] = current is null ? null : Entry(current, kind), ["position_ms"] = position, ["at_server_ms"] = at, ["playing"] = playing,
                ["queue"] = new JsonArray([.. queue.Select(id => (JsonNode?)Entry(id.ToString(), kind))]),
            },
        }.ToJsonString())!.AsObject())!;
    }

    private static JsonObject Do(string what, string? item = null, string kind = "song", long position = 0, bool playing = true, int rate = 0) => new()
    {
        ["do"] = what, ["item"] = item is null ? null : Item(item, kind).Write(), ["position_ms"] = position, ["playing"] = playing, ["rate_permille"] = rate,
    };

    private Task Step(params JsonObject[] answers)
    {
        foreach (var answer in answers) _link.Answers.Enqueue(JsonNode.Parse(answer.ToJsonString())!.AsObject());
        return _room.StepAsync();
    }

    private async Task Follow(string queue = "", bool canControl = true)
    {
        _room.RoomChanged(State(queue: queue, canControl: canControl));
        await Step(Do("load", "a", position: 10_000));
        _songs.Took();
        _clock += TimeSpan.FromSeconds(1);
        _link.ServerNow += 1000;
        _songs.Now = _songs.Now! with { Position = 11 };
    }

    [Fact]
    public async Task Nothing_is_taken_over_until_the_host_lets_this_device_in()
    {
        _room.RoomChanged(State(joined: false));
        Assert.Null(_room.Role);
        Assert.NotNull(_room.Joining);
        Assert.Null(_songs.Role);
        Assert.False(_room.Takes(new RoomAsk.Pause(), video: false));
        _room.RoomChanged(State());
        Assert.Equal(RoomRole.Following, _songs.Role);
        Assert.Equal(RoomRole.Following, _films.Role);
        await Step(Do("load", "a", position: 10_000));
        Assert.Equal(["load a@10 playing then "], _songs.Took());
    }

    [Fact]
    public async Task A_member_loads_the_rooms_song_with_what_comes_after_it()
    {
        _room.RoomChanged(State(queue: "bcd"));
        await Step(Do("load", "a", position: 10_000));
        Assert.Equal(["load a@10 playing then b,c,d"], _songs.Took());
        Assert.Equal(Row("a"), _songs.Now!.Row.Id);
        // The client can be ahead of the last state: what it says comes from the queue.
        await Step(Do("load", "c", position: 0));
        Assert.Equal(["load c@0 playing then d"], _songs.Took());
        _room.RoomChanged(State("c", queue: "db", version: 2));
        Assert.Equal(["arrange d,b"], _songs.Took());
    }

    [Fact]
    public async Task Told_to_play_it_asks_again_at_once_for_where_from()
    {
        await Follow();
        _songs.Now = _songs.Now! with { IsPlaying = false };
        await Step(Do("play"), Do("seek", position: 40_000));
        Assert.Equal(["play", "seek 40"], _songs.Took());
    }

    [Fact]
    public async Task A_player_still_starting_is_left_alone_for_a_while()
    {
        await Follow();
        _songs.Now = _songs.Now! with { IsStarting = true };
        await Step(Do("seek", position: 90_000));
        Assert.Empty(_songs.Took());
        Assert.Single(_link.Answers);
        _clock += TimeSpan.FromSeconds(12);
        await Step();
        Assert.Equal(["seek 90"], _songs.Took());
    }

    [Fact]
    public async Task A_player_learns_how_long_it_takes_to_start_when_the_client_does_not()
    {
        _room.RoomChanged(State());
        await Step(Do("load", "a", position: 10_000));
        // It sounds a second and a half late: the room is at 13 s, this device at 11.5 s.
        _clock += TimeSpan.FromSeconds(3);
        _link.ServerNow += 3000;
        _songs.Now = _songs.Now! with { Position = 11.5 };
        await Step();
        _songs.Took();
        await Step(Do("load", "b", position: 20_000));
        Assert.Equal(["load b@21.5 playing then "], _songs.Took());
        Assert.False(_link.Asked!["leads"]!.GetValue<bool>());
        // A client that does it itself is told so, and nothing is added twice.
        _link.ClientLeads = true;
        await Step(Do("load", "a", position: 30_000));
        Assert.Equal(["load a@30 playing then "], _songs.Took());
        Assert.True(_link.Asked!["leads"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_song_that_will_not_play_here_is_tried_again_only_when_asked()
    {
        await Follow();
        _songs.HasFailed = true;
        await Step();
        Assert.Equal("a", _room.Unplayable);
        await Step(Do("load", "a"));
        Assert.Empty(_songs.Took());
        // The room's next one is a new chance.
        _songs.HasFailed = false;
        _room.RoomChanged(State("b", version: 2));
        Assert.Null(_room.Unplayable);
        await Step();
        Assert.Equal(["load a@0 playing then "], _songs.Took());
    }

    [Fact]
    public async Task Trying_again_loads_what_failed_though_the_player_still_stands_on_it()
    {
        await Follow();
        _songs.HasFailed = true;
        await Step();
        Assert.Equal("a", _room.Unplayable);
        _room.Rejoin();
        Assert.Null(_room.Unplayable);
        // Asked as a device with nothing on it: what it stands on has failed.
        // The client says nothing at first, so soon after the last load: it is asked again.
        await Step(new JsonObject { ["do"] = "none" });
        Assert.Null(_room.Unplayable);
        await Step(Do("load", "a", position: 12_000));
        Assert.Null(_link.Asked!["item_id"]);
        Assert.Equal(["load a@12 playing then "], _songs.Took());
        _songs.HasFailed = false;
        await Step();
        Assert.Null(_room.Unplayable);
    }

    [Fact]
    public async Task Buttons_go_to_the_room_when_the_host_lets_them()
    {
        await Follow("bc");
        Assert.True(_room.Takes(new RoomAsk.Next(), false));
        Assert.True(_room.Takes(new RoomAsk.Previous(), false));
        Assert.True(_room.Takes(new RoomAsk.Jump(Row("c")), false));
        Assert.True(_room.Takes(new RoomAsk.Remove([Row("b")]), false));
        Assert.True(_room.Takes(new RoomAsk.Move(Row("c"), 0), false));
        Assert.True(_room.Takes(new RoomAsk.Enqueue([Item("x"), Item("y")], PlayNext: true), false));
        Assert.True(_room.Takes(new RoomAsk.Start([Item("p"), Item("q"), Item("r")], () => Assert.Fail("played here")), false));
        Assert.Equal(["next", "previous", "move c 0", "next", "remove b", "move c 0", "add y next", "add x next", "play p", "add r next", "add q next"], _link.Took());
        Assert.Empty(_songs.Took());
        Assert.Equal(new RoomNote.Added("X"), Assert.Single(_notes));
    }

    [Fact]
    public async Task Pause_is_done_at_once_and_not_undone_by_the_hosts_last_word()
    {
        await Follow();
        Assert.True(_room.Takes(new RoomAsk.Pause(), false));
        Assert.Equal(["pause"], _link.Took());
        Assert.Equal(["pause"], _songs.Took());
        // The room's state still says playing: nothing is asked until the host has spoken.
        await Step(Do("play"));
        Assert.Empty(_songs.Took());
        _room.RoomChanged(State(playing: false, version: 2));
        _link.Answers.Clear();
        await Step();
        Assert.False(_link.Asked!["playing"]!.GetValue<bool>());
        // Pressing play again is asked of the room, not of a device held apart.
        Assert.True(_room.Takes(new RoomAsk.Play(), false));
        Assert.Equal(["play"], _link.Took());
        Assert.False(_room.IsHeld);
    }

    [Fact]
    public async Task Without_control_a_pause_is_this_devices_own_and_the_rest_says_whose_it_is()
    {
        await Follow("b", canControl: false);
        Assert.True(_room.Takes(new RoomAsk.Next(), false));
        Assert.True(_room.Takes(new RoomAsk.Seek(5), false));
        Assert.Equal([new RoomNote.HostOnly("Mia Lind"), new RoomNote.HostOnly("Mia Lind")], _notes);
        Assert.True(_room.Takes(new RoomAsk.Pause(), false));
        Assert.True(_room.IsHeld);
        Assert.Equal(["pause"], _songs.Took());
        await Step(Do("play"));
        Assert.Empty(_songs.Took());
        // Play goes back to where the room is.
        Assert.True(_room.Takes(new RoomAsk.Play(), false));
        Assert.False(_room.IsHeld);
        await Step();
        Assert.Equal(["play"], _songs.Took());
        Assert.Empty(_link.Took());
    }

    [Fact]
    public async Task Picking_something_else_without_control_asks_before_leaving()
    {
        await Follow(canControl: false);
        (string Title, Action Leave)? way = null;
        _room.WayOut += (title, leave) => way = (title, leave);
        var played = false;
        Assert.True(_room.Takes(new RoomAsk.Start([Item("x")], () => played = true), false));
        Assert.Equal("X", way!.Value.Title);
        Assert.False(played);
        Assert.NotNull(_room.Room);
        way.Value.Leave();
        Assert.True(played);
        Assert.Null(_room.Room);
        Assert.Null(_songs.Role);
        Assert.Equal(["room_leave"], _link.Took());
        // The state names the room a moment longer: it isn't entered again.
        _room.RoomChanged(State(version: 3));
        Assert.Null(_room.Room);
        _room.RoomChanged(null);
        _room.RoomChanged(State(version: 9));
        Assert.NotNull(_room.Room);
    }

    [Fact]
    public async Task Another_devices_queue_leaves_the_room()
    {
        await Follow();
        Assert.False(_room.Takes(new RoomAsk.Replace(), false));
        Assert.Null(_room.Role);
    }

    [Fact]
    public async Task The_other_players_buttons_stay_the_listeners_own()
    {
        await Follow();
        Assert.False(_room.Takes(new RoomAsk.Pause(), video: true));
        Assert.False(_room.Takes(new RoomAsk.Close(), video: true));
        Assert.Empty(_link.Took());
        Assert.False(_room.IsHeld);
        _room.StoppedHere(video: true);
        Assert.False(_room.IsHeld);
        _room.StoppedHere(video: false);
        Assert.True(_room.IsHeld);
    }

    [Fact]
    public async Task Playing_the_other_player_steps_out_of_the_way_of_the_room()
    {
        await Follow();
        // With nothing to play there, the button means nothing.
        Assert.False(_room.Takes(new RoomAsk.Play(), video: true));
        Assert.False(_room.IsHeld);
        _films.Now = new(new("f1", Item("v", "video")), 40, false, false);
        Assert.False(_room.Takes(new RoomAsk.Play(), video: true));
        Assert.True(_room.IsHeld);
        Assert.Equal(["pause"], _songs.Took());
        await Step(Do("play"));
        Assert.Empty(_songs.Took());
        // Play on the room's own player goes back in.
        Assert.True(_room.Takes(new RoomAsk.Play(), video: false));
        Assert.False(_room.IsHeld);
        Assert.Empty(_link.Took());
    }

    [Fact]
    public async Task A_video_takes_over_from_the_songs_and_brings_its_page_up()
    {
        await Follow();
        List<string> watched = [];
        _room.Watching += item => watched.Add(item.Id);
        _room.RoomChanged(State("v", "video", version: 2));
        await Step(Do("load", "v", "video", 5_000));
        Assert.Equal(["pause"], _songs.Took());
        Assert.Equal(["load v@5 playing then "], _films.Took());
        await Step(Do("load", "w", "video", 0));
        Assert.Equal(["v"], watched);
        Assert.True(_room.Takes(new RoomAsk.Pause(), video: true));
        Assert.False(_room.Takes(new RoomAsk.Pause(), video: false));
    }

    [Fact]
    public async Task The_host_says_what_plays_and_everyone_waits_while_it_loads()
    {
        _songs.Now = new(new(Row("a"), Item("a")), 12, IsPlaying: true, IsStarting: true);
        _songs.Queue = [new(Row("b"), Item("b"))];
        _room.RoomChanged(State(hosting: true));
        Assert.Equal(RoomRole.Hosting, _room.Role);
        await _room.SayAsync();
        Assert.False(_link.Said!["playing"]!.GetValue<bool>());
        _songs.Now = _songs.Now with { IsStarting = false };
        await _room.SayAsync();
        Assert.True(_link.Said!["playing"]!.GetValue<bool>());
        Assert.Equal(12_000, _link.Said["position_ms"]!.GetValue<long>());
        Assert.Equal("b", _link.Said["queue"]![0]!["item"]!["youtube_id"]!.GetValue<string>());
        // Its own buttons are its own.
        Assert.False(_room.Takes(new RoomAsk.Pause(), false));
    }

    [Fact]
    public async Task The_host_carries_out_what_members_ask_and_says_who_added_what()
    {
        _songs.Now = new(new(Row("a"), Item("a")), 12, true, false);
        _room.RoomChanged(State(hosting: true));
        void Ask(RoomCommand command) => _room.Happened(new FriendsEvent.CommandReceived(command, "r1", "mia"));
        Ask(new RoomCommand.Pause());
        Ask(new RoomCommand.Seek(30_000));
        Ask(new RoomCommand.Add(Item("x"), PlayNext: false));
        Ask(new RoomCommand.Next());
        Assert.Equal(["press pause", "jump 30", "add x", "next"], _songs.Took());
        await _room.SayAsync();
        Assert.Equal("mia", _link.Said!["queue"]![0]!["added_by"]!.GetValue<string>());
        Assert.Null(_link.Said["current"]!["added_by"]);
        Ask(new RoomCommand.PlayItem(Item("v", "video")));
        Assert.Equal(["press pause"], _songs.Took());
        Assert.Equal(["play v"], _films.Took());
        await _room.SayAsync();
        Assert.Equal("video", _link.Said!["current"]!["item"]!["kind"]!.GetValue<string>());
        Assert.Equal("mia", _room.OnNow!.AddedBy);
    }

    [Fact]
    public async Task A_live_stream_is_not_shared()
    {
        _films.IsLive = true;
        _room.RoomChanged(State(hosting: true));
        _films.Now = null;
        _songs.Now = null;
        _room.Happened(new FriendsEvent.CommandReceived(new RoomCommand.PlayItem(Item("v", "video")), "r1", "mia"));
        _films.Now = null;
        await _room.SayAsync();
        Assert.True(_room.IsOnlyHere);
        Assert.Null(_link.Said!["current"]);
    }

    [Fact]
    public async Task Becoming_the_host_keeps_what_plays()
    {
        await Follow("bc");
        _room.RoomChanged(State(hosting: true, version: 2));
        _room.Happened(new FriendsEvent.RoomHost("r1", true));
        Assert.Equal(RoomRole.Hosting, _songs.Role);
        Assert.Equal([new RoomNote.NowHosting()], _notes);
        Assert.Equal("a", _room.OnNow!.Item.Id);
        await _room.SayAsync();
        Assert.Equal(["b", "c"], _link.Said!["queue"]!.AsArray().Select(e => e!["item"]!["youtube_id"]!.GetValue<string>()));
    }

    [Fact]
    public async Task How_a_room_ended_is_said_unless_this_device_left()
    {
        await Follow();
        _room.Happened(new FriendsEvent.RoomEnded("r1", "left"));
        Assert.Empty(_notes);
        _room.Happened(new FriendsEvent.RoomEnded("r1", "lost"));
        _room.Happened(new FriendsEvent.RoomEnded("r1", "full"));
        Assert.Equal([new RoomNote.Ended("Friday", true), new RoomNote.Full()], _notes);
    }

    [Fact]
    public async Task Chat_counts_as_unread_only_while_it_is_away()
    {
        await Follow();
        _room.Happened(new FriendsEvent.RoomMessage("r1", "mia", "hi"));
        _room.Happened(new FriendsEvent.RoomMessage("r1", "me", "from my phone"));
        Assert.Equal(1, _room.Unread);
        _room.IsChatOnScreen = true;
        _room.Happened(new FriendsEvent.RoomMessage("r1", "mia", "there?"));
        Assert.Equal(0, _room.Unread);
    }
}

file static class Reading
{
    public static string? Str(this JsonObject? json, string key) => json?[key]?.GetValue<string>();
}
