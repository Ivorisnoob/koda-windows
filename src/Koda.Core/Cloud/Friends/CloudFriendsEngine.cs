using System.Text.Json.Nodes;

namespace Koda.Core.Cloud;

/// <summary>
/// Runs koda-cloud's friends for one account, off the UI thread: the client says which request
/// comes next, this carries it out and hands back whatever the server answered, until there is
/// none left (client/README.md, "The loop"). It knows nothing of what the requests are for.
/// </summary>
internal sealed class CloudFriendsEngine : IDisposable
{
    /// <summary>What a turn of the loop, an action or the live connection brought.</summary>
    /// <param name="Frames">To send on the live connection, if it is up.</param>
    /// <param name="State">The state after it; null when nothing that shows in it can have changed.</param>
    /// <param name="Wrote">The client wrote to the account's sync log.</param>
    /// <param name="Reached">Whether the last loop got through to the server; null when this isn't from one.</param>
    internal sealed record News(FriendsEvent[] Events, byte[][] Frames, FriendsState? State = null, bool Wrote = false, bool? Reached = null);

    /// <summary>Frames sent since the last save, past which a store that is older than them can't skip.</summary>
    private const int UnsavedFrames = 8;
    private static readonly TimeSpan SaveWithin = TimeSpan.FromSeconds(10);

    private readonly CloudAccount _account;
    private readonly Func<News, Task> _deliver;
    private readonly CancellationTokenSource _closed = new();
    private readonly Lock _lock = new();
    private bool _running, _again;
    /// <summary>A loop has ended since this was opened, so the state said so.</summary>
    private bool _hasReported;
    private Timer? _next, _saving;
    private int _unsaved;
    private string _lastState = "";
    private FriendsState _state = FriendsState.Empty;

    /// <summary>How long after a request got no answer it is asked again.</summary>
    internal TimeSpan Retry { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The client accounts for the time a player takes to start, and says which answers must be saved first.</summary>
    internal bool ClientSaysSave { get; private set; }

    /// <param name="deliver">Takes news on the thread that shows it; what comes after it waits.</param>
    internal CloudFriendsEngine(CloudAccount account, Func<News, Task> deliver)
    {
        _account = account;
        _deliver = deliver;
        account.FriendsBrought += Brought;
        account.FriendsOpened += Opened;
        account.ChainMoved += ChainMoved;
    }

    public void Dispose()
    {
        _account.FriendsBrought -= Brought;
        _account.FriendsOpened -= Opened;
        _account.ChainMoved -= ChainMoved;
        _closed.Cancel();
        lock (_lock) { _next?.Dispose(); _saving?.Dispose(); _next = _saving = null; }
    }

    private bool IsClosed => _closed.IsCancellationRequested;

    private void Opened(bool open)
    {
        lock (_lock) { _hasReported = false; _lastState = ""; }
        if (open) Wake("start");
    }

    private void ChainMoved() => Wake("chain");

    // The account's lock is held while this is raised: only noted here.
    private void Brought(JsonObject answer) => _ = Task.Run(async () =>
    {
        try { await TellAsync(answer, always: true); await RunAsync(); }
        catch (Exception e) when (Expected(e)) { }
    });

    /// <summary>There may be something to fetch: <c>start</c>, <c>mail</c>, <c>friends</c>, <c>timer</c> or <c>chain</c>.</summary>
    internal void Wake(string reason) => _ = Task.Run(async () =>
    {
        try
        {
            await _account.FriendsStepAsync(() => _account.FriendsCall("friends.wake", new() { ["reason"] = reason }), _closed.Token);
            await RunAsync();
        }
        catch (Exception e) when (Expected(e)) { }
    });

    /// <summary>Closed, offline or refused: the loop is run again for the next reason, so none of these is worth more than leaving it.</summary>
    private static bool Expected(Exception e) =>
        e is CloudException or OperationCanceledException or ObjectDisposedException or HttpRequestException or IOException or UnauthorizedAccessException;

    /// <summary>
    /// Carries out the client's requests until it has none. One loop at a time: a reason to run
    /// that comes while it does makes it look once more.
    /// </summary>
    internal async Task RunAsync()
    {
        lock (_lock)
        {
            if (IsClosed) return;
            if (_running) { _again = true; return; }
            _running = true;
            _next?.Dispose();
            _next = null;
        }
        bool reached = true, did = false;
        try
        {
            while (true)
            {
                lock (_lock) _again = false;
                (reached, var some) = await TurnAsync();
                did |= some;
                lock (_lock)
                {
                    if (_again && reached && !IsClosed) continue;
                    _running = false;
                    break;
                }
            }
        }
        catch
        {
            lock (_lock) _running = false;
            throw;
        }
        if (IsClosed) return;
        // Most runs find nothing to do: a room and what is playing are said every few seconds.
        if (did || !reached || !_hasReported)
        {
            var (state, wrote) = await _account.FriendsStepAsync(() =>
            {
                Save();
                return (Read(), _account.KeepFriendsWrites());
            }, _closed.Token);
            _hasReported = true;
            await _deliver(new([], [], state, wrote, reached));
        }
        // Offline: asked again in half a minute, or sooner when the connection is back.
        if (!reached) RunIn(Retry);
    }

    private void RunIn(TimeSpan wait)
    {
        lock (_lock)
        {
            if (IsClosed) return;
            _next?.Dispose();
            _next = new(_ => _ = Task.Run(async () => { try { await RunAsync(); } catch (Exception e) when (Expected(e)) { } }), null, wait, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Until the client has nothing more to ask. Not reached when a request got no answer.</summary>
    private async Task<(bool Reached, bool Did)> TurnAsync()
    {
        var did = false;
        while (!IsClosed)
        {
            var next = await _account.FriendsStepAsync(() => _account.FriendsCall("friends.next"), _closed.Token);
            did |= await TellAsync(next);
            if (next.Object("request") is not { } request || request["id"] is not { } id || request.Text("method") is not { } method || request.Text("path") is not { } path)
            {
                // Something the client holds back for now can be tried then.
                if (next["wait_ms"] is not null) RunIn(TimeSpan.FromMilliseconds(Math.Clamp(next.Int("wait_ms"), 250, 24 * 3_600_000)));
                return (true, did);
            }
            did = true;
            (int Status, byte[] Body) answer;
            try
            {
                answer = await _account.FriendsExchangeAsync(method, path, request.Text("body") is { } body ? Convert.FromBase64String(body) : null, _closed.Token);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or CloudException or IOException)
            {
                if (!IsClosed) await _account.FriendsStepAsync(() => _account.FriendsCall("friends.failed", new() { ["id"] = id.DeepClone() }), _closed.Token);
                return (false, did);
            }
            await TellAsync(await _account.FriendsStepAsync(() => _account.FriendsCall("friends.done", new()
            {
                ["id"] = id.DeepClone(), ["status"] = answer.Status, ["body"] = Convert.ToBase64String(answer.Body),
            }), _closed.Token));
        }
        return (false, did);
    }

    // MARK: Actions

    /// <summary>What a room and what is playing say every few seconds: saved a while later, once for all of it.</summary>
    private static bool Passes(string action) => action is "activity" or "room_state" or "room_command" or "room_react";

    /// <summary>One action, and the loop for whatever it needs from the server. What came of it is told before this returns.</summary>
    internal async Task<JsonObject> ActAsync(string action, JsonObject args)
    {
        args["action"] = action;
        var (answer, state) = await _account.FriendsStepAsync(() =>
        {
            var said = _account.FriendsCall("friends.act", args);
            if (said["save"] is not null) ClientSaysSave = true;
            Keep(said, later: Passes(action));
            return (said, action == "activity" ? null : Read());
        // Straight on from there, not by way of a busy UI thread: frames go out in the order they were made.
        }, _closed.Token).ConfigureAwait(false);
        await DeliverAsync(answer, state).ConfigureAwait(false);
        _ = Task.Run(async () => { try { await RunAsync(); } catch (Exception e) when (Expected(e)) { } });
        return answer;
    }

    /// <summary>An action that only asks and changes nothing, such as where a follower should be.</summary>
    internal Task<JsonObject> AskAsync(string action, JsonObject args)
    {
        args["action"] = action;
        return _account.FriendsStepAsync(() => _account.FriendsCall("friends.act", args), _closed.Token);
    }

    /// <summary>
    /// Changes a shared playlist as it is this moment. The client takes the whole list and works
    /// out the difference, so nothing may arrive between reading and writing it: a friend's song
    /// merged in there would count as taken out here. Both happen in one step.
    /// </summary>
    internal async Task EditAsync(string playlist, IReadOnlyList<SharedPlaylistEdit> edits)
    {
        var (answer, state) = await _account.FriendsStepAsync<(JsonObject?, FriendsState?)>(() =>
        {
            var songs = new SharedPlaylistSongs(_account.FriendsCall("friends.act", new() { ["action"] = "playlist_get", ["playlist"] = playlist }));
            var changed = false;
            foreach (var edit in edits) changed |= songs.Apply(edit);
            if (!changed) return (null, null);
            var args = songs.Edit(playlist);
            args["action"] = "playlist_edit";
            var said = _account.FriendsCall("friends.act", args);
            Keep(said, later: false);
            return (said, Read());
        }, _closed.Token).ConfigureAwait(false);
        if (answer is null) return;
        await DeliverAsync(answer, state).ConfigureAwait(false);
        _ = Task.Run(async () => { try { await RunAsync(); } catch (Exception e) when (Expected(e)) { } });
    }

    /// <summary>What the live connection read (<c>live.read</c>'s <c>friends</c>).</summary>
    internal async Task HeardAsync(JsonObject answer)
    {
        try { await TellAsync(answer, always: true); }
        catch (Exception e) when (Expected(e)) { return; }
        if (answer.Bool("more")) _ = Task.Run(async () => { try { await RunAsync(); } catch (Exception e) when (Expected(e)) { } });
    }

    // MARK: Telling and keeping

    /// <summary>Passes on an answer's events and frames. False when it had neither.</summary>
    private async Task<bool> TellAsync(JsonObject answer, bool always = false)
    {
        var brought = answer["events"] is JsonArray { Count: > 0 } || answer["frames"] is JsonArray { Count: > 0 };
        if (!always && !brought) return false;
        var state = await _account.FriendsStepAsync(() => { Keep(answer, later: true); return Read(); }, _closed.Token);
        await DeliverAsync(answer, state);
        return brought;
    }

    private Task DeliverAsync(JsonObject answer, FriendsState? state) => _deliver(new(FriendsEvent.ReadAll(answer["events"]),
        [.. answer.Strings("frames").Select(Convert.FromBase64String)], state));

    /// <summary>
    /// Keeps what an answer changed. Before anything of it is sent, unless the client says it can
    /// wait: what was sent must not be forgotten. Inside a step.
    /// </summary>
    private void Keep(JsonObject answer, bool later)
    {
        var frames = (answer["frames"] as JsonArray)?.Count ?? 0;
        var mustSave = answer["save"] is null ? frames > 0 : answer.Bool("save");
        if (!later || mustSave || _unsaved + frames > UnsavedFrames) { Save(); return; }
        _unsaved += frames;
        lock (_lock)
        {
            if (IsClosed) return;
            _saving ??= new(_ => _ = Task.Run(async () =>
            {
                try { await _account.FriendsStepAsync(() => { Save(); return true; }, _closed.Token); }
                catch (Exception e) when (Expected(e)) { }
            }), null, SaveWithin, Timeout.InfiniteTimeSpan);
        }
    }

    private void Save()
    {
        lock (_lock) { _saving?.Dispose(); _saving = null; }
        _account.SaveFriends();
        _unsaved = 0;
    }

    /// <summary>The state as it is; the same one as before when nothing in it changed. Inside a step.</summary>
    private FriendsState Read()
    {
        var json = _account.FriendsCall("friends.state");
        var text = json.ToJsonString();
        if (text == _lastState) return _state;
        _lastState = text;
        return _state = new(json);
    }
}
