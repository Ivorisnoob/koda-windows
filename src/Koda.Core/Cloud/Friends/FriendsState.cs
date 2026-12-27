using System.Text.Json.Nodes;

namespace Koda.Core.Cloud;

/// <summary>
/// Friends as koda-cloud's client describes them (<c>friends.state</c>, client/README.md), read
/// tolerantly: a field this version doesn't know is ignored, one that is missing gets its
/// default, and an entry without the id everything else hangs on is left out. The client holds
/// all of the protocol; these are only the values the app draws.
/// </summary>
internal sealed class FriendsState
{
    public static readonly FriendsState Empty = new(new JsonObject());

    public long Version { get; }
    /// <summary>False until the client's first loop has ended: draw loading, not "no friends".</summary>
    public bool IsReady { get; }
    public FriendProfile Me { get; }
    public IReadOnlyList<Friend> Friends { get; }
    public IReadOnlyList<IncomingRequest> Incoming { get; }
    public IReadOnlyList<OutgoingRequest> Outgoing { get; }
    public IReadOnlyList<BlockedPerson> Blocked { get; }
    public IReadOnlyList<FriendInvite> Invites { get; }
    public IReadOnlyList<ReceivedItem> Received { get; }
    public IReadOnlyList<RoomInvite> RoomInvites { get; }
    public Room? Room { get; }
    public IReadOnlyList<PlaylistInvite> PlaylistInvites { get; }
    public IReadOnlyList<SharedPlaylist> Playlists { get; }
    public IReadOnlyList<BlendInvite> BlendInvites { get; }
    public IReadOnlyList<Blend> Blends { get; }
    /// <summary>The actions still on their way, by name.</summary>
    public IReadOnlySet<string> Busy { get; }

    public FriendsState(JsonObject json)
    {
        Version = json.Int("version");
        IsReady = json.Bool("ready");
        Me = new(json.Object("me") ?? new JsonObject());
        Friends = json.List("friends", Friend.Read, f => f.Id);
        Incoming = json.List("incoming", IncomingRequest.Read, r => r.Id);
        Outgoing = json.List("outgoing", OutgoingRequest.Read, r => r.Id);
        Blocked = json.List("blocked", BlockedPerson.Read, p => p.Id);
        Invites = json.List("invites", FriendInvite.Read, i => i.Id);
        Received = json.List("received", ReceivedItem.Read, i => i.Id);
        RoomInvites = json.List("room_invites", RoomInvite.Read, i => i.Id);
        Room = json.Object("room") is { } room ? Cloud.Room.Read(room) : null;
        PlaylistInvites = json.List("playlist_invites", PlaylistInvite.Read, i => i.Id);
        Playlists = json.List("playlists", SharedPlaylist.Read, p => p.Id);
        BlendInvites = json.List("blend_invites", BlendInvite.Read, i => i.Id);
        Blends = json.List("blends", Blend.Read, b => b.Id);
        Busy = json.Strings("busy").ToHashSet(StringComparer.Ordinal);
    }

    public Friend? Find(string account) => Friends.FirstOrDefault(f => f.Id == account);

    /// <summary>Friends whose playing is live now, those heard from last first.</summary>
    public IEnumerable<Friend> Listening => Friends.Where(f => f.IsListening).OrderByDescending(f => f.Activity!.AtMs);

    /// <summary>What waits on an answer from the listener: requests and invitations.</summary>
    public int Waiting => Incoming.Count + RoomInvites.Count + PlaylistInvites.Count + BlendInvites.Count;

    /// <summary>Songs and the rest a friend sent that haven't been looked at.</summary>
    public int Unseen => Received.Count(i => !i.IsSeen);

    /// <summary>The friends this account's playing goes to now: none while it hides from everyone.</summary>
    public IReadOnlySet<string> Listeners =>
        Me.IsHidden ? new HashSet<string>() : Friends.Where(f => f.IsSharing).Select(f => f.Id).ToHashSet(StringComparer.Ordinal);

    /// <summary><paramref name="account"/>'s name as this account knows it, or null when it knows no one by it.</summary>
    public string? NameOf(string account) =>
        account == Me.Account && Me.Name.Length > 0 ? Me.Name
        : Find(account)?.Name
          ?? Room?.Member(account)?.Name
          ?? Playlists.Select(p => p.Names.GetValueOrDefault(account)).FirstOrDefault(n => n is not null)
          ?? Blocked.FirstOrDefault(p => p.Id == account)?.Name;

    /// <summary>Their picture (a JPEG in base64), from whichever place knows one.</summary>
    public string? PictureOf(string account) =>
        account == Me.Account ? Me.Picture : Find(account)?.Picture ?? Room?.Member(account)?.Picture;
}

/// <summary>A card: the account's own, as its friends see it.</summary>
internal sealed class FriendProfile(JsonObject json)
{
    /// <summary>The account's own id, hex.</summary>
    public string Account { get; } = json.String("account_id");
    public string? Username { get; } = json.Text("username");
    public string Name { get; } = json.String("name");
    public string Bio { get; } = json.String("bio");
    public CloudItem? Favourite { get; } = CloudItem.Read(json["favourite"]);
    /// <summary>A square JPEG in base64.</summary>
    public string? Picture { get; } = json.Text("picture");
    /// <summary>Hiding from everyone: no friend is sent anything.</summary>
    public bool IsHidden { get; } = json.Bool("hidden");
    /// <summary>Someone gets this account's activity now.</summary>
    public bool IsSharing { get; } = json.Bool("sharing");
}

internal sealed class Friend
{
    /// <summary>The account's id, hex.</summary>
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Username { get; init; }
    public string Bio { get; init; } = "";
    public CloudItem? Favourite { get; init; }
    public string? Picture { get; init; }
    public DateTimeOffset? Since { get; init; }
    /// <summary>Added through an invite link or code rather than by username, so their keys came with it.</summary>
    public bool CameByInvite { get; init; }
    /// <summary>Their safety code was compared.</summary>
    public bool IsVerified { get; init; }
    /// <summary>Their list of devices changed in a way it must not: nothing is sent to them.</summary>
    public bool IsForked { get; init; }
    /// <summary>They see what this account plays.</summary>
    public bool IsSharing { get; init; }
    /// <summary>They share what they play with this account.</summary>
    public bool SharesWithMe { get; init; }
    public FriendActivity? Activity { get; init; }

    public static Friend? Read(JsonObject json) => json.Text("account_id") is not { } id ? null : new()
    {
        Id = id,
        Username = json.Text("username"),
        Name = json.Text("name") ?? (json.Text("username") is { } user ? "@" + user : "Friend"),
        Bio = json.String("bio"),
        Favourite = CloudItem.Read(json["favourite"]),
        Picture = json.Text("picture"),
        Since = json.Date("since_ms"),
        CameByInvite = json.String("by") != "username",
        IsVerified = json.Bool("verified"),
        IsForked = json.Text("warning") == "forked",
        IsSharing = json.Bool("sharing"),
        SharesWithMe = json.Bool("shares_with_me"),
        Activity = json.Object("activity") is { } activity ? new(activity) : null,
    };

    /// <summary>Playing something this moment, as far as is known.</summary>
    public bool IsListening => Activity?.Playing is not null;
    /// <summary>Added by username and not compared since: calmly worth offering.</summary>
    public bool CouldVerify => !CameByInvite && !IsVerified;
    /// <summary>"Maya" of "Maya Lindqvist"; a username or a single word as it is.</summary>
    public string FirstName => FriendsText.FirstName(Name);

    /// <summary>The last thing they had on, and when, while nothing plays there.</summary>
    public (CloudItem Item, DateTimeOffset? When)? LastPlayed
    {
        get
        {
            if (!SharesWithMe || Activity is not { } activity) return null;
            var last = activity.Recent.Count > 0 ? activity.Recent[0] : null;
            // What was on when they were last heard from, unless a play came after it.
            if (activity.Now is { } now && activity.AtMs > 0)
            {
                var heard = DateTimeOffset.FromUnixTimeMilliseconds(activity.AtMs);
                if ((last?.Played ?? DateTimeOffset.MinValue) < heard) return (now.Item, heard);
            }
            return last is null ? null : (last.Item, last.Played);
        }
    }

    /// <summary>For a list's second line and for Narrator.</summary>
    public string StatusLine
    {
        get
        {
            if (IsForked) return "Something changed. Open to check.";
            if ((Activity?.Playing?.Item ?? LastPlayed?.Item) is { } item)
                return item.Artist.Length == 0 ? item.Title : $"{item.Title} · {item.Artist}";
            return SharesWithMe ? "Nothing played yet" : Username is { } user ? "@" + user : "Keeps their music to themselves";
        }
    }

    public bool Matches(string query)
    {
        var text = query.Trim();
        return text.Length == 0 || Name.Contains(text, StringComparison.CurrentCultureIgnoreCase)
            || Username?.Contains(FriendsText.Username(text), StringComparison.OrdinalIgnoreCase) == true;
    }
}

/// <summary>What a friend plays now and played last. Only ever of one who shares it.</summary>
internal sealed class FriendActivity(JsonObject json)
{
    internal sealed record Playback(CloudItem Item, bool IsPlaying, long PositionMs, long AtServerMs, double Rate)
    {
        internal static Playback? Read(JsonObject json) =>
            json.String("mode") == "idle" || CloudItem.Read(json["item"]) is not { } item ? null
                : new(item, json.Bool("playing"), json.Int("position_ms"), json.Int("at_server_ms"), json.Rate("rate_permille"));

        /// <summary>Where it is, in seconds, at <paramref name="serverNow"/>, held inside the song.</summary>
        public double Position(long serverNow) => RunForward(PositionMs, AtServerMs, IsPlaying, Rate, serverNow, Item.DurationMs ?? 0);

        /// <summary>How far through it, 0 to 1; null when its length isn't known.</summary>
        public double? Fraction(long serverNow) =>
            Item.DurationMs is { } length and > 0 ? Math.Min(1, Position(serverNow) * 1000 / length) : null;
    }

    internal sealed record PlayedItem(CloudItem Item, DateTimeOffset? Played)
    {
        internal static PlayedItem? Read(JsonObject json) => CloudItem.Read(json["item"]) is { } item ? new(item, json.Date("played_ms")) : null;
    }

    public Playback? Now { get; } = json.Object("now") is { } now ? Playback.Read(now) : null;
    /// <summary><see cref="Now"/> is recent enough to be true.</summary>
    public bool IsLive { get; } = json.Bool("live");
    public long AtMs { get; } = json.Int("at_ms");
    /// <summary>The same song twice is two plays: told apart by their place.</summary>
    public IReadOnlyList<PlayedItem> Recent { get; } = json.Rows("recent").Select(PlayedItem.Read).OfType<PlayedItem>().ToArray();

    /// <summary>What is sounding there now, or null.</summary>
    public Playback? Playing => IsLive && Now is { IsPlaying: true } now ? now : null;

    /// <summary>A position run forward from the moment it was true, in seconds, held inside the item.</summary>
    internal static double RunForward(long positionMs, long atServerMs, bool playing, double rate, long serverNow, long durationMs)
    {
        var elapsed = playing && atServerMs > 0 ? Math.Max(0, serverNow - atServerMs) * rate : 0;
        var ms = Math.Max(0, positionMs) + elapsed;
        return (durationMs > 0 ? Math.Min(ms, durationMs) : ms) / 1000;
    }
}

/// <param name="IsReadable">False when it comes from a newer version than this one reads: only its name is known.</param>
internal sealed record IncomingRequest(string Id, string? Username, string Name, string? Picture, string Note, DateTimeOffset? Created, bool IsReadable)
{
    internal static IncomingRequest? Read(JsonObject json) => json.Text("request_id") is not { } id ? null
        : new(id, json.Text("username"), json.Text("name") ?? (json.Text("username") is { } user ? "@" + user : "Someone"), json.Text("picture"),
            json.String("note"), json.Date("created_ms"), json["readable"] is null || json.Bool("readable"));
}

internal sealed record OutgoingRequest(string Id, string? Username, DateTimeOffset? Created, bool IsSending)
{
    internal static OutgoingRequest? Read(JsonObject json) => json.Text("request_id") is not { } id ? null
        : new(id, json.Text("username"), json.Date("created_ms"), json.Bool("sending"));
}

internal sealed record BlockedPerson(string Id, string Name)
{
    internal static BlockedPerson? Read(JsonObject json) => json.Text("account_id") is not { } id ? null : new(id, json.Text("name") ?? "Someone");
}

/// <param name="Link">Null until this device has it, for one another of the account's devices made.</param>
internal sealed record FriendInvite(string Id, string? Link, DateTimeOffset? Expires, long UsesLeft)
{
    internal static FriendInvite? Read(JsonObject json) => json.Text("invite_id") is not { } id ? null
        : new(id, json.Text("link"), json.Date("expires_ms"), json.Int("uses_left"));

    /// <summary>Still good for a while: an hour left at least, so a code shown now can be used.</summary>
    public bool IsUsable(DateTimeOffset now) => Link is not null && UsesLeft > 0 && (Expires is null || Expires - now > TimeSpan.FromHours(1));
}

/// <summary>Something a friend sent: a song, video, album, playlist or artist, with a few words.</summary>
/// <param name="Name">Whoever sent it, by the name they had: it stays when they are no longer a friend.</param>
internal sealed record ReceivedItem(string Id, string From, string Name, CloudItem Item, string Note, DateTimeOffset? Sent, bool IsSeen)
{
    internal static ReceivedItem? Read(JsonObject json) => json.Text("letter_id") is not { } id || CloudItem.Read(json["item"]) is not { } item ? null
        : new(id, json.String("from"), json.Text("name") ?? "A friend", item, json.String("note"), json.Date("sent_ms"), json.Bool("seen"));
}

internal sealed record RoomInvite(string Id, string From, string Title, CloudItem? Item, DateTimeOffset? Sent)
{
    internal static RoomInvite? Read(JsonObject json) => json.Text("room") is not { } id ? null
        : new(id, json.String("from"), json.String("title"), CloudItem.Read(json["item"]), json.Date("sent_ms"));
}

/// <summary>The room this device is in: who is there, what plays and what comes next.</summary>
internal sealed class Room
{
    internal sealed record Person(string Id, string Name, string? Picture, bool IsMe)
    {
        internal static Person? Read(JsonObject json) => json.Text("account_id") is not { } id ? null
            : new(id, json.Text("name") ?? "Friend", json.Text("picture"), json.Bool("me"));
    }

    /// <summary>One song or video of the room's queue.</summary>
    /// <param name="Id">The occurrence, 16 bytes in hex.</param>
    /// <param name="AddedBy">The account that added it; null when it isn't said.</param>
    internal sealed record Entry(string Id, CloudItem Item, string? AddedBy)
    {
        internal static Entry? Read(JsonObject json) => json.Text("occurrence_id") is not { } id || CloudItem.Read(json["item"]) is not { } item ? null
            : new(id, item, json.Text("added_by"));
    }

    /// <summary>What the host last said is playing.</summary>
    internal sealed class Said(JsonObject json)
    {
        public long Version { get; } = json.Int("version");
        public Entry? Current { get; } = json.Object("current") is { } current ? Entry.Read(current) : null;
        public long PositionMs { get; } = json.Int("position_ms");
        public long AtServerMs { get; } = json.Int("at_server_ms");
        public bool IsPlaying { get; } = json.Bool("playing");
        public double Rate { get; } = json.Rate("rate_permille");
        public IReadOnlyList<Entry> Queue { get; } = json.List("queue", Entry.Read, e => e.Id);

        /// <summary>Where the room is, in seconds, at <paramref name="serverNow"/>, held inside the item.</summary>
        public double Position(long serverNow) =>
            FriendActivity.RunForward(PositionMs, AtServerMs, IsPlaying, Rate, serverNow, Current?.Item.DurationMs ?? 0);
    }

    /// <param name="Id">Its place in the chat: the lines have no ids of their own.</param>
    internal sealed record ChatLine(string Id, string From, string Text, DateTimeOffset? Sent);

    public required string Id { get; init; }
    public string Title { get; init; } = "";
    /// <summary>The host has let this device in; until then it is on its way there.</summary>
    public bool IsJoined { get; init; }
    /// <summary>The host's account.</summary>
    public string Host { get; init; } = "";
    public bool IsHosting { get; init; }
    /// <summary>Everyone may control and add; otherwise only the host.</summary>
    public bool IsOpen { get; init; }
    public IReadOnlyList<Person> Members { get; init; } = [];
    /// <summary>Accounts invited that haven't come.</summary>
    public IReadOnlyList<string> Invited { get; init; } = [];
    public Said? Playback { get; init; }
    public IReadOnlyList<ChatLine> Chat { get; init; } = [];
    public bool CanControl { get; init; }

    internal static Room? Read(JsonObject json)
    {
        if (json.Text("room") is not { } id) return null;
        Dictionary<string, int> seen = [];
        List<ChatLine> chat = [];
        foreach (var line in json.Rows("chat"))
        {
            if (line.Text("text") is not { } text) continue;
            var from = line.String("from");
            // The same person can say two things in one millisecond's rounding.
            var key = $"{from}:{line.Int("at_ms")}:{text}";
            seen[key] = seen.GetValueOrDefault(key) + 1;
            chat.Add(new($"{key}:{seen[key]}", from, text, line.Date("at_ms")));
        }
        return new()
        {
            Id = id, Title = json.String("title"), IsJoined = json["joined"] is null || json.Bool("joined"),
            Host = json.String("host"), IsHosting = json.Bool("hosting"), IsOpen = json.Bool("open_control"),
            Members = json.List("members", Person.Read, m => m.Id), Invited = json.Strings("invited"),
            Playback = json.Object("state") is { } state ? new(state) : null, CanControl = json.Bool("can_control"), Chat = chat,
        };
    }

    public Person? Member(string account) => Members.FirstOrDefault(m => m.Id == account);
    public IEnumerable<Person> Others => Members.Where(m => !m.IsMe);
    /// <summary>The host's name as the room knows it; null before its members came.</summary>
    public string? HostName => Member(Host)?.Name;
    /// <summary>A video to watch rather than a song to hear.</summary>
    public bool IsWatching => Playback?.Current?.Item.Kind == "video";
}

internal sealed record PlaylistInvite(string Id, string From, string Name, long Songs, DateTimeOffset? Sent)
{
    internal static PlaylistInvite? Read(JsonObject json) => json.Text("playlist") is not { } id ? null
        : new(id, json.String("from"), json.Text("name") ?? "Playlist", json.Int("songs"), json.Date("sent_ms"));
}

/// <summary>A playlist several friends keep together, as the list shows it; its songs come with <c>playlist_get</c>.</summary>
internal sealed class SharedPlaylist
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Summary { get; init; } = "";
    public string Owner { get; init; } = "";
    public bool IsMine { get; init; }
    public IReadOnlyList<string> Members { get; init; } = [];
    public IReadOnlyList<string> Invited { get; init; } = [];
    /// <summary>Every member's name by account, friends of this one or not.</summary>
    public IReadOnlyDictionary<string, string> Names { get; init; } = new Dictionary<string, string>();
    public long Songs { get; init; }
    public long ChangedMs { get; init; }

    internal static SharedPlaylist? Read(JsonObject json) => json.Text("playlist") is not { } id ? null : new()
    {
        Id = id, Name = json.Text("name") ?? "Playlist", Summary = json.String("summary"), Owner = json.String("owner"),
        IsMine = json.Bool("mine"), Members = json.Strings("members"), Invited = json.Strings("invited"),
        Names = (json.Object("names") ?? new JsonObject()).Where(n => n.Value is JsonValue v && v.TryGetValue<string>(out var name) && name.Length > 0)
            .ToDictionary(n => n.Key, n => n.Value!.GetValue<string>(), StringComparer.Ordinal),
        Songs = json.Int("songs"), ChangedMs = json.Int("changed_ms"),
    };

    /// <summary>Everyone in it, its owner first.</summary>
    public IEnumerable<string> Everyone => Members.Append(Owner).Where(m => m.Length > 0).Distinct().OrderBy(m => m == Owner ? 0 : 1);
}

internal sealed record BlendInvite(string Id, string From, DateTimeOffset? Sent)
{
    internal static BlendInvite? Read(JsonObject json) => json.Text("blend") is not { } id ? null : new(id, json.String("from"), json.Date("sent_ms"));
}

internal enum BlendPart { Both, Me, Them }

/// <summary>A week's playlist made from what two friends play.</summary>
/// <param name="With">The friend it is with, an account id.</param>
/// <param name="Week">Whole weeks since 1970: a new one is a new blend.</param>
/// <param name="NeedsSample">It waits for what this account plays most (<c>blend_sample</c>).</param>
internal sealed record Blend(string Id, string With, bool IsReady, long Week, IReadOnlyList<(CloudItem Item, BlendPart From)> Songs, int MatchPercent, bool NeedsSample)
{
    internal static Blend? Read(JsonObject json)
    {
        if (json.Text("blend") is not { } id) return null;
        HashSet<string> seen = [];
        List<(CloudItem, BlendPart)> songs = [];
        foreach (var row in json.Rows("songs"))
            if (CloudItem.Read(row["item"]) is { } item && seen.Add(item.Id))
                songs.Add((item, row.String("from") switch { "me" => BlendPart.Me, "them" => BlendPart.Them, _ => BlendPart.Both }));
        return new(id, json.String("with"), json.String("status") == "ready", json.Int("week"), songs,
            (int)Math.Clamp(json.Int("match_percent"), 0, 100), json.Bool("needs_sample"));
    }
}

/// <summary>One JSON object, read by field with a default for whatever is missing or of another type.</summary>
internal static class FriendsJson
{
    internal static string? Text(this JsonObject json, string key) => CloudInbox.Text(json, key) is { Length: > 0 } text ? text : null;
    internal static string String(this JsonObject json, string key) => CloudInbox.Text(json, key) ?? "";
    internal static bool Bool(this JsonObject json, string key) => json[key] is JsonValue value && value.TryGetValue<bool>(out var on) && on;

    internal static long Int(this JsonObject json, string key)
    {
        if (json[key] is not JsonValue value) return 0;
        if (value.TryGetValue<long>(out var whole)) return whole;
        if (value.TryGetValue<int>(out var small)) return small;
        return value.TryGetValue<double>(out var real) && double.IsFinite(real) ? (long)Math.Clamp(real, long.MinValue, 9e18) : 0;
    }

    internal static JsonObject? Object(this JsonObject json, string key) => json[key] as JsonObject;
    internal static IEnumerable<JsonObject> Rows(this JsonObject json, string key) => (json[key] as JsonArray)?.OfType<JsonObject>() ?? [];
    internal static string[] Strings(this JsonObject json, string key) =>
        (json[key] as JsonArray)?.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var text) ? text : null).OfType<string>().ToArray() ?? [];

    internal static DateTimeOffset? Date(this JsonObject json, string key)
    {
        var ms = json.Int(key);
        return ms is > 0 and < 253_402_300_800_000 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
    }

    /// <summary>A rate in thousandths; one that is missing plays at its own speed.</summary>
    internal static double Rate(this JsonObject json, string key) => json.Int(key) is > 0 and var permille ? permille / 1000.0 : 1;

    /// <summary>The entries that could be read, each id once.</summary>
    internal static T[] List<T>(this JsonObject json, string key, Func<JsonObject, T?> read, Func<T, string> id) where T : class
    {
        HashSet<string> seen = [];
        return json.Rows(key).Select(read).OfType<T>().Where(item => seen.Add(id(item))).ToArray();
    }
}
