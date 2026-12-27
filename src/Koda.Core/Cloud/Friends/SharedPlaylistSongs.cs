using System.Text.Json.Nodes;

namespace Koda.Core.Cloud;

/// <summary>
/// One change made here to a shared playlist. An edit goes out as the whole list
/// (<c>playlist_edit</c>), so each is kept as what was meant and done again on the playlist as it
/// is at that moment: a song someone else added meanwhile stays, one they removed isn't put back.
/// </summary>
internal abstract record SharedPlaylistEdit
{
    /// <summary>Songs at the end, added by this account.</summary>
    internal sealed record Add(IReadOnlyList<Song> Songs, string By) : SharedPlaylistEdit;
    /// <summary>Rows taken out, by their ids.</summary>
    internal sealed record Remove(IReadOnlyList<string> Rows) : SharedPlaylistEdit;
    /// <summary>Rows put together before another, or at the end when <paramref name="Before"/> is null.</summary>
    internal sealed record Move(IReadOnlyList<string> Rows, string? Before) : SharedPlaylistEdit;
    internal sealed record Rename(string Name, string Summary) : SharedPlaylistEdit;
}

/// <summary>A shared playlist's name, summary and songs (<c>playlist_get</c>), and the edit that makes it read as this device now has it.</summary>
internal sealed class SharedPlaylistSongs
{
    /// <param name="Song">Null for a song this version can't read, such as one a newer app added. It
    /// isn't shown, but it goes back with every edit: the whole list is sent, so leaving it out
    /// would take it from everyone.</param>
    /// <param name="AddedBy">The account that added it.</param>
    /// <param name="Raw">The song as the client gave it, sent back untouched so an edit writes only
    /// what changed: a field another app writes that this one doesn't know survives it.</param>
    private sealed record Entry(Song? Song, string? AddedBy, JsonObject Raw);

    /// <summary>
    /// A row as a list shows it. Its id is the song and which of its places in the list it is, so a
    /// playlist read again keeps its rows, and a song listed twice is two of them.
    /// </summary>
    internal sealed record Row(string Id, Song Song, string? AddedBy);

    public string Name { get; private set; }
    public string Summary { get; private set; }
    private List<Entry> _entries;

    public SharedPlaylistSongs(JsonObject answer)
    {
        Name = answer.Text("name") ?? "Playlist";
        Summary = answer.String("summary");
        _entries = [];
        foreach (var row in answer.Rows("songs"))
        {
            var raw = row.DeepClone().AsObject();
            var addedBy = raw.Text("added_by");
            raw.Remove("added_by");
            var song = CloudLibraryCodec.Read<Song>(raw);
            if (song is not null || raw.Text("id") is { Length: > 0 }) _entries.Add(new(song, addedBy, raw));
        }
    }

    public Song[] Songs => [.. _entries.Select(entry => entry.Song).OfType<Song>()];

    public Row[] Rows => [.. RowIds().Zip(_entries, (id, entry) => entry.Song is { } song ? new Row(id, song, entry.AddedBy) : null).OfType<Row>()];

    private string[] RowIds()
    {
        Dictionary<string, int> seen = new(StringComparer.Ordinal);
        return [.. _entries.Select(entry =>
        {
            var id = entry.Song?.Id ?? entry.Raw.Text("id")!;
            var place = seen.GetValueOrDefault(id);
            seen[id] = place + 1;
            return $"{id}#{place}";
        })];
    }

    /// <summary>The params of <c>playlist_edit</c> for the playlist as it is here.</summary>
    public JsonObject Edit(string playlist) => new()
    {
        ["playlist"] = playlist, ["name"] = Name, ["summary"] = Summary,
        ["songs"] = new JsonArray([.. _entries.Select(entry => (JsonNode?)entry.Raw.DeepClone())]),
    };

    /// <summary>Songs as <c>playlist_create</c> takes them.</summary>
    public static JsonArray Write(IEnumerable<Song> songs) => new([.. songs.Select(song => (JsonNode?)CloudLibraryCodec.WriteSong(song))]);

    /// <summary>
    /// Does <paramref name="edit"/> here, and says whether it changed anything. A row that is no
    /// longer there is left alone, and a move whose neighbour went puts the rows at the end.
    /// </summary>
    public bool Apply(SharedPlaylistEdit edit)
    {
        switch (edit)
        {
            case SharedPlaylistEdit.Add(var songs, var by):
                // What the playlist holds already isn't added a second time.
                var held = _entries.Select(entry => entry.Song?.Id ?? entry.Raw.Text("id")!).ToHashSet(StringComparer.Ordinal);
                var fresh = songs.Where(song => held.Add(song.Id))
                    .Select(song => new Entry(song, by.Length == 0 ? null : by, CloudLibraryCodec.WriteSong(song))).ToArray();
                _entries.AddRange(fresh);
                return fresh.Length > 0;
            case SharedPlaylistEdit.Remove(var rows):
                // All at once: taking out the first of a song listed twice gives the second its id.
                var ids = RowIds();
                var gone = rows.ToHashSet(StringComparer.Ordinal);
                var kept = _entries.Where((_, index) => !gone.Contains(ids[index])).ToList();
                if (kept.Count == _entries.Count) return false;
                _entries = kept;
                return true;
            case SharedPlaylistEdit.Move(var rows, var before):
                var places = RowIds();
                var moved = rows.Select(row => Array.IndexOf(places, row)).Where(index => index >= 0).ToArray();
                if (moved.Length == 0) return false;
                var target = before is null ? -1 : Array.IndexOf(places, before);
                if (target < 0) target = places.Length;
                var order = Enumerable.Range(0, target).Except(moved).Concat(moved)
                    .Concat(Enumerable.Range(target, places.Length - target).Except(moved)).ToArray();
                if (order.SequenceEqual(Enumerable.Range(0, places.Length))) return false;
                _entries = [.. order.Select(index => _entries[index])];
                return true;
            case SharedPlaylistEdit.Rename(var name, var summary):
                if (name == Name && summary == Summary) return false;
                Name = name;
                Summary = summary;
                return true;
            default: return false;
        }
    }
}
