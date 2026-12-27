using System.Text.Json.Nodes;
using Koda.Core.Cloud;

namespace Koda.Core.Tests;

/// <summary>
/// The friends logic that is the app's own: reading <c>friends.state</c> tolerantly, events and
/// commands, blend samples and shared playlists' edits. The protocol itself is the client's, and
/// tested there.
/// </summary>
public sealed class FriendsTests
{
    private const string Item = """{"kind":"song","youtube_id":"dQw4w9WgXcQ","title":"Song","artist":"Artist","artwork_url":"https://example.com/a.jpg","duration_ms":213000}""";
    private static JsonObject Json(string text) => JsonNode.Parse(text.Replace("ITEM", Item))!.AsObject();
    private static Song Song(string id) => new(id, id.ToUpperInvariant(), "Artist", [], null, 200, null, false, null);

    [Fact]
    public void An_empty_answer_is_not_ready_rather_than_empty()
    {
        var state = new FriendsState(new JsonObject());
        Assert.False(state.IsReady);
        Assert.Empty(state.Friends);
        Assert.Null(state.Room);
        Assert.Null(state.Me.Username);
    }

    [Fact]
    public void Unknown_missing_and_mistyped_fields_are_fine()
    {
        var state = new FriendsState(Json("""
        {"version":7,"ready":true,"from_the_future":{"x":1},"busy":["set_profile",3],
         "friends":[
          {"account_id":"aa","name":"Mia","by":"username","sharing":true,"shares_with_me":true,"warning":null,"since_ms":1800000000000,
           "activity":{"live":true,"at_ms":5,"recent":[{"item":ITEM,"played_ms":9},{"played_ms":9}],
                       "now":{"mode":"music","item":ITEM,"playing":true,"position_ms":10000,"at_server_ms":1000,"rate_permille":1000}}},
          {"name":"No id"},
          {"account_id":"bb","username":"tom","warning":"forked","since_ms":"soon"},
          {"account_id":"aa","name":"Twice"}],
         "blends":[{"blend":"b1","with":"aa","status":"someday","needs_sample":true,"match_percent":340}],
         "received":[{"letter_id":"l","item":ITEM,"from":"aa","name":"Mia"},{"letter_id":"m"}]}
        """));
        Assert.True(state.IsReady);
        Assert.Equal(["set_profile"], state.Busy);
        Assert.Equal(["Mia", "@tom"], state.Friends.Select(f => f.Name));
        Assert.True(state.Friends[1].IsForked);
        Assert.Null(state.Friends[1].Since);
        Assert.True(state.Friends[0].CouldVerify);
        Assert.Single(state.Friends[0].Activity!.Recent);
        Assert.Equal(["aa"], state.Listening.Select(f => f.Id));
        Assert.False(state.Blends[0].IsReady);
        Assert.Equal(100, state.Blends[0].MatchPercent);
        Assert.Equal(1, state.Unseen);
    }

    [Fact]
    public void Hiding_from_everyone_leaves_no_listeners()
    {
        const string friends = """ "friends":[{"account_id":"aa","sharing":true},{"account_id":"bb"}] """;
        Assert.Equal(["aa"], new FriendsState(Json("{" + friends + "}")).Listeners);
        Assert.Empty(new FriendsState(Json("""{"me":{"hidden":true},""" + friends + "}")).Listeners);
    }

    [Fact]
    public void A_position_runs_forward_and_stays_inside_the_song()
    {
        FriendActivity Activity(bool playing) => new(Json($$$"""
            {"live":true,"now":{"mode":"music","item":ITEM,"playing":{{{(playing ? "true" : "false")}}},"position_ms":10000,"at_server_ms":1000}}
            """));
        var now = Activity(true).Playing!;
        Assert.Equal(15, now.Position(6_000));
        Assert.Equal(213, now.Position(900_000));
        Assert.Equal(10, now.Position(500)); // A clock a little behind never runs it backwards.
        Assert.Null(Activity(false).Playing);
        Assert.Equal(10, Activity(false).Now!.Position(60_000));
    }

    [Fact]
    public void The_last_thing_heard_wins_over_an_older_play()
    {
        Friend Friend(long at) => Koda.Core.Cloud.Friend.Read(Json($$$"""
            {"account_id":"aa","name":"Mia","shares_with_me":true,"activity":{"live":false,"at_ms":{{{at}}},
             "now":{"mode":"music","item":{"kind":"song","youtube_id":"now","title":"Now"},"playing":true},
             "recent":[{"item":{"kind":"song","youtube_id":"old","title":"Old"},"played_ms":5000}]}}
            """))!;
        Assert.Equal("now", Friend(9_000).LastPlayed!.Value.Item.Id);
        Assert.Equal("old", Friend(4_000).LastPlayed!.Value.Item.Id);
    }

    [Fact]
    public void Events_from_a_later_version_still_read_the_state_again()
    {
        var events = FriendsEvent.ReadAll(JsonNode.Parse("""[{"type":"something_new"},{"type":"room_command","command":"dance"},"nonsense",{"type":"item_received"}]"""));
        Assert.Equal(3, events.Length);
        Assert.All(events, e => Assert.IsType<FriendsEvent.Changed>(e));
        Assert.Empty(FriendsEvent.ReadAll(null));
    }

    [Fact]
    public void An_error_carries_the_ids_it_is_about()
    {
        var refused = Assert.IsType<FriendsEvent.Refused>(FriendsEvent.Read(Json(
            """{"type":"error","action":"room_answer","code":"not_found","retry_after_ms":null,"room":"r1"}""")));
        Assert.Equal("r1", refused.Ids["room"]);
        Assert.Null(refused.RetryAfterMs);
        Assert.Equal("That room has ended.", FriendsText.Problem(refused.Code, refused.Action));
    }

    [Fact]
    public void A_playlists_invitation_names_the_friend_and_the_playlist()
    {
        var invited = Assert.IsType<FriendsEvent.PlaylistInvited>(FriendsEvent.Read(Json(
            """{"type":"playlist_invited","playlist":"p","from":"aa","name":"Road Trip","by":"Mia"}""")));
        Assert.Equal(("Mia", "Road Trip"), (invited.Name, invited.Title));
    }

    [Fact]
    public void A_command_reads_as_it_was_sent()
    {
        var song = CloudItem.Read(JsonNode.Parse(Item))!;
        foreach (RoomCommand command in new RoomCommand[]
        {
            new RoomCommand.Play(), new RoomCommand.Pause(), new RoomCommand.Next(), new RoomCommand.Previous(), new RoomCommand.Seek(42_000),
            new RoomCommand.Add(song, true), new RoomCommand.Move("0a", 3), new RoomCommand.Remove("0a"), new RoomCommand.PlayItem(song),
        })
        {
            // As the native client's answer reads: parsed again, not the nodes made here.
            var sent = Json(command.Params().ToJsonString());
            Assert.Equal(command, RoomCommand.Read(sent));
            Assert.Equal(command, RoomCommand.Read(new() { ["type"] = "room_command", ["command"] = sent["command"]!.DeepClone(), ["fields"] = sent.DeepClone() }));
        }
    }

    [Fact]
    public void Following_reads_every_answer()
    {
        Assert.IsType<RoomStep.Nothing>(RoomStep.Read(Json("""{"do":"none"}""")));
        Assert.Equal(new RoomStep.SetRate(1.03), RoomStep.Read(Json("""{"do":"rate","rate_permille":1030}""")));
        Assert.Equal(new RoomStep.Seek(61.5), RoomStep.Read(Json("""{"do":"seek","position_ms":61500}""")));
        var load = Assert.IsType<RoomStep.Load>(RoomStep.Read(Json("""{"do":"load","item":ITEM,"position_ms":2000,"playing":true}""")));
        Assert.Equal((2.0, true, "dQw4w9WgXcQ"), (load.Position, load.Playing, load.Item.Id));
        Assert.IsType<RoomStep.Nothing>(RoomStep.Read(Json("""{"do":"load"}""")));
        Assert.IsType<RoomStep.Nothing>(RoomStep.Read(Json("""{"do":"from_the_future"}""")));
    }

    [Fact]
    public void A_rate_said_once_is_held_until_the_player_starts_anew()
    {
        var pace = new RoomPace();
        Assert.Equal(new RoomStep.SetRate(0.98), pace.Adjust(new RoomStep.SetRate(0.98)));
        Assert.Equal(new RoomStep.SetRate(0.98), pace.Adjust(new RoomStep.Nothing()));
        Assert.IsType<RoomStep.Play>(pace.Adjust(new RoomStep.Play()));
        Assert.Equal(new RoomStep.SetRate(1), pace.Adjust(new RoomStep.Nothing()));
    }

    [Fact]
    public void A_sample_is_the_last_ninety_days_most_played_first()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        PlayEvent Play(string id, double daysAgo) => PlayEvent.New(Song(id), now.AddDays(-daysAgo));
        PlayEvent[] plays = [Play("old", 120), Play("old", 91), Play("a", 60), Play("b", 30), Play("b", 20), Play("hidden", 3), Play("c", 1)];
        var picks = BlendSample.Picks(plays, now, song => song.Id == "hidden");
        Assert.Equal(["b", "c", "a"], picks.Select(p => p.Song.Id));
        Assert.Equal([2, 1, 1], picks.Select(p => p.Plays));
        Assert.Equal(BlendSample.Limit, BlendSample.Picks(Enumerable.Range(0, 400).Select(i => Play($"s{i}", 2)), now).Length);
    }

    [Fact]
    public void Names_and_text_are_kept_as_the_server_counts_them()
    {
        Assert.Equal("mia_21", FriendsText.Username("  @Mia_21 "));
        Assert.Equal("mia", FriendsText.Username("@@mia"));
        Assert.Equal("hé", FriendsText.Clipped("héllo", 3));
        // A character made of several is kept whole or not at all.
        Assert.Equal("ab", FriendsText.Clipped("ab\U0001F469\u200D\U0001F680", 6));
        Assert.Equal("short", FriendsText.Clipped("short", 200));
        Assert.Equal(["12345", "67890", "12"], FriendsText.Groups("1234567890 12"));
        Assert.Equal("Too many tries. Try again in 2 hours.", FriendsText.Problem("rate_limited", "x", TimeSpan.FromMinutes(61)));
        Assert.Equal("Too many tries. Wait a moment and try again.", FriendsText.Problem("rate_limited", "x", TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void An_invite_is_found_in_a_message()
    {
        const string link = "koda-cloud://invite?s=https%3A%2F%2Fcloud.example.com&i=00&k=00";
        Assert.Equal(link, FriendsText.InviteLink(FriendsText.InviteMessage(link)));
        Assert.Null(FriendsText.InviteLink("koda-cloud://pair?s=x"));
        Assert.Equal("https://cloud.example.com", FriendsText.ServerOf(link));
        Assert.Null(FriendsText.ServerOf("koda-cloud://invite?s=file%3A%2F%2F%2Fetc"));
        Assert.Null(FriendsText.ServerOf("koda-cloud://invite?i=00"));
    }

    // Shared playlists

    private static SharedPlaylistSongs Playlist(params string[] ids) => new(new()
    {
        ["name"] = "Road Trip", ["summary"] = "", ["songs"] = new JsonArray([.. ids.Select(id => (JsonNode?)CloudLibraryCodec.WriteSong(Song(id)))]),
    });

    private static string Ids(SharedPlaylistSongs list) => string.Join("", list.Songs.Select(s => s.Id));

    [Fact]
    public void An_edit_sends_back_songs_as_they_came()
    {
        // A field another app writes that this one doesn't know must survive an edit made here.
        var song = CloudLibraryCodec.WriteSong(Song("a"));
        song["from_another_app"] = "kept";
        song["added_by"] = "aa";
        var list = new SharedPlaylistSongs(new() { ["name"] = "Road Trip", ["songs"] = new JsonArray(song, new JsonObject { ["not"] = "a song" }) });
        Assert.Equal("aa", Assert.Single(list.Rows).AddedBy);
        Assert.True(list.Apply(new SharedPlaylistEdit.Add([Song("b")], "me")));
        var sent = list.Edit("p")["songs"]!.AsArray();
        Assert.Equal("kept", sent[0]!["from_another_app"]!.GetValue<string>());
        Assert.False(sent[0]!.AsObject().ContainsKey("added_by"));
        Assert.Equal("b", sent[1]!["id"]!.GetValue<string>());
    }

    [Fact]
    public void A_song_this_version_cannot_read_stays_in_the_playlist()
    {
        // The whole list goes out: one left out here would be taken from everyone.
        var newer = new JsonObject { ["id"] = "n", ["title"] = "From a newer app", ["artists"] = "written another way" };
        var list = new SharedPlaylistSongs(new() { ["name"] = "Road Trip", ["songs"] = new JsonArray(CloudLibraryCodec.WriteSong(Song("a")), newer, CloudLibraryCodec.WriteSong(Song("b"))) });
        Assert.Equal("ab", Ids(list));
        Assert.Equal(["a#0", "b#0"], list.Rows.Select(r => r.Id));
        Assert.True(list.Apply(new SharedPlaylistEdit.Rename("Longer Trip", "")));
        Assert.True(list.Apply(new SharedPlaylistEdit.Move(["b#0"], "a#0")));
        var sent = list.Edit("p")["songs"]!.AsArray();
        Assert.Equal(["b", "a", "n"], sent.Select(s => s!["id"]!.GetValue<string>()));
        Assert.Equal("written another way", sent[2]!["artists"]!.GetValue<string>());
    }

    [Fact]
    public void Adding_skips_what_the_playlist_has()
    {
        var list = Playlist("a", "b");
        Assert.True(list.Apply(new SharedPlaylistEdit.Add([Song("b"), Song("c"), Song("c")], "me")));
        Assert.Equal("abc", Ids(list));
        Assert.False(list.Apply(new SharedPlaylistEdit.Add([Song("a")], "me")));
    }

    [Fact]
    public void Rows_of_a_song_listed_twice_are_told_apart()
    {
        var list = Playlist("a", "b", "a", "c");
        Assert.Equal(["a#0", "b#0", "a#1", "c#0"], list.Rows.Select(r => r.Id));
        // Both at once: taking out the first gives the second its id.
        Assert.True(list.Apply(new SharedPlaylistEdit.Remove(["a#0", "a#1"])));
        Assert.Equal("bc", Ids(list));
        Assert.False(list.Apply(new SharedPlaylistEdit.Remove(["a#0"])));
    }

    [Fact]
    public void Moves_land_before_their_neighbour_or_at_the_end()
    {
        var list = Playlist("a", "b", "c", "d");
        Assert.True(list.Apply(new SharedPlaylistEdit.Move(["d#0"], "b#0")));
        Assert.Equal("adbc", Ids(list));
        Assert.True(list.Apply(new SharedPlaylistEdit.Move(["a#0", "b#0"], null)));
        Assert.Equal("dcab", Ids(list));
        // The neighbour went meanwhile: at the end. A row that went: nothing.
        Assert.True(list.Apply(new SharedPlaylistEdit.Move(["d#0"], "zz#0")));
        Assert.Equal("cabd", Ids(list));
        Assert.False(list.Apply(new SharedPlaylistEdit.Move(["zz#0"], "a#0")));
        Assert.False(list.Apply(new SharedPlaylistEdit.Move(["c#0"], "a#0")));
    }
}
