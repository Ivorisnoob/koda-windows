using System.Text.Json.Nodes;

namespace Koda.Core.Cloud;

/// <summary>What friends need of the app around them.</summary>
internal interface IFriendsHost
{
    /// <summary>What plays here now, as Live's presence, or null for nothing.</summary>
    JsonObject? Presence(long serverNow);
    /// <summary>The newest plays, newest first.</summary>
    IReadOnlyList<PlayEvent> RecentPlays(int count);
    /// <summary>Every play Koda kept, for a blend.</summary>
    IReadOnlyList<PlayEvent> AllPlays();
    bool IsHidden(Song song);
    /// <summary>The listener keeps what they play to themselves for now.</summary>
    bool IsPrivate { get; }
    /// <summary>Sends friends' frames on the live connection, in order; dropped while it is down.</summary>
    void Send(IReadOnlyList<byte[]> frames);
    /// <summary>Friends wrote to the account's sync log: their changes go to the other devices.</summary>
    void SyncSoon();
}

/// <summary>How an action ended.</summary>
internal enum FriendsOutcomeKind { Done, Waiting, Refused }

/// <param name="Answer">What the action itself answered.</param>
/// <param name="Problem">Why it was refused, in words.</param>
internal sealed record FriendsOutcome(FriendsOutcomeKind Kind, JsonObject Answer, string Code = "", string? Problem = null)
{
    public bool IsDone => Kind == FriendsOutcomeKind.Done;
    /// <summary>Still on its way: offline, or the server is slow. It goes on by itself.</summary>
    public bool IsWaiting => Kind == FriendsOutcomeKind.Waiting;
    public bool IsRefused => Kind == FriendsOutcomeKind.Refused;
}

/// <summary>
/// Friends of the profile's Koda Cloud account: who they are, what they play, what they send, the
/// room this device is in, shared playlists and blends (koda-cloud spec/v1/friends.md).
/// </summary>
/// <remarks>
/// The client holds all of the protocol. This runs its requests off the UI thread
/// (<see cref="CloudFriendsEngine"/>) and keeps <see cref="State"/> for the pages; what they do
/// goes through <see cref="Send"/> (nothing to wait for) or <see cref="PerformAsync"/> (a button
/// that waits). Everything here is used on the thread it was made on.
/// </remarks>
internal sealed class CloudFriends : IRoomLink, IDisposable
{
    private readonly CloudAccount _account;
    private readonly IFriendsHost _host;
    private readonly CloudFriendsEngine _engine;
    private readonly SynchronizationContext? _thread = SynchronizationContext.Current;
    private readonly List<Waiter> _waiters = [];
    private readonly HashSet<string> _sampled = new(StringComparer.Ordinal);
    private readonly Timer _timer;
    private bool _disposed;
    private int _ticks;

    /// <summary>How long a button waits before it says the action goes on by itself.</summary>
    internal TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(25);

    public FriendsState State { get; private set; } = FriendsState.Empty;
    public bool IsOpen { get; private set; }
    /// <summary>Friends are open and have been read: draw them, or draw "no friends".</summary>
    public bool IsReady => IsOpen && State.IsReady;
    /// <summary>The last try didn't reach the server: what is shown is from before.</summary>
    public bool IsOffline { get; private set; }
    /// <summary>The server's clock minus this PC's.</summary>
    public long ServerOffsetMs { get; private set; }
    /// <summary>The room this device is in, and its player kept with it.</summary>
    public CloudRoom Room { get; }

    /// <summary><see cref="State"/> or how friends stand changed.</summary>
    public event Action? Changed;
    /// <summary>Everything that happens, after <see cref="State"/> has it: banners and notifications.</summary>
    public event Action<FriendsEvent>? Happened;
    /// <summary>Why something asked for with <see cref="Send"/> didn't happen, in words.</summary>
    public event Action<string>? Failed;

    internal CloudFriends(CloudAccount account, IFriendsHost host, IRoomDeck songs, IRoomDeck films)
    {
        _account = account;
        _host = host;
        _engine = new(account, DeliverAsync);
        Room = new(this, songs, films);
        account.FriendsOpened += Opened;
        // What plays is said again every half a minute, so friends can tell it from silence.
        _timer = new(_ => Post(Tick), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Dispose();
        _sharing?.Cancel();
        _account.FriendsOpened -= Opened;
        _engine.Dispose();
        Close();
    }

    private void Post(Action action)
    {
        void Run() { if (!_disposed) action(); }
        if (_thread is null) Run(); else _thread.Post(_ => Run(), null);
    }

    /// <summary>Opens friends if this account has any to open: once the account is, and after a sync, which learns whether its server has them.</summary>
    public async Task OpenAsync()
    {
        if (_disposed || IsOpen) return;
        try { await _account.FriendsStepAsync(_account.OpenFriends); }
        catch (Exception e) when (e is CloudException or IOException or UnauthorizedAccessException or ObjectDisposedException) { }
    }

    private void Opened(bool open) => Post(() =>
    {
        if (open) { IsOpen = true; Changed?.Invoke(); }
        else { Close(); Changed?.Invoke(); }
    });

    private void Close()
    {
        IsOpen = IsOffline = false;
        State = FriendsState.Empty;
        _sampled.Clear();
        _listeners = _sharedWith = new HashSet<string>();
        _shared = null;
        foreach (var waiter in _waiters.ToArray()) waiter.Settle(Refusal(waiter.Action, "unavailable"));
        _waiters.Clear();
        Room.RoomChanged(null);
    }

    private void Tick()
    {
        if (!IsOpen) return;
        if (++_ticks % 30 == 0) _engine.Wake("timer");
        if (_host.Presence(ServerNow) is { } presence && presence.Bool("playing")) _ = ShareAsync(again: true);
        // "Listening now" ends by itself when a friend falls silent, which nothing says.
        else if (State.Friends.Any(f => f.IsListening)) _engine.Wake("timer");
    }

    // MARK: Live

    /// <summary>There may be something to fetch.</summary>
    public void Wake(string reason) { if (IsOpen) _engine.Wake(reason); }

    /// <summary>
    /// What the live connection read, whatever it was: friends take what is for them. Waited for,
    /// so messages are read in the order they came.
    /// </summary>
    public async Task FrameAsync(JsonObject frame)
    {
        switch (frame.String("type"))
        {
            case "welcome":
                await ReadClockAsync();
                Wake("start");
                break;
            case "clock": await ReadClockAsync(); break;
            case "mail_hint": Wake("mail"); break;
            case "friends_hint": Wake("friends"); break;
            case "friends" when IsOpen: await _engine.HeardAsync(frame); break;
        }
    }

    private async Task ReadClockAsync()
    {
        try { ServerOffsetMs = await _account.LiveServerTimeAsync(CancellationToken.None) - Now; }
        catch (Exception e) when (e is CloudException or ObjectDisposedException) { }
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long ServerNow => Now + ServerOffsetMs;

    // MARK: What the client says

    private Task DeliverAsync(CloudFriendsEngine.News news)
    {
        if (_thread is null) { Take(news); return Task.CompletedTask; }
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _thread.Post(_ =>
        {
            // A page that failed to draw it must not end the loop.
            try { Take(news); taken.SetResult(); } catch (Exception e) { taken.SetException(e); }
        }, null);
        return taken.Task;
    }

    private void Take(CloudFriendsEngine.News news)
    {
        if (_disposed || !IsOpen) return;
        if (news.Frames.Length > 0) _host.Send(news.Frames);
        var changed = false;
        // Two steps can be delivered out of order; the later state stands, or a room just left would open again.
        if (news.State is { } fresh && fresh != State && fresh.Version >= State.Version)
        {
            State = fresh;
            changed = true;
            Room.RoomChanged(fresh.Room);
            GiveSamples();
            // Someone new hears what plays now, not only the next song.
            var listeners = fresh.Listeners;
            if (!listeners.IsSubsetOf(_listeners)) ShareSoon(TimeSpan.FromMilliseconds(200));
            _listeners = listeners;
        }
        if (news.Reached is { } reached && IsOffline == reached) { IsOffline = !reached; changed = true; }
        if (changed) Changed?.Invoke();
        foreach (var happened in news.Events)
        {
            Room.Happened(happened);
            Happened?.Invoke(happened);
        }
        Settle(news);
        if (news.Wrote) _host.SyncSoon();
    }

    // MARK: Doing things

    /// <summary>An action somebody waits on: ended by an event, or by the state no longer listing it.</summary>
    private sealed class Waiter(string action, JsonObject args, Func<FriendsEvent, bool>? ends)
    {
        private readonly TaskCompletionSource<FriendsOutcome> _outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Action => action;
        public Func<FriendsEvent, bool>? Ends => ends;
        public JsonObject Answer { get; set; } = new();
        /// <summary>The client took it, so the state lists it while it is on its way.</summary>
        public bool IsAsked { get; set; }
        public bool IsSettled => _outcome.Task.IsCompleted;
        public Task<FriendsOutcome> Outcome => _outcome.Task;
        public void Settle(FriendsOutcome outcome) => _outcome.TrySetResult(outcome);

        /// <summary>The ids an error is about, to tell it from that of another action like this one.</summary>
        public bool IsAbout(IReadOnlyDictionary<string, string> ids) => ids.All(id => args.Text(id.Key) is not { } mine || mine == id.Value);
    }

    private static FriendsOutcome Refusal(string action, string code, long? retryAfterMs = null) =>
        new(FriendsOutcomeKind.Refused, new(), code, FriendsText.Problem(code, action, retryAfterMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null));

    /// <summary>
    /// Does <paramref name="action"/> and says what came of it: once an event <paramref name="ends"/>
    /// it, or, without one, once the server has carried it out.
    /// </summary>
    public async Task<FriendsOutcome> PerformAsync(string action, JsonObject? args = null, Func<FriendsEvent, bool>? ends = null)
    {
        if (!IsOpen) return Refusal(action, "unavailable");
        args ??= new();
        var waiter = new Waiter(action, args, ends);
        _waiters.Add(waiter);
        try
        {
            try { waiter.Answer = await _engine.ActAsync(action, args.DeepClone().AsObject()); }
            catch (CloudException e) { return Refusal(action, e.Code); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return Refusal(action, "unavailable"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Refusal(action, "storage"); }
            waiter.IsAsked = true;
            if (ends is null && !State.Busy.Contains(action)) waiter.Settle(new(FriendsOutcomeKind.Done, waiter.Answer));
            await Task.WhenAny(waiter.Outcome, Task.Delay(Patience));
            waiter.Settle(new(FriendsOutcomeKind.Waiting, waiter.Answer));
            return await waiter.Outcome;
        }
        finally { _waiters.Remove(waiter); }
    }

    private void Settle(CloudFriendsEngine.News news)
    {
        foreach (var waiter in _waiters.Where(w => !w.IsSettled).ToArray())
        {
            foreach (var happened in news.Events)
            {
                if (happened is FriendsEvent.Refused refused)
                {
                    if (refused.Action == waiter.Action && waiter.IsAbout(refused.Ids)) waiter.Settle(Refusal(refused.Action, refused.Code, refused.RetryAfterMs));
                }
                else if (waiter.Ends?.Invoke(happened) == true) waiter.Settle(new(FriendsOutcomeKind.Done, waiter.Answer));
            }
            if (!waiter.IsAsked) continue;
            if (news.Reached == false) waiter.Settle(new(FriendsOutcomeKind.Waiting, waiter.Answer));
            else if (waiter.Ends is null && news.State is not null && !State.Busy.Contains(waiter.Action)) waiter.Settle(new(FriendsOutcomeKind.Done, waiter.Answer));
        }
    }

    /// <summary>Does <paramref name="action"/> with nothing to wait for; a refusal goes to <see cref="Failed"/>.</summary>
    public async void Send(string action, JsonObject? args = null)
    {
        var outcome = await PerformAsync(action, args);
        if (outcome.IsRefused && !_disposed) Failed?.Invoke(outcome.Problem!);
    }

    /// <summary>An action that only asks and changes nothing (<c>playlist_get</c>, <c>safety_code</c>, …); null when it can't be answered.</summary>
    public async Task<JsonObject?> AskAsync(string action, JsonObject? args = null)
    {
        if (!IsOpen) return null;
        try { return await _engine.AskAsync(action, args ?? new()); }
        catch (Exception e) when (e is CloudException or OperationCanceledException or ObjectDisposedException) { return null; }
    }

    /// <summary>Changes a shared playlist, on top of whatever friends did to it meanwhile. False when it is gone, or friends are closed.</summary>
    public async Task<bool> EditAsync(string playlist, params SharedPlaylistEdit[] edits)
    {
        if (!IsOpen) return false;
        try { await _engine.EditAsync(playlist, edits); return true; }
        catch (Exception e) when (e is CloudException or OperationCanceledException or ObjectDisposedException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>What the host plays and what this device plays, every few seconds: it has no button, so a refusal is only noted.</summary>
    public async Task SayAsync(string action, JsonObject args)
    {
        if (!IsOpen) return;
        try { await _engine.ActAsync(action, args); }
        catch (Exception e) when (e is CloudException or OperationCanceledException or ObjectDisposedException or IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"Koda Cloud: {action} wasn't said: {e.Message}");
        }
    }

    bool IRoomLink.ClientLeads => _engine.ClientSaysSave;
    string IRoomLink.Me => State.Me.Account;

    // MARK: What this device plays, for friends

    /// <param name="At">When it was true, on this PC's clock in milliseconds.</param>
    private sealed record Shared(string? Item, bool IsPlaying, long Position, long At, bool IsPrivate)
    {
        /// <summary><paramref name="other"/> says nothing new: the same thing, where it would have got to by now.</summary>
        public bool Covers(Shared other) => Item == other.Item && IsPlaying == other.IsPlaying && IsPrivate == other.IsPrivate
            && Math.Abs(Position + (IsPlaying ? other.At - At : 0) - other.Position) < 3000;
    }

    private const int RecentPlays = 10;
    private Shared? _shared;
    private CancellationTokenSource? _sharing;
    private IReadOnlySet<string> _listeners = new HashSet<string>();
    private IReadOnlySet<string> _sharedWith = new HashSet<string>();

    /// <summary>What plays here changed: friends hear of it once for a scrub or a run of skips.</summary>
    public void PlayingChanged()
    {
        Room.PlayingChanged();
        ShareSoon(TimeSpan.FromMilliseconds(600));
    }

    private async void ShareSoon(TimeSpan after)
    {
        if (!IsOpen || _disposed) return;
        _sharing?.Cancel();
        var sharing = _sharing = new();
        try { await Task.Delay(after, sharing.Token); await ShareAsync(again: false); }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Tells the client what plays here. Who hears it is decided there: each friend's switch and
    /// the one that hides from everyone. <paramref name="again"/>: even when nothing changed.
    /// </summary>
    private async Task ShareAsync(bool again)
    {
        var listeners = State.Listeners;
        if (!IsReady || listeners.Count == 0) { _shared = null; return; }
        var isPrivate = _host.IsPrivate;
        var presence = isPrivate ? null : _host.Presence(ServerNow);
        var now = new Shared(presence?.Object("item")?.Text("youtube_id"), presence?.Bool("playing") == true, presence?.Int("position_ms") ?? 0, Now, isPrivate);
        if (!again && listeners.IsSubsetOf(_sharedWith) && _shared?.Covers(now) == true) return;
        _shared = now;
        _sharedWith = listeners;
        var recent = isPrivate ? [] : _host.RecentPlays(RecentPlays).Select(play => (JsonNode?)new JsonObject
        {
            ["item"] = CloudItem.Of(play.Song).Write(), ["played_ms"] = play.Date.ToUnixTimeMilliseconds(),
        });
        await SayAsync("activity", new() { ["presence"] = presence, ["recent"] = new JsonArray([.. recent]), ["incognito"] = isPrivate });
    }

    // MARK: Blends

    /// <summary>Gives the client what this profile plays most when a blend waits for it.</summary>
    private async void GiveSamples()
    {
        // Once for each blend and week, so a slow answer isn't given them twice.
        var waiting = State.Blends.Where(blend => blend.NeedsSample && _sampled.Add($"{blend.Id}:{blend.Week}")).ToArray();
        if (waiting.Length == 0) return;
        var plays = await Task.Run(_host.AllPlays);
        var songs = BlendSample.Picks(plays, DateTimeOffset.UtcNow, _host.IsHidden)
            .Select(pick => (JsonNode?)new JsonObject { ["item"] = CloudItem.Of(pick.Song).Write(), ["plays"] = pick.Plays });
        JsonNode?[] picked = [.. songs];
        if (picked.Length == 0)
        {
            // Nothing played yet: said now, it would count for the whole week. Looked at again later.
            foreach (var blend in waiting) _sampled.Remove($"{blend.Id}:{blend.Week}");
            return;
        }

        await SayAsync("blend_sample", new() { ["songs"] = new JsonArray(picked) });
    }
}
