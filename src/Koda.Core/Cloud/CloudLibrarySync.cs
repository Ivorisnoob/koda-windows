using System.Text.Json.Nodes;

namespace Koda.Core.Cloud;

public sealed partial class CloudAccount
{
    private Dictionary<string, JsonNode?> RemoteLikes()
    {
        var items = _replica.Snapshot("likes")["items"]!.AsArray();
        return items.OfType<JsonObject>().ToDictionary(row => Need(row, "k"), row => row["v"]?.DeepClone(), StringComparer.Ordinal);
    }

    private void StageLibraryLikes(Library.CloudLibraryView local)
    {
        var remote = RemoteLikes();
        foreach (var key in local.Likes.Keys.Concat(_likesMirror.Select(x => x.Key)).Distinct(StringComparer.Ordinal).ToArray())
        {
            local.Likes.TryGetValue(key, out var current);
            var before = _likesMirror[key];
            if (JsonNode.DeepEquals(current, before)) continue;

            // A remote write already applied just before a restart doesn't need to be echoed.
            // Metadata may differ in fields this client cannot display; compare its readable form.
            if (!remote.TryGetValue(key, out var visible) || !JsonNode.DeepEquals(current, Readable(key, visible)))
                WriteChange("likes", key, current);
            if (current is null) _likesMirror.Remove(key);
            else _likesMirror[key] = current.DeepClone();
        }
        Save();
    }

    private void ApplyLibraryLikes(Library library, Library.CloudLibraryView local)
    {
        var remote = RemoteLikes();
        var changes = new List<Library.CloudLikeChange>();
        foreach (var (key, value) in remote)
        {
            var readable = Readable(key, value);
            // A malformed unknown item is not a deletion.
            if (value is not null && readable is null) continue;
            local.Likes.TryGetValue(key, out var current);
            if (JsonNode.DeepEquals(current, readable)) continue;
            changes.Add(new(key, readable));
        }
        var applied = library.ApplyCloudLikes(_folder, local, changes);
        foreach (var delta in changes)
        {
            if (!applied.Contains(delta.Key)) continue;
            if (delta.Value is null) _likesMirror.Remove(delta.Key);
            else _likesMirror[delta.Key] = delta.Value.DeepClone();
        }
        Save();
    }

    private Dictionary<string, JsonNode?> RemoteHistory() =>
        _replica.Snapshot("history")["items"]!.AsArray().OfType<JsonObject>()
            .ToDictionary(row => Need(row, "k"), row => row["v"], StringComparer.Ordinal);

    private void StageLibraryHistory(Library.CloudLibraryView view)
    {
        var remote = RemoteHistory();
        _historyJoinedAt ??= Now;
        foreach (var play in view.Plays)
        {
            var key = Library.CloudPlayKey(play);
            if (!remote.TryGetValue(key, out var old)
                || play.HeardMilliseconds > (old is JsonObject row ? CloudInbox.Number(row, "heard_ms") : null).GetValueOrDefault())
                WriteChange("history", key, CloudLibraryCodec.WritePlay(play));
        }
        foreach (var clear in view.Clears)
            if (clear.RecordedAt >= _historyJoinedAt.Value && !remote.ContainsKey(clear.Key))
                WriteChange("history", clear.Key, clear.Write());
        Save();
    }

    private void ApplyLibraryHistory(Library library, Library.CloudLibraryView view)
    {
        var clears = RemoteHistory().Where(pair => pair.Key.StartsWith("clear:", StringComparison.Ordinal))
            .Select(pair => pair.Value).OfType<JsonObject>()
            .Select(row => new Library.CloudHistoryClear(
                CloudInbox.Number(row, "from") ?? 0, CloudInbox.Number(row, "to") ?? 0, CloudInbox.Text(row, "song"), 0));
        library.ApplyCloudHistory(_folder, view, _replica.VisibleHistory(), clears);
    }

    private string? RemoteProfileName()
    {
        var items = _replica.Snapshot("profile")["items"]!.AsArray();
        var row = items.OfType<JsonObject>().FirstOrDefault(x => Str(x, "k") == "name");
        var name = row?["v"] is JsonObject value ? Str(value, "name") : null;
        return name is not null && System.Text.Encoding.UTF8.GetByteCount(name) is >= 1 and <= 64 ? name : null;
    }

    private void StageProfileName(string name)
    {
        // A joining device must take the account name before it can publish a local rename.
        if (!_canSeedName && _profileNameMirror is null) return;
        if (string.IsNullOrWhiteSpace(name)) return;
        var title = DeviceName(name);
        if (title != _profileNameMirror && title != RemoteProfileName())
        {
            WriteChange("profile", "name", new JsonObject { ["name"] = title });
            Save();
        }
    }

    private void ApplyProfileName(string localName, Func<string, string, bool> adopt)
    {
        if (RemoteProfileName() is not { } remote) return;
        if (!adopt(localName, remote)) return;
        _profileNameMirror = remote;
        _canSeedName = false;
        Save();
    }

    private static JsonObject? Readable(string key, JsonNode? value)
    {
        if (value is null) return null;
        if (key.StartsWith("song:", StringComparison.Ordinal) && CloudLibraryCodec.Read<Song>(value) is { } song)
            return CloudLibraryCodec.WriteSong(song);
        if (key.StartsWith("album:", StringComparison.Ordinal) && CloudLibraryCodec.Read<AlbumSummary>(value) is { } album)
            return CloudLibraryCodec.WriteAlbum(album);
        if (key.StartsWith("playlist:", StringComparison.Ordinal) && CloudLibraryCodec.Read<PlaylistSummary>(value) is { } playlist)
            return CloudLibraryCodec.WritePlaylist(playlist);
        if (key.StartsWith("artist:", StringComparison.Ordinal) && CloudLibraryCodec.Read<ArtistSummary>(value) is { } artist)
            return CloudLibraryCodec.WriteArtist(artist);
        return null;
    }
}
