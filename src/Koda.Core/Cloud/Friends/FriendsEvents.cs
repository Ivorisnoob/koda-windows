using System.Text.Json.Nodes;

namespace Koda.Core.Cloud;

/// <summary>
/// Something the client says happened (<c>events</c> of <c>friends.done</c>, <c>friends.act</c>
/// and the live <c>friends</c> answer). One this version doesn't know reads as
/// <see cref="Changed"/>: the state is read again either way.
/// </summary>
internal abstract record FriendsEvent
{
    internal sealed record Changed : FriendsEvent;
    /// <summary>An action refused: its name, the code, how long to wait, and the ids it was about.</summary>
    internal sealed record Refused(string Action, string Code, long? RetryAfterMs, IReadOnlyDictionary<string, string> Ids) : FriendsEvent;
    internal sealed record InviteReady(string Invite) : FriendsEvent;
    internal sealed record RequestSent : FriendsEvent;
    internal sealed record RequestReceived(string Request, string Name) : FriendsEvent;
    internal sealed record FriendAdded(string Account, string Name) : FriendsEvent;
    internal sealed record ItemReceived(string Letter, string From, string Name, CloudItem Item, string Note) : FriendsEvent;
    internal sealed record RoomInvited(string Room, string From, string Name, string Title) : FriendsEvent;
    internal sealed record RoomJoined(string Room) : FriendsEvent;
    internal sealed record RoomChanged(string Room) : FriendsEvent;
    internal sealed record RoomEnded(string Room, string Reason) : FriendsEvent;
    /// <summary>To the host: someone asked to come in and there was no space.</summary>
    internal sealed record RoomFull(string Room, string Account, string Name) : FriendsEvent;
    internal sealed record RoomHost(string Room, bool IsHosting) : FriendsEvent;
    /// <summary>The host carries it out, then says how the room is now.</summary>
    internal sealed record CommandReceived(RoomCommand Command, string Room, string From) : FriendsEvent;
    internal sealed record RoomReaction(string Room, string From, string Emoji) : FriendsEvent;
    internal sealed record RoomMessage(string Room, string From, string Text) : FriendsEvent;
    /// <param name="Name">The friend's name; <paramref name="Title"/> is the playlist's.</param>
    internal sealed record PlaylistInvited(string Playlist, string From, string Name, string Title) : FriendsEvent;
    internal sealed record PlaylistChanged(string Playlist) : FriendsEvent;
    internal sealed record PlaylistGone(string Playlist, string Name) : FriendsEvent;
    internal sealed record BlendInvited(string Blend, string From, string Name) : FriendsEvent;
    internal sealed record BlendReady(string Blend, string With) : FriendsEvent;
    internal sealed record SecurityWarning(string Account, string Name) : FriendsEvent;

    internal static FriendsEvent[] ReadAll(JsonNode? events) => (events as JsonArray)?.OfType<JsonObject>().Select(Read).ToArray() ?? [];

    internal static FriendsEvent Read(JsonObject json)
    {
        var name = json.Text("name") ?? (json.Text("username") is { } user ? "@" + user : "A friend");
        string room = json.String("room"), from = json.String("from");
        switch (json.String("type"))
        {
            case "error":
                var ids = json.Where(field => field.Key is not ("type" or "action" or "code"))
                    .Where(field => field.Value is JsonValue value && value.TryGetValue<string>(out _))
                    .ToDictionary(field => field.Key, field => field.Value!.GetValue<string>(), StringComparer.Ordinal);
                return new Refused(json.String("action"), json.String("code"), json["retry_after_ms"] is null ? null : json.Int("retry_after_ms"), ids);
            case "invite_ready": return new InviteReady(json.String("invite_id"));
            case "request_sent": return new RequestSent();
            case "request_received": return new RequestReceived(json.String("request_id"), name);
            case "friend_added": return new FriendAdded(json.String("account_id"), name);
            case "item_received" when CloudItem.Read(json["item"]) is { } item:
                return new ItemReceived(json.String("letter_id"), from, name, item, json.String("note"));
            case "room_invited": return new RoomInvited(room, from, name, json.String("title"));
            case "room_joined": return new RoomJoined(room);
            case "room_changed": return new RoomChanged(room);
            case "room_ended": return new RoomEnded(room, json.String("reason"));
            case "room_full": return new RoomFull(room, json.String("account_id"), name);
            case "room_host": return new RoomHost(room, json.Bool("hosting"));
            case "room_command" when RoomCommand.Read(json) is { } command: return new CommandReceived(command, room, from);
            case "room_reaction" when json.Text("emoji") is { } emoji: return new RoomReaction(room, from, emoji);
            case "room_message" when json.Text("text") is { } text: return new RoomMessage(room, from, text);
            // Here `name` is the playlist's; the friend's is `by`.
            case "playlist_invited":
                return new PlaylistInvited(json.String("playlist"), from, json.Text("by") ?? "A friend", json.Text("name") ?? "a playlist");
            case "playlist_changed": return new PlaylistChanged(json.String("playlist"));
            case "playlist_gone": return new PlaylistGone(json.String("playlist"), json.Text("name") ?? "Playlist");
            case "blend_invited": return new BlendInvited(json.String("blend"), from, name);
            case "blend_ready": return new BlendReady(json.String("blend"), json.String("with"));
            case "security_warning": return new SecurityWarning(json.String("account_id"), name);
            default: return new Changed();
        }
    }
}

/// <summary>What someone in a room asks of what everyone hears (<c>room_command</c>): sent by a member, carried out by the host.</summary>
internal abstract record RoomCommand
{
    internal sealed record Play : RoomCommand;
    internal sealed record Pause : RoomCommand;
    internal sealed record Next : RoomCommand;
    internal sealed record Previous : RoomCommand;
    internal sealed record Seek(long PositionMs) : RoomCommand;
    internal sealed record Add(CloudItem Item, bool PlayNext) : RoomCommand;
    internal sealed record Move(string Entry, int To) : RoomCommand;
    internal sealed record Remove(string Entry) : RoomCommand;
    internal sealed record PlayItem(CloudItem Item) : RoomCommand;

    /// <summary>A command as the host's client passes it on; null for one this version doesn't know.</summary>
    internal static RoomCommand? Read(JsonObject json)
    {
        // The fields sit beside the command's name; one level down is read as well.
        var fields = json.Object("fields") ?? json.Object("params") ?? new JsonObject();
        JsonObject At(string key) => json[key] is null ? fields : json;
        var item = CloudItem.Read(At("item")["item"]) is { Kind: "song" or "video" } read ? read : null;
        var entry = At("occurrence_id").Text("occurrence_id");
        return json.String("command") switch
        {
            "play" => new Play(),
            "pause" => new Pause(),
            "next" => new Next(),
            "previous" => new Previous(),
            "seek" => new Seek(Math.Max(0, At("position_ms").Int("position_ms"))),
            "queue_add" when item is not null => new Add(item, At("play_next").Bool("play_next")),
            "queue_move" when entry is not null => new Move(entry, (int)Math.Clamp(At("to_index").Int("to_index"), 0, int.MaxValue)),
            "queue_remove" when entry is not null => new Remove(entry),
            "play_item" when item is not null => new PlayItem(item),
            _ => null,
        };
    }

    /// <summary>The action's own params, every field Live gives a command present.</summary>
    internal JsonObject Params()
    {
        var name = this switch
        {
            Play => "play", Pause => "pause", Next => "next", Previous => "previous", Seek => "seek",
            Add => "queue_add", Move => "queue_move", Remove => "queue_remove", _ => "play_item",
        };
        return new()
        {
            ["command"] = name,
            ["position_ms"] = this is Seek seek ? seek.PositionMs : 0L,
            ["item"] = this switch { Add add => add.Item.Write(), PlayItem play => play.Item.Write(), _ => null },
            ["occurrence_id"] = this switch { Move move => move.Entry, Remove remove => remove.Entry, _ => null },
            ["to_index"] = this is Move to ? to.To : 0,
            ["play_next"] = this is Add { PlayNext: true },
        };
    }
}

/// <summary>What a member's player should do to be with the room: the answer of <c>room_follow</c>. Positions are in seconds.</summary>
internal abstract record RoomStep
{
    internal sealed record Nothing : RoomStep;
    internal sealed record SetRate(double Rate) : RoomStep;
    internal sealed record Seek(double Position) : RoomStep;
    internal sealed record Play : RoomStep;
    internal sealed record Pause : RoomStep;
    internal sealed record Load(CloudItem Item, double Position, bool Playing) : RoomStep;
    internal sealed record Stop : RoomStep;

    internal static RoomStep Read(JsonObject answer)
    {
        var position = Math.Max(0, answer.Int("position_ms")) / 1000.0;
        return answer.String("do") switch
        {
            "rate" => new SetRate(answer.Rate("rate_permille")),
            "seek" => new Seek(position),
            "play" => new Play(),
            "pause" => new Pause(),
            // Nothing readable to load leaves the player be.
            "load" when CloudItem.Read(answer["item"]) is { Kind: "song" or "video" } item => new Load(item, position, answer.Bool("playing")),
            "stop" => new Stop(),
            _ => new Nothing(),
        };
    }
}

/// <summary>
/// The rate a member's player holds between the client's answers. The client says a rate once and
/// then nothing while it should be held, and a player that was still starting when it was said
/// didn't take it, so every answer without news says it again. Playing anew ends it.
/// </summary>
internal sealed class RoomPace
{
    private double _rate = 1;

    internal RoomStep Adjust(RoomStep step)
    {
        switch (step)
        {
            case RoomStep.SetRate asked: _rate = asked.Rate; return step;
            case RoomStep.Nothing: return new RoomStep.SetRate(_rate);
            case RoomStep.Seek: return step;
            default: _rate = 1; return step;
        }
    }
}
