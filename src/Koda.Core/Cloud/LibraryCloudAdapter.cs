using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Koda.Core.Cloud;

namespace Koda.Core;

public sealed partial class Library
{
    internal sealed record CloudLibraryView(
        IReadOnlyDictionary<string, JsonObject> Likes,
        IReadOnlyDictionary<Guid, UserPlaylist> Playlists,
        PlayEvent[] Plays,
        CloudHistoryClear[] Clears);
    internal sealed record CloudLikeChange(string Key, JsonNode? Value);

    internal CloudLibraryView? CaptureCloudView(string folder)
    {
        lock (_lock)
        {
            if (!IsCloudFolder(folder)) return null;
            return new(WriteLikes(), _s.UserPlaylists.ToDictionary(x => x.Id), [.. _history], [.. _s.CloudHistoryClears]);
        }
    }

    private bool IsCloudFolder(string folder) => _file is not null
        && string.Equals(Path.GetFullPath(_file), Path.GetFullPath(Path.Combine(folder, "library.json")),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private Dictionary<string, JsonObject> WriteLikes()
    {
        var output = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var song in _s.Liked) output.TryAdd("song:" + song.Id, CloudLibraryCodec.WriteSong(song));
        foreach (var album in _s.Albums) output.TryAdd("album:" + album.Id, CloudLibraryCodec.WriteAlbum(album));
        foreach (var list in _s.Playlists) output.TryAdd("playlist:" + CloudLibraryCodec.NormalizePlaylist(list.Id), CloudLibraryCodec.WritePlaylist(list));
        foreach (var artist in _s.Artists) output.TryAdd("artist:" + artist.Id, CloudLibraryCodec.WriteArtist(artist));
        return output;
    }

    // Compare before and after in the same lock as user edits. A late network reply may
    // not replace an item the user changed meanwhile or apply to a switched profile.
    internal IReadOnlySet<string> ApplyCloudLikes(string folder, CloudLibraryView atRequest, IEnumerable<CloudLikeChange> changes)
    {
        var processed = new HashSet<string>(StringComparer.Ordinal);
        var changed = false;
        lock (_lock)
        {
            if (!IsCloudFolder(folder)) return processed;
            var now = WriteLikes();
            foreach (var delta in changes)
            {
                atRequest.Likes.TryGetValue(delta.Key, out var expected);
                now.TryGetValue(delta.Key, out var current);
                if (!JsonNode.DeepEquals(expected, current)) continue;
                var separator = delta.Key.IndexOf(':');
                if (separator < 1 || separator == delta.Key.Length - 1) continue;
                var id = delta.Key[(separator + 1)..];
                bool applied;
                switch (delta.Key[..separator])
                {
                    case "song": applied = Update(_s.Liked, id, delta.Value, song => song.Id); break;
                    case "album": applied = Update(_s.Albums, id, delta.Value, album => album.Id); break;
                    case "playlist": applied = Update(_s.Playlists, id, delta.Value, playlist => CloudLibraryCodec.NormalizePlaylist(playlist.Id)); break;
                    case "artist": applied = Update(_s.Artists, id, delta.Value, artist => artist.Id); break;
                    default: continue;
                }
                if (!applied) continue;
                processed.Add(delta.Key);
                changed |= !JsonNode.DeepEquals(current, delta.Value);
            }
            if (changed) SaveLocked();
        }
        if (changed) AnnounceCloudLibraryChange();
        return processed;
    }

    internal bool ApplyCloudPlaylist(string folder, CloudLibraryView atRequest, Guid id, UserPlaylist? newValue)
    {
        var changed = false;
        lock (_lock)
        {
            if (!IsCloudFolder(folder)) return false;
            var index = _s.UserPlaylists.FindIndex(x => x.Id == id);
            var existing = index >= 0 ? _s.UserPlaylists[index] : null;
            atRequest.Playlists.TryGetValue(id, out var expected);
            if (existing != expected) return false;
            if (newValue is null && index >= 0)
            {
                _s.UserPlaylists.RemoveAt(index);
                changed = true;
            }
            else if (newValue is not null)
            {
                if (newValue.Id != id) return false;
                if (existing is not null && JsonNode.DeepEquals(CloudLibraryCodec.LegacyPlaylist(existing), CloudLibraryCodec.LegacyPlaylist(newValue)))
                    return true;
                if (index < 0) _s.UserPlaylists.Insert(0, newValue);
                else _s.UserPlaylists[index] = newValue;
                changed = true;
            }
            if (changed) SaveLocked();
        }
        if (changed) AnnounceCloudLibraryChange();
        return true;
    }

    internal sealed record CloudHistoryClear(long From, long To, string? Song, long RecordedAt)
    {
        internal string Key => FormattableString.Invariant($"clear:{From}:{To}") + (Song is null ? "" : ":" + Song);
        internal JsonObject Write()
        {
            var body = new JsonObject { ["from"] = From, ["to"] = To };
            if (Song is not null) body["song"] = Song;
            return body;
        }
        internal bool Covers(PlayEvent play)
        {
            var timestamp = play.Date.ToUnixTimeMilliseconds();
            return timestamp >= From && timestamp <= To && (Song is null || Song == play.Song.Id);
        }
    }

    internal static string CloudPlayKey(PlayEvent play) =>
        $"play:{play.Song.Id}:{play.Date.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)}";

    private void NoteCloudHistoryClear(long from, long to, string? song)
    {
        _s.CloudHistoryClears.Add(new(from, to, song, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        SaveLocked();
    }

    internal void ApplyCloudHistory(string folder, CloudLibraryView request, IEnumerable<JsonObject> plays, IEnumerable<CloudHistoryClear> clears)
    {
        if (!Settings.Current.SavesListeningHistory) return;
        lock (_lock)
        {
            if (!IsCloudFolder(folder)) return;
            var pendingClears = _s.CloudHistoryClears.Except(request.Clears);
            var removals = clears.Concat(pendingClears).ToArray();
            var history = _history.GroupBy(CloudPlayKey).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            foreach (var row in plays)
            {
                if (CloudLibraryCodec.Read<Song>(row["song"]) is not { } song
                    || CloudInbox.Number(row, "at") is not { } at || at < 0 || at > 253402300799999L) continue;
                var date = DateTimeOffset.FromUnixTimeMilliseconds(at);
                var key = FormattableString.Invariant($"play:{song.Id}:{at}");
                var eventId = history.TryGetValue(key, out var existing) ? existing.Id
                    : new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
                var heard = Math.Max(existing?.HeardMilliseconds ?? 0, CloudInbox.Number(row, "heard_ms") ?? 0);
                history[key] = new(eventId, song, date, heard);
            }
            var merged = history.Values.Where(p => !removals.Any(c => c.Covers(p)))
                .OrderByDescending(p => p.Date).ThenBy(p => p.Song.Id, StringComparer.Ordinal).Take(HistoryLimit).ToArray();
            if (_history.SequenceEqual(merged)) return;
            _history.Clear();
            _history.AddRange(merged);
            _s.Recent = merged.Select(p => p.Song).DistinctBy(song => song.Id).Take(RecentLimit).ToList();
            SaveLocked();
            _historySaveVersion++;
            if (_historyFile is not null) WriteHistory(JsonSerializer.Serialize(_history, HistoryDiskOptions));
        }
        AnnounceCloudLibraryChange();
    }

    public void AddCloudHeard(Song song, DateTimeOffset startedAt, long heard)
    {
        if (!Settings.Current.SavesListeningHistory) return;
        lock (_lock)
        {
            var index = _history.FindIndex(p => p.Song.Id == song.Id && p.Date.ToUnixTimeMilliseconds() == startedAt.ToUnixTimeMilliseconds());
            if (index < 0 || _history[index].HeardMilliseconds >= heard) return;
            _history[index] = _history[index] with { HeardMilliseconds = heard };
        }
        // The normal playback flush writes it with the rest of the play.
    }

    public void ContinueCloudPlay(Song song, DateTimeOffset startedAt, long heard)
    {
        if (!Settings.Current.SavesListeningHistory) return;
        lock (_lock)
        {
            var index = _history.FindIndex(p => p.Song.Id == song.Id && p.Date.ToUnixTimeMilliseconds() == startedAt.ToUnixTimeMilliseconds());
            if (index < 0)
            {
                if (heard < 15_000) return;
                _history.Add(PlayEvent.New(song, startedAt) with { HeardMilliseconds = heard });
                _history.Sort((a, b) => b.Date.CompareTo(a.Date));
                if (_history.Count > HistoryLimit) _history.RemoveRange(HistoryLimit, _history.Count - HistoryLimit);
            }
            else _history[index] = _history[index] with { HeardMilliseconds = Math.Max(_history[index].HeardMilliseconds, heard) };
        }
        ScheduleHistorySave();
    }

    private static bool Update<T>(List<T> items, string id, JsonNode? json, Func<T, string> key) where T : class
    {
        var index = items.FindIndex(item => key(item) == id);
        if (json is null)
        {
            if (index >= 0) items.RemoveAt(index);
            return true;
        }
        if (CloudLibraryCodec.Read<T>(json) is not { } decoded || key(decoded) != id) return false;
        if (index >= 0) items[index] = decoded;
        else items.Insert(0, decoded);
        return true;
    }

    private void AnnounceCloudLibraryChange()
    {
        foreach (var handler in Changed?.GetInvocationList() ?? [])
        {
            try { ((Action)handler)(); }
            catch (Exception) { }
        }
    }
}
