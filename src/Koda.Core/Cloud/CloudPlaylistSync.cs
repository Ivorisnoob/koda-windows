using System.Text.Json.Nodes;

namespace Koda.Core.Cloud;

public sealed partial class CloudAccount
{
    private static string PlaylistId(Guid id) => id.ToString().ToUpperInvariant();
    private bool ModernPlaylists => _serverCollections.Contains("own_playlists");

    private Dictionary<string, JsonObject> ReadPlaylistReplica()
    {
        if (ModernPlaylists)
            return (Playlists("playlists.list")["playlists"]?.AsArray() ?? new JsonArray())
                .OfType<JsonObject>().ToDictionary(row => Need(row, "id"), StringComparer.Ordinal);
        var entries = _replica.Snapshot("playlists")["items"]!.AsArray().OfType<JsonObject>();
        return entries.Where(row => row["v"] is JsonObject)
            .ToDictionary(row => Need(row, "k"), row => row["v"]!.AsObject(), StringComparer.Ordinal);
    }

    private void WriteLibraryPlaylist(string id, UserPlaylist? draft, JsonObject? held)
    {
        if (!ModernPlaylists)
        {
            WriteChange("playlists", id, draft is null ? null : CloudLibraryCodec.LegacyPlaylist(draft));
            return;
        }

        // Windows doesn't edit the description or offline mark here. Keep the shared
        // values so a rename or reorder from Windows doesn't erase either field.
        var offline = held?["offline"]?.GetValue<bool>() == true;
        var summary = held is null ? null : Str(held, "summary");
        Playlists("playlists.edit", new()
        {
            ["account"] = Handle, ["now_ms"] = Now, ["id"] = id,
            ["playlist"] = draft is null ? null : CloudLibraryCodec.OwnPlaylist(draft, offline, summary),
        });
    }

    private void ImportLocalPlaylists(Library.CloudLibraryView view)
    {
        var remote = ReadPlaylistReplica();
        var snapshot = ModernPlaylists
            ? JsonNode.Parse(Convert.FromBase64String(Need(Playlists("playlists.snapshot", new() { ["collection"] = "own_playlists" }), "body")))!.AsObject()
            : _replica.Snapshot("playlists");
        var deleted = snapshot["items"]?.AsArray().OfType<JsonObject>()
            .Where(row => row.ContainsKey("v") && row["v"] is null).Select(row => Need(row, "k")).ToHashSet(StringComparer.Ordinal)
            ?? new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, playlist) in view.Playlists)
        {
            var key = PlaylistId(id);
            if (remote.ContainsKey(key)) continue;
            if (deleted.Contains(ModernPlaylists ? key + "/created" : key))
            {
                _playlistMirror[key] = CloudLibraryCodec.LegacyPlaylist(playlist);
                continue;
            }
            WriteLibraryPlaylist(key, playlist, null);
        }
    }

    private void StageLibraryPlaylists(Library.CloudLibraryView view)
    {
        var remote = ReadPlaylistReplica();
        foreach (var (id, local) in view.Playlists)
        {
            var key = PlaylistId(id);
            var value = CloudLibraryCodec.LegacyPlaylist(local);
            if (JsonNode.DeepEquals(value, _playlistMirror[key])) continue;
            remote.TryGetValue(key, out var held);
            var readable = held is null ? null : CloudLibraryCodec.ReadPlaylist(id, held, ModernPlaylists);
            if (readable is null || !JsonNode.DeepEquals(value, CloudLibraryCodec.LegacyPlaylist(readable)))
                WriteLibraryPlaylist(key, local, held);
            _playlistMirror[key] = value;
        }

        foreach (var key in _playlistMirror.Select(p => p.Key).ToArray())
        {
            if (!Guid.TryParse(key, out var id) || view.Playlists.ContainsKey(id)) continue;
            if (remote.TryGetValue(key, out var held)) WriteLibraryPlaylist(key, null, held);
            _playlistMirror.Remove(key);
        }
        Save();
    }

    private void ApplyLibraryPlaylists(Library library, Library.CloudLibraryView view)
    {
        var remote = ReadPlaylistReplica();
        foreach (var (key, value) in remote)
        {
            if (!Guid.TryParse(key, out var id) || CloudLibraryCodec.ReadPlaylist(id, value, ModernPlaylists) is not { } playlist)
                continue;
            if (library.ApplyCloudPlaylist(_folder, view, id, playlist))
                _playlistMirror[key] = CloudLibraryCodec.LegacyPlaylist(playlist);
        }
        foreach (var key in _playlistMirror.Select(p => p.Key).ToArray())
        {
            if (remote.ContainsKey(key) || !Guid.TryParse(key, out var id)) continue;
            if (library.ApplyCloudPlaylist(_folder, view, id, null)) _playlistMirror.Remove(key);
        }
        Save();
    }
}
