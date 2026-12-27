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
internal static partial class FriendsScenario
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
