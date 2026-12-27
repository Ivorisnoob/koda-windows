using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Koda.Core.Cloud;

internal sealed record CloudItem(string Kind, string Id, string Title, string Artist, string? ArtworkUrl, long? DurationMs)
{
    public JsonObject Write() => new()
    {
        ["kind"] = Kind, ["youtube_id"] = Id, ["title"] = Title, ["artist"] = Artist,
        ["artwork_url"] = ArtworkUrl, ["duration_ms"] = DurationMs,
    };

    /// <summary>A song to hear: a music video played as a song is one too, since in a room a video means watching.</summary>
    public static CloudItem Of(Song song) => new("song", song.Id, song.Title, song.ArtistLine, song.Artwork?.Url.ToString(),
        song.Duration is { } seconds && double.IsFinite(seconds) ? (long)(seconds * 1000) : null);

    /// <summary>A video to watch.</summary>
    public static CloudItem Of(Video.Video video) => new("video", video.Id, video.Title, video.Channel?.Name ?? "", video.ThumbnailUrl.ToString(),
        video.Duration is { } seconds && double.IsFinite(seconds) ? (long)(seconds * 1000) : null);

    public static CloudItem? Read(JsonNode? json)
    {
        if (json is not JsonObject value || CloudInbox.Text(value, "kind") is not ("song" or "video" or "album" or "playlist" or "artist") ||
            CloudInbox.Text(value, "youtube_id") is not { Length: > 0 and <= 256 } id
            || !id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')) return null;
        var art = CloudInbox.Text(value, "artwork_url");
        if (!Uri.TryCreate(art, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length != 0) art = null;
        return new(CloudInbox.Text(value, "kind")!, id, CloudInbox.Text(value, "title") ?? "",
            CloudInbox.Text(value, "artist") ?? "", art, CloudInbox.Number(value, "duration_ms"));
    }
}

internal sealed record CloudDelivery(string Key, string Action, CloudItem Item, long SentMs);

internal static class CloudInbox
{
    private const long TenMinutes = 600_000;
    private const long ThirtyDays = 30L * 24 * 60 * 60 * 1000;

    internal static string? Text(JsonObject row, string key) => row[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    internal static long? Number(JsonObject row, string key) => row[key] is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;
    internal static bool ValidId(string text) => text.Length == 32 && text.All(ch => char.IsAsciiHexDigit(ch) && !char.IsUpper(ch));

    internal static (string key, JsonObject value) Make(string to, string action, CloudItem item, long now)
    {
        if (!ValidId(to) || action is not ("play_item" or "open_item") || CloudItem.Read(item.Write()) is null)
            throw new ArgumentException("Invalid Cloud send.");
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        return ($"send:{id}", new()
        {
            ["to"] = to, ["action"] = action, ["item"] = item.Write(), ["sent_ms"] = now,
        });
    }

    internal static (IReadOnlyList<string> consumed, IReadOnlyList<CloudDelivery> deliveries) Ready(JsonObject snapshot, string target, long now)
    {
        List<string> consumed = [];
        List<CloudDelivery> deliveries = [];
        if (!ValidId(target) || snapshot["items"] is not JsonArray items) return (consumed, deliveries);
        foreach (var row in items.OfType<JsonObject>())
        {
            if (Text(row, "k") is not { } key || !key.StartsWith("send:", StringComparison.Ordinal) || !ValidId(key[5..])
                || row["v"] is not JsonObject value || Text(value, "to") != target
                || Text(value, "action") is not ("play_item" or "open_item")
                || Number(value, "sent_ms") is not { } sent || sent < 0 || CloudItem.Read(value["item"]) is not { } item)
                continue;
            consumed.Add(key);
            var age = now - sent;
            if (age > ThirtyDays) continue;
            var action = Text(value, "action")!;
            if (age > TenMinutes && action == "play_item") action = "open_item";
            deliveries.Add(new(key, action, item, sent));
        }
        return (consumed, deliveries.OrderBy(x => x.SentMs).ThenBy(x => x.Key, StringComparer.Ordinal).ToArray());
    }
}
