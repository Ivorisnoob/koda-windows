using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Koda.Core.Cloud;

internal static class CloudLibraryCodec
{
    private static readonly JsonSerializerOptions Codec = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        IgnoreReadOnlyProperties = false,
    };
    private static readonly DateTimeOffset FoundationEpoch = new(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);

    internal static JsonObject WriteSong(Song song) => Write(song);
    internal static JsonObject WriteAlbum(AlbumSummary album) => Write(album);
    internal static JsonObject WriteArtist(ArtistSummary artist) => Write(artist);
    internal static JsonObject WritePlaylist(PlaylistSummary playlist) => Write(playlist with { Id = NormalizePlaylist(playlist.Id) });

    private static JsonObject Write<T>(T value)
    {
        var body = JsonSerializer.SerializeToNode(value, Codec)!.AsObject();
        body["artwork"]?.AsObject().Remove("isLandscape");
        if (body["artwork"] is null && body.ContainsKey("artwork")) body.Remove("artwork");
        return body;
    }

    internal static string NormalizePlaylist(string id) => id.StartsWith("VL", StringComparison.Ordinal) ? id[2..] : id;

    internal static T? Read<T>(JsonNode? node) where T : class
    {
        if (node is not JsonObject body) return null;
        try
        {
            var cleaned = body.DeepClone().AsObject();
            if (cleaned["artwork"] is JsonObject art)
            {
                var text = CloudInbox.Text(art, "url");
                if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme != "https" || url.UserInfo.Length != 0)
                    cleaned.Remove("artwork");
            }

            var decoded = cleaned.Deserialize<T>(Codec);
            return decoded switch
            {
                Song s when !ValidItemId(s.Id) || s.Title is null || s.ArtistLine is null || s.Artists is null => null,
                AlbumSummary a when !ValidItemId(a.Id) || a.Title is null || a.ArtistLine is null || a.Artists is null => null,
                PlaylistSummary p when !ValidItemId(p.Id) || p.Title is null => null,
                ArtistSummary a when !ValidItemId(a.Id) || a.Name is null => null,
                _ => decoded,
            };
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private static bool ValidItemId(string? id) => id is { Length: > 0 and <= 256 }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    internal static JsonObject LegacyPlaylist(UserPlaylist playlist) => new()
    {
        ["name"] = playlist.Name,
        ["songs"] = new JsonArray(playlist.Songs.Select(s => (JsonNode?)WriteSong(s)).ToArray()),
        ["created"] = (playlist.Created - FoundationEpoch).TotalSeconds,
    };

    internal static JsonObject OwnPlaylist(UserPlaylist playlist, bool offline, string? summary) => new()
    {
        ["name"] = playlist.Name, ["summary"] = summary, ["offline"] = offline,
        ["songs"] = new JsonArray(playlist.Songs.Select(s => (JsonNode?)WriteSong(s)).ToArray()),
        ["created_ms"] = playlist.Created.ToUnixTimeMilliseconds(),
    };

    internal static UserPlaylist? ReadPlaylist(Guid id, JsonNode? value, bool modern)
    {
        if (value is not JsonObject body || CloudInbox.Text(body, "name") is not { } name || body["songs"] is not JsonArray rows)
            return null;
        var songs = rows.Select(Read<Song>).ToArray();
        if (songs.Any(s => s is null)) return null; // Never replace a playlist with only the readable half.
        try
        {
            DateTimeOffset time;
            if (modern)
                time = DateTimeOffset.FromUnixTimeMilliseconds(CloudInbox.Number(body, "created_ms") ?? 0);
            else if (body["created"] is JsonValue seconds && seconds.TryGetValue<double>(out var created) && double.IsFinite(created))
                time = FoundationEpoch.AddSeconds(created);
            else return null;
            return new(id, name, [.. songs.Cast<Song>()], time, time);
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    internal static JsonObject WritePlay(PlayEvent play) => new()
    {
        ["song"] = WriteSong(play.Song),
        ["at"] = play.Date.ToUnixTimeMilliseconds(),
        ["heard_ms"] = play.HeardMilliseconds,
    };
}
