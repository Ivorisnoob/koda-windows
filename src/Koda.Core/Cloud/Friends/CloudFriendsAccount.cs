using System.Text;
using System.Text.Json.Nodes;

namespace Koda.Core.Cloud;

/// <summary>
/// What friends need of the account: the client's calls for them, one at a time under the state's
/// lock and off the UI thread, their store beside the account's state, and the <c>friends</c>
/// collection of the sync. The loop that uses this is <see cref="CloudFriendsEngine"/>.
/// </summary>
public sealed partial class CloudAccount
{
    private const string FriendsCollection = "friends";
    /// <summary>The server has friends: kept with the state, so they open without a connection.</summary>
    private bool _serverHasFriends;
    private bool _friendsOpen;
    /// <summary>The store on disk is older than what the client holds.</summary>
    private bool _friendsDirty;
    private bool? _clientHasFriends;

    private string FriendsFile => Path.Combine(_folder, "cloud-friends.json");

    /// <summary>Friends are open, or have just been closed and forgotten with the account.</summary>
    internal event Action<bool>? FriendsOpened;
    /// <summary>What a sync brought for friends (<c>friends.apply</c>'s answer): kept already, for whoever shows it.</summary>
    internal event Action<JsonObject>? FriendsBrought;
    /// <summary>The account's devices or keys changed: friends send to and read from them.</summary>
    internal event Action? ChainMoved;

    /// <summary>Whether friends can be had here: the client linked in knows them, and the server has them.</summary>
    internal bool HasFriends => _serverHasFriends && ClientHasFriends;

    /// <summary>An older client refuses the method by its name.</summary>
    internal bool ClientHasFriends
    {
        get
        {
            if (_clientHasFriends is { } known) return known;
            try { Call("friends.state", new() { ["account"] = 0UL, ["now_ms"] = Now }); return (_clientHasFriends = true).Value; }
            catch (CloudException e) { return (_clientHasFriends = e.Code != "unavailable" && !e.Message.Contains("unknown method", StringComparison.Ordinal)).Value; }
        }
    }

    /// <summary>A step on the client for friends: short, no network, and never on the caller's thread,
    /// because reading and writing them can take longer than a frame.</summary>
    internal Task<T> FriendsStepAsync<T>(Func<T> step, CancellationToken ct = default) => Task.Run(() => Live(step, ct), ct);

    /// <summary>One call for friends, inside a step. The moment is now unless the params say when.</summary>
    internal JsonObject FriendsCall(string method, JsonObject? args = null)
    {
        if (!_friendsOpen) throw new CloudException("unavailable", "Friends aren't available right now.");
        args ??= new();
        if (args["now_ms"] is null) args["now_ms"] = Now;
        return Account(method, args);
    }

    /// <summary>Opens friends with what this device kept of them. False when there are none to open. Inside a step or an operation.</summary>
    internal bool OpenFriends()
    {
        if (_friendsOpen) return true;
        if (_account is null || !HasFriends) return false;
        var store = File.Exists(FriendsFile) ? File.ReadAllText(FriendsFile) : null;
        JsonObject Args(string? kept) => new() { ["store"] = kept, ["now_ms"] = Now };
        try { Account("friends.open", Args(store)); }
        catch (CloudException) when (store is not null)
        {
            // Unreadable: put aside rather than written over, and begun again from the account.
            File.Move(FriendsFile, Path.Combine(_folder, "cloud-friends.unreadable.json"), overwrite: true);
            Account("friends.open", Args(null));
        }
        _friendsOpen = true;
        FriendsOpened?.Invoke(true);
        TakeWaitingFriends();
        return true;
    }

    /// <summary>For a sync, which goes on without friends when they won't open.</summary>
    private bool TryOpenFriends()
    {
        try { return OpenFriends(); }
        catch (Exception e) when (e is CloudException or IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"Koda Cloud: friends didn't open: {e.Message}");
            return false;
        }
    }

    /// <summary>Changes of theirs pulled before this device had friends were kept as they came.</summary>
    private void TakeWaitingFriends()
    {
        var waiting = _opaqueChanges.OfType<JsonObject>().Where(change => Str(change, "collection") == FriendsCollection).ToArray();
        if (waiting.Length == 0) return;
        ApplyFriends(waiting);
        foreach (var change in waiting) _opaqueChanges.Remove(change);
        Save();
    }

    private void ApplyFriends(IEnumerable<JsonObject> changes)
    {
        var list = new JsonArray([.. changes.Select(change => (JsonNode?)change.DeepClone())]);
        if (list.Count == 0) return;
        // One the client can't take must not keep the library from syncing.
        try { TakeFriends(Account("friends.apply", new() { ["changes"] = list, ["now_ms"] = Now })); }
        catch (CloudException e) { System.Diagnostics.Debug.WriteLine($"Koda Cloud: synced friends weren't taken: {e.Message}"); }
    }

    private void TakeFriends(JsonObject answer)
    {
        _friendsDirty = true;
        FriendsBrought?.Invoke(answer);
    }

    /// <summary>Writes what the client holds of friends, sealed by it. Inside a step or an operation.</summary>
    internal void SaveFriends()
    {
        if (!_friendsOpen) return;
        var store = Need(Account("friends.save"), "store");
        Directory.CreateDirectory(_folder);
        var temp = FriendsFile + ".new";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(Encoding.UTF8.GetBytes(store));
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, FriendsFile, overwrite: true);
        _friendsDirty = false;
    }

    /// <summary>Whether the client wrote anything of friends to the account's sync log; kept if so. Inside a step.</summary>
    internal bool KeepFriendsWrites()
    {
        if ((Info()["pending"] is JsonValue value ? new JsonObject { ["n"] = value.DeepClone() }.Int("n") : 0) == 0) return false;
        Save();
        return true;
    }

    /// <summary>The session's token, without waiting for a sync that runs when this device has one that holds.</summary>
    /// <param name="refused">The one the server just refused, if it did.</param>
    internal async Task<string> FriendsTokenAsync(string? refused, CancellationToken ct)
    {
        var held = await Live(() => _token is not null && _token != refused && _expires > Now + 60_000 ? _token : null, ct);
        return held ?? await Serial(async () =>
        {
            if (_token == refused) _token = null;
            return await Session(ct);
        }, ct);
    }

    /// <summary>One of the client's requests for friends, whatever the server answers it.</summary>
    internal async Task<(int Status, byte[] Body)> FriendsExchangeAsync(string method, string path, byte[]? body, CancellationToken ct)
    {
        var origin = await Live(() => Server, ct);
        var token = await FriendsTokenAsync(null, ct);
        var answer = await _http.ExchangeAsync(origin, new(method), path, body, token, ct);
        if (answer.Status != 401) return answer;
        return await _http.ExchangeAsync(origin, new(method), path, body, await FriendsTokenAsync(token, ct), ct);
    }

    private void CloseFriends(bool forget)
    {
        if (forget)
        {
            File.Delete(FriendsFile);
            File.Delete(FriendsFile + ".new");
            File.Delete(Path.Combine(_folder, "cloud-friends.unreadable.json"));
            _serverHasFriends = false;
        }
        else if (_friendsOpen)
        {
            // Closing has to finish: what isn't written now is asked of the server again.
            try { SaveFriends(); } catch (Exception e) when (e is CloudException or IOException or UnauthorizedAccessException) { }
        }
        var was = _friendsOpen;
        _friendsOpen = false;
        _friendsDirty = false;
        if (was) FriendsOpened?.Invoke(false);
    }
}
