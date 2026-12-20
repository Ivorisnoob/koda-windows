using System.Text.Json.Nodes;

namespace Koda.Core.Cloud;

public sealed partial class CloudAccount
{
    public Task<IReadOnlySet<string>> ReadOfflineMarksAsync(CancellationToken ct = default) => Serial(() =>
    {
        HashSet<string> marks = new(StringComparer.Ordinal);
        if (_serverCollections.Contains("keep_offline"))
        {
            var likes = RemoteLikes();
            var marksOnServer = _replica.Snapshot("keep_offline")["items"]!.AsArray();
            foreach (var row in marksOnServer.OfType<JsonObject>())
            {
                var key = Str(row, "k");
                if (key is null || likes.GetValueOrDefault(key) is null || row["v"] is not JsonObject wrapper
                    || !Flag(wrapper, "offline")) continue;
                if (key.StartsWith("album:", StringComparison.Ordinal) || key.StartsWith("playlist:", StringComparison.Ordinal)) marks.Add(key);
            }
        }
        if (ModernPlaylists)
            foreach (var (id, value) in ReadPlaylistReplica())
                if (Guid.TryParse(id, out _) && Flag(value, "offline")) marks.Add("own:" + id);
        return Task.FromResult<IReadOnlySet<string>>(marks);
    }, ct);

    public Task SetOfflineMarkAsync(string key, bool keep, CancellationToken ct = default) => Serial(async () =>
    {
        await ReadCollections(ct);
        _usesReplica = true;
        if (key.StartsWith("own:", StringComparison.Ordinal) && Guid.TryParse(key[4..], out var id))
        {
            if (!ModernPlaylists) throw new CloudException("unsupported_collection", "This server doesn't support keeping own playlists offline.");
            var identifier = PlaylistId(id);
            var held = ReadPlaylistReplica().GetValueOrDefault(identifier);
            var playlist = CloudLibraryCodec.ReadPlaylist(id, held, modern: true);
            if (playlist is null) throw new CloudException("playlist_missing", "Sync this playlist before marking it offline.");
            Playlists("playlists.edit", new()
            {
                ["account"] = Handle, ["now_ms"] = Now, ["id"] = identifier,
                ["playlist"] = CloudLibraryCodec.OwnPlaylist(playlist, keep, held is null ? null : Str(held, "summary")),
            });
        }
        else if (key.StartsWith("album:", StringComparison.Ordinal) || key.StartsWith("playlist:", StringComparison.Ordinal))
        {
            if (keep && RemoteLikes().GetValueOrDefault(key) is null)
                throw new CloudException("unsaved", "Save and sync this item before marking it offline.");
            WriteChange("keep_offline", key, keep ? new JsonObject { ["offline"] = true } : null);
        }
        else throw new ArgumentException("Not a Cloud offline collection key.", nameof(key));

        Save();
        return true;
    }, ct);

    private void ClearUnsavedOfflineMarks()
    {
        if (!_serverCollections.Contains("keep_offline")) return;
        var likes = RemoteLikes();
        var items = _replica.Snapshot("keep_offline")["items"]!.AsArray();
        foreach (var row in items.OfType<JsonObject>())
        {
            var key = Str(row, "k");
            if (key is null || row["v"] is null || !likes.TryGetValue(key, out var like) || like is not null) continue;
            // Only write a removal when a definite likes tombstone exists, never because a
            // first pull hasn't yet seen all saved items.
            if (key.StartsWith("album:", StringComparison.Ordinal) || key.StartsWith("playlist:", StringComparison.Ordinal))
                WriteChange("keep_offline", key, null);
        }
        Save();
    }
}
