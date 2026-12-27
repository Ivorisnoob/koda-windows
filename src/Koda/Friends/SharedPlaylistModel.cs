using System.Text.Json.Nodes;
using Koda.Core;
using Koda.Core.Cloud;
using Koda.Services;

namespace Koda.Friends;

/// <summary>
/// One shared playlist as this PC shows it: what the client has, with the changes made here that
/// it doesn't have yet done on top. One thing at a time, and each edit is done on the playlist as
/// it is at that moment, so nobody's change is written over with an older list.
/// </summary>
internal sealed class SharedPlaylistModel
{
    private static readonly Dictionary<string, SharedPlaylistModel> Known = new(StringComparer.Ordinal);
    private static CloudFriends? _of;

    /// <summary>Kept while the profile's friends are open, so an edit goes on after its page closed.</summary>
    internal static SharedPlaylistModel? For(string id)
    {
        if (CloudHost.Friends is not { } friends) return null;
        if (_of != friends) { Known.Clear(); _of = friends; }
        if (!Known.TryGetValue(id, out var model)) Known[id] = model = new(id, friends);
        return model;
    }

    private readonly CloudFriends _friends;
    private readonly List<SharedPlaylistEdit> _edits = [];
    private JsonObject? _stored;
    private bool _isStale, _isWorking, _isDragged;
    private long _changed = -1;

    public string Id { get; }
    public string Name { get; private set; } = "";
    public string Summary { get; private set; } = "";
    public SharedPlaylistSongs.Row[] Rows { get; private set; } = [];
    /// <summary>It was read at least once.</summary>
    public bool IsLoaded { get; private set; }
    public bool IsUnreadable { get; private set; }
    public event Action? Changed;

    private SharedPlaylistModel(string id, CloudFriends friends) => (Id, _friends) = (id, friends);

    /// <summary>A row is held over the list: nothing moves under it until it is let go.</summary>
    public bool IsDragged
    {
        get => _isDragged;
        set
        {
            if (_isDragged == value) return;
            _isDragged = value;
            if (value) return;
            Show();
            GoOn();
        }
    }

    /// <summary>Read again if the state says it changed since.</summary>
    public void Follow()
    {
        if (_friends.State.Playlists.FirstOrDefault(p => p.Id == Id) is not { } playlist || playlist.ChangedMs == _changed) return;
        _changed = playlist.ChangedMs;
        Read();
    }

    public void Read()
    {
        _isStale = true;
        GoOn();
    }

    public void Edit(SharedPlaylistEdit edit)
    {
        _edits.Add(edit);
        Show();
        GoOn();
    }

    public void Add(IReadOnlyList<Song> songs) => Edit(new SharedPlaylistEdit.Add(songs, _friends.State.Me.Account));

    private async void GoOn()
    {
        if (_isWorking) return;
        _isWorking = true;
        try
        {
            while (true)
            {
                if (_edits.Count > 0)
                {
                    var batch = _edits.ToArray();
                    // Back once the client holds it; it reaches the others when it can.
                    if (!await _friends.EditAsync(Id, batch)) App.Shell?.Note($"“{Name}” couldn't be changed. Try again in a moment.");
                    if (await FetchAsync() is { } now) _stored = now;
                    _edits.RemoveRange(0, batch.Length);
                    Show();
                }
                else if (_isStale && !_isDragged)
                {
                    _isStale = false;
                    var fresh = await FetchAsync();
                    IsUnreadable = fresh is null && _stored is null;
                    if (fresh is not null) _stored = fresh;
                    Show();
                }
                else break;
            }
        }
        finally { _isWorking = false; }
    }

    private Task<JsonObject?> FetchAsync() => _friends.AskAsync("playlist_get", new() { ["playlist"] = Id });

    private void Show()
    {
        if (_isDragged) return;
        if (_stored is not null)
        {
            var now = new SharedPlaylistSongs(_stored);
            foreach (var edit in _edits) now.Apply(edit);
            (Name, Summary, Rows, IsLoaded) = (now.Name, now.Summary, now.Rows, true);
        }

        Changed?.Invoke();
    }
}
