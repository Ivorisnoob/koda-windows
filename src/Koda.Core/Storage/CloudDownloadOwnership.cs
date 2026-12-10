using System.Text.Json;

namespace Koda.Core.Storage;

public sealed partial class Downloads
{
    private sealed record Ownership(List<string> Manual, Dictionary<string, string[]> Collections);
    private readonly HashSet<string> _manualDownloadIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string[]> _cloudOwners = new(StringComparer.Ordinal);
    private string? _ownershipFile;

    private void ReadOwnership(string? filename)
    {
        _ownershipFile = filename;
        try
        {
            if (filename is not null && File.Exists(filename)
                && JsonSerializer.Deserialize<Ownership>(File.ReadAllText(filename)) is { } read)
            {
                _manualDownloadIds.UnionWith(read.Manual ?? []);
                foreach (var (key, tracks) in read.Collections ?? new()) _cloudOwners[key] = tracks ?? [];
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // In doubt, keep pre-existing downloads rather than treating them as Cloud-owned.
            _cloudOwners.Clear();
        }
        var known = _cloudOwners.Values.SelectMany(x => x).ToHashSet(StringComparer.Ordinal);
        _manualDownloadIds.UnionWith(_songs.Select(song => song.Id).Where(id => !known.Contains(id)));
    }

    private bool SaveOwnership()
    {
        if (_ownershipFile is null) return true;
        try
        {
            var temp = _ownershipFile + ".new";
            Directory.CreateDirectory(Path.GetDirectoryName(_ownershipFile)!);
            File.WriteAllText(temp, JsonSerializer.Serialize(new Ownership([.. _manualDownloadIds], _cloudOwners)));
            File.Move(temp, _ownershipFile, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Records why an album or playlist is offline on this PC, separately from manual downloads.</summary>
    public void SetCloudCollection(string owner, IEnumerable<Song> songs)
    {
        var tracks = songs.DistinctBy(x => x.Id, StringComparer.Ordinal).ToArray();
        lock (_lock)
        {
            var before = _cloudOwners.GetValueOrDefault(owner) ?? [];
            var after = tracks.Select(s => s.Id).ToArray();
            if (after.Length > 0) _cloudOwners[owner] = after;
            else _cloudOwners.Remove(owner);
            if (!SaveOwnership())
            {
                if (before.Length > 0) _cloudOwners[owner] = before;
                else _cloudOwners.Remove(owner);
                return;
            }
            var held = _cloudOwners.Values.SelectMany(x => x).ToHashSet(StringComparer.Ordinal);
            var unowned = before.Where(id => !held.Contains(id) && !_manualDownloadIds.Contains(id)).ToHashSet(StringComparer.Ordinal);
            if (unowned.Count > 0) Remove(_songs.Where(s => unowned.Contains(s.Id)).ToArray());
            DownloadTracks(tracks, allowLossless: false);
        }
    }

    /// <summary>Keep other profiles' marks separate while removing stale marks for this profile.</summary>
    public void RemoveMissingCloudCollections(string profilePrefix, IReadOnlySet<string> active)
    {
        lock (_lock)
        {
            foreach (var owner in _cloudOwners.Keys.Where(key => key.StartsWith(profilePrefix, StringComparison.Ordinal) && !active.Contains(key)).ToArray())
                SetCloudCollection(owner, Array.Empty<Song>());
        }
    }
}
