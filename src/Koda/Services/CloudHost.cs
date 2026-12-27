using Koda.Core;
using Koda.Core.Cloud;
using Koda.Core.Profiles;
using Koda.Interop;
using Microsoft.UI.Dispatching;
using Windows.Networking.Connectivity;

namespace Koda.Services;

/// <summary>One native account and one background sync loop for the active Windows profile.</summary>
internal static partial class CloudHost
{
    private static Session? _session;
    private static DispatcherQueueTimer? _timer;
    private static DispatcherQueue? _queue;
    private static bool _switching;
    /// <summary>Raised whenever anything below changes, from any thread: handlers hop to their own.</summary>
    internal static event Action? Changed;
    internal static string? LastStatus => _session?.Status;
    /// <summary>Why the last automatic sync failed, until one succeeds.</summary>
    internal static string? LastError => _session?.Error;
    internal static IReadOnlySet<string> Offline => _session?.Marks ?? new HashSet<string>();
    internal static DateTimeOffset? LastSynced => _session?.Pace.LastSynced;
    internal static bool IsSyncing => _session?.Syncing == true;
    /// <summary>The server or another device took this PC off the account.</summary>
    internal static bool IsRemoved => _session?.Removed == true;
    internal static CloudPlan? Plan => _session?.Plan;
    /// <summary>This profile is on an account and this PC still belongs to it.</summary>
    internal static bool IsConnected => _session is { DeviceId: not null, Removed: false };
    /// <summary>Whether there is an account is known: false for a moment as Koda opens or changes profile.</summary>
    internal static bool IsAccountKnown => _session?.IsRead == true;
    /// <summary>Every active device of the account, this PC included, as of the last sync.</summary>
    internal static CloudDevice[] AccountDevices => _session?.AccountDevices ?? [];

    private sealed partial class Session(KodaProfile profile) : IAsyncDisposable
    {
        internal readonly Guid Id = profile.Id;
        internal readonly string Folder = Profiles.Roster.Folder(profile);
        internal readonly string Prefix = ProfileRoster.CloudCredentialTarget(profile) + "|";
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly CloudAccount Account = new(Profiles.Roster.Folder(profile), new CredentialStore(ProfileRoster.CloudCredentialTarget(profile)));
        internal readonly SemaphoreSlim SyncGate = new(1);
        internal readonly Dictionary<string, (DateTimeOffset at, Song[] songs)> Resolved = new(StringComparer.Ordinal);
        internal IReadOnlySet<string> Marks = new HashSet<string>();
        internal string? Status;
        internal string? Error;
        internal readonly CloudSyncPace Pace = new();
        internal bool Syncing;
        internal bool Removed;
        /// <summary>What is saved here was looked at: whether the profile is on an account is known.</summary>
        internal bool IsRead;
        internal CloudPlan? Plan;
        internal DateTimeOffset PlanRead;
        internal CloudDevice[] AccountDevices = [];
        // Syncing and the live connection are on unless turned off, as on Android and iPhone,
        // where another device's controls and Play Here work without a setting.
        internal string OffMarker => Path.Combine(Folder, "cloud-auto-sync-off");
        internal bool Auto => !File.Exists(OffMarker);
        public async ValueTask DisposeAsync()
        {
            Friends?.Dispose();
            await Lifetime.CancelAsync();
            await StopLive(this);
            await SyncGate.WaitAsync();
            try { await Account.DisposeAsync(); }
            finally { SyncGate.Release(); Lifetime.Dispose(); }
        }
    }

    private static Session Current()
    {
        if (_switching) throw new InvalidOperationException("Koda Cloud is changing profiles.");
        var profile = Profiles.Roster.Active;
        if (_session is not null && _session.Id != profile.Id)
            throw new InvalidOperationException("The previous Koda Cloud session is still closing.");
        return _session ??= WithFriends(new Session(profile));
    }

    internal static CloudAccount ActiveAccount => Current().Account;
    internal static bool BackgroundEnabled => Current().Auto;

    internal static void Start(DispatcherQueue queue)
    {
        _queue = queue;
        _timer ??= queue.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(25);
        _timer.Tick += async (_, _) =>
        {
            await BackgroundTick();
            if (_session is { } session && session.Auto) await PublishPresence(session);
        };
        Koda.Playback.PlaybackService.Instance.TrackChanged += PresencesChanged;
        Koda.Playback.PlaybackService.Instance.PlayStateChanged += PresencesChanged;
        Koda.Playback.PlaybackService.Instance.QueueChanged += PresencesChanged;
        StartFriends();
        App.Library.Changed += () => queue.TryEnqueue(LibraryChanged);
        _timer.Start();
        _ = ReadLocalDevice();
        _ = BackgroundTick();
    }

    /// <summary>Whether this profile is on an account, and its devices, from what's saved here
    /// (no network): Send to Device and Keep Offline show from launch, Sync Automatically or not.</summary>
    private static async Task ReadLocalDevice()
    {
        Session session;
        try { session = Current(); }
        catch (InvalidOperationException) { return; }
        if (session.DeviceId is not null) return;
        // A state that won't open is for the Koda Cloud page to explain, not for launch.
        try { await ReadDevices(session, session.Lifetime.Token); }
        catch (Exception) { return; }
        finally { session.IsRead = true; }
        // What friends were up to when Koda last heard shows before any connection does.
        if (session.DeviceId is not null) await session.Friends!.OpenAsync();
        Changed?.Invoke();
    }

    private static async Task BackgroundTick()
    {
        Session session;
        try { session = Current(); }
        catch (InvalidOperationException) { return; }
        if (!session.Auto || session.Removed || session.Lifetime.IsCancellationRequested
            || !session.Pace.Due(DateTimeOffset.UtcNow)) return;
        try { await Sync(session, false, session.Lifetime.Token); }
        catch (Exception e)
        {
            if (session.Lifetime.IsCancellationRequested) return;
            session.Status = session.Error = Error(e);
            Changed?.Invoke();
        }
    }

    /// <summary>A like, a save or a play here: it goes up half a minute later, with whatever else
    /// changed meanwhile. A change made while a sync runs isn't in what that sync sends, so it
    /// counts too (one the sync itself brought down only costs a quick sync with nothing to send).</summary>
    private static void LibraryChanged()
    {
        if (_session is not { } session || !session.Auto) return;
        session.Pace.Changed(DateTimeOffset.UtcNow);
    }

    /// <summary>The server says another device wrote something: sync now rather than at the next turn.</summary>
    private static void Hinted(Session session)
    {
        session.Pace.Hinted(DateTimeOffset.UtcNow);
        _ = BackgroundTick();
    }

    internal static async Task SwitchAwayAsync()
    {
        _switching = true;
        if (_session is not { } session) return;
        // Drop it only after cancellation has drained the prior profile, so an app callback
        // cannot start two writers for the same Cloud account state file.
        await session.DisposeAsync();
        if (_session == session) _session = null;
        Changed?.Invoke();
        // Their friends and their room are not the next profile's.
        FriendsChanged?.Invoke();
        RoomChanged?.Invoke();
    }

    internal static void ProfileSwitched()
    {
        _switching = false;
        _ = ReadLocalDevice();
        _ = BackgroundTick();
    }

    internal static async Task ToggleBackgroundAsync(bool enabled, CancellationToken ct = default)
    {
        var session = Current();
        if (enabled)
        {
            File.Delete(session.OffMarker);
            await Sync(session, true, ct);
        }
        else
        {
            Directory.CreateDirectory(session.Folder);
            File.WriteAllText(session.OffMarker, "");
            await StopLive(session);
        }
        Changed?.Invoke();
    }

    /// <summary>Stops the live connection once this PC has left the account. The setting stays
    /// as it was, so joining again picks up where it left off.</summary>
    internal static async Task StopBackgroundAsync()
    {
        var session = Current();
        await StopLive(session);
        session.Removed = false;
        session.LiveElsewhere = false;
        session.Plan = null;
        // Not on an account any more: Devices, Send to Device and Keep Offline go away.
        session.DeviceId = null;
        session.Devices.Clear();
        session.AccountDevices = [];
        session.Marks = new HashSet<string>();
        session.Status = session.Error = null;
        Changed?.Invoke();
    }

    /// <summary>Forgets this PC's Cloud keys and state: Leave on this PC, after being removed, or
    /// when the saved state can't be opened. The library here stays.</summary>
    internal static async Task LeaveAsync(CancellationToken ct = default)
    {
        var session = Current();
        await StopBackgroundAsync();
        await session.Account.DisconnectAsync(ct);
        Changed?.Invoke();
    }

    /// <summary>The plan and the account's devices, read again for the settings page.</summary>
    internal static async Task RefreshAccountAsync(CancellationToken ct = default)
    {
        var session = Current();
        try
        {
            await session.Account.ReadAccountAsync(ct);
            await ReadDevices(session, ct);
            await ReadPlan(session, force: true, ct);
        }
        catch (CloudException e) when (e.Code == "device_removed") { MarkRemoved(session); }
        finally { Changed?.Invoke(); }
    }

    private static async Task ReadPlan(Session session, bool force, CancellationToken ct)
    {
        if (!force && session.Plan is not null && DateTimeOffset.UtcNow - session.PlanRead < TimeSpan.FromMinutes(30)) return;
        try
        {
            session.Plan = CloudPlan.Read(await session.Account.ReadUsageAsync(ct));
            session.PlanRead = DateTimeOffset.UtcNow;
        }
        catch (Exception e) when (e is HttpRequestException || e is CloudException { Code: not "device_removed" }) { }
    }

    private static void MarkRemoved(Session session)
    {
        session.Removed = true;
        session.Status = "This PC was removed from your Koda Cloud account.";
        _ = StopLive(session);
    }

    internal static Task SyncNowAsync(CancellationToken ct = default) => Sync(Current(), true, ct);

    private static async Task Sync(Session session, bool wait, CancellationToken ct)
    {
        using var cancellable = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Lifetime.Token);
        var token = cancellable.Token;
        if (wait) await session.SyncGate.WaitAsync(token);
        else if (!await session.SyncGate.WaitAsync(0, token)) return;
        var started = DateTimeOffset.UtcNow;
        session.Syncing = true;
        _queue?.TryEnqueue(() => Changed?.Invoke());
        try
        {
            if (await session.Account.OpenAsync(token) is null) return;
            await ReadDevices(session, token);
            // Asked for (Sync Now, a send): a connection another copy of Koda took is taken back.
            if (session.Auto) StartLive(session, again: wait);
            await ReadPlan(session, force: false, token);
            await session.Account.SyncProfilePreviewAsync(App.Library,
                () => Profiles.Roster.ActiveId == session.Id ? Profiles.Roster.Active.DisplayName : "",
                (expected, remote) =>
                {
                    if (Profiles.Roster.ActiveId != session.Id || Profiles.Roster.Active.DisplayName != expected) return false;
                    Profiles.Roster.Update(session.Id, profile => profile.Name = remote);
                    return true;
                }, token);
            token.ThrowIfCancellationRequested();
            // The sync just learned whether this server has friends.
            await session.Friends!.OpenAsync();
            if (Profiles.Roster.ActiveId != session.Id) return;
            // Again, from the chain this sync just read: a device added or renamed shows now.
            await ReadDevices(session, token);
            session.Marks = await session.Account.ReadOfflineMarksAsync(token);
            session.Status = session.LiveElsewhere ? ElsewhereStatus : "Cloud is up to date.";
            foreach (var delivery in await session.Account.TakeInboxAsync(token))
                await ReceiveItem(delivery.Action, delivery.Item, token);
            await ApplyOffline(session, token);
            session.Removed = false;
            session.Error = null;
            session.Pace.Synced(DateTimeOffset.UtcNow, started);
        }
        catch (CloudException e) when (e.Code == "device_removed")
        {
            MarkRemoved(session);
            throw;
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            session.Pace.Failed(DateTimeOffset.UtcNow);
            throw;
        }
        finally { session.Syncing = false; session.SyncGate.Release(); Changed?.Invoke(); }
    }

    private static string OfflineKey(string key) =>
        key.StartsWith("playlist:VL", StringComparison.Ordinal) ? "playlist:" + key[11..] : key;

    /// <summary>Whether an album or playlist is kept offline across the account's devices.</summary>
    internal static bool IsKeptOffline(string key) => Offline.Contains(OfflineKey(key));

    /// <summary>Keeps an album or playlist offline on every device, or stops. <paramref name="ensureSaved"/>
    /// saves it to the library if it isn't, and says whether it had to.</summary>
    internal static async Task ToggleOfflineAsync(string key, Func<bool> ensureSaved, CancellationToken ct = default)
    {
        var session = Current();
        key = OfflineKey(key);
        if (await session.Account.OpenAsync(ct) is null)
            throw new CloudException("no_account", "Connect this profile in Settings → Koda Cloud first.");
        // What the button showed is what's asked for. Only a saved item can be kept offline, so
        // one saved just now goes up first, in the same sync that brings the marks up to date
        // when the last one was a while ago.
        var keep = !session.Marks.Contains(key);
        var saved = keep && ensureSaved();
        if (saved || session.Pace.LastSynced is not { } synced || DateTimeOffset.UtcNow - synced > TimeSpan.FromMinutes(1))
            await Sync(session, true, ct);
        await session.Account.SetOfflineMarkAsync(key, keep, ct);
        await Sync(session, true, ct);
        App.Shell?.Note(keep ? "Keeping this offline across devices." : "No longer kept offline across devices.");
    }

    private static async Task ApplyOffline(Session session, CancellationToken ct)
    {
        var active = session.Marks.Select(key => session.Prefix + key).ToHashSet(StringComparer.Ordinal);
        App.Downloads.RemoveMissingCloudCollections(session.Prefix, active);
        var network = NetworkInformation.GetInternetConnectionProfile();
        var cost = network?.GetConnectionCost();
        if (network?.GetNetworkConnectivityLevel() != NetworkConnectivityLevel.InternetAccess
            || cost is null || cost.NetworkCostType != NetworkCostType.Unrestricted
            || cost.Roaming || cost.OverDataLimit || cost.ApproachingDataLimit)
        {
            if (active.Count > 0) session.Status = "Offline items are waiting for an unmetered connection.";
            return;
        }
        var now = DateTimeOffset.UtcNow;
        foreach (var key in session.Marks)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                Song[] songs;
                if (key.StartsWith("own:", StringComparison.Ordinal))
                {
                    if (!Guid.TryParse(key[4..], out var id) || App.Library.UserPlaylist(id) is not { } playlist) continue;
                    songs = playlist.Songs;
                }
                else if (session.Resolved.TryGetValue(key, out var cached) && now - cached.at < TimeSpan.FromDays(1))
                    songs = cached.songs;
                else
                {
                    if (key.StartsWith("album:", StringComparison.Ordinal))
                        songs = (await EngineHost.Music.AlbumAsync(key[6..], ct)).Songs;
                    else if (key.StartsWith("playlist:", StringComparison.Ordinal))
                        songs = await EngineHost.Music.PlaylistSongsAsync("VL" + key[9..], cancellation: ct);
                    else continue;
                    session.Resolved[key] = (now, songs);
                }
                ct.ThrowIfCancellationRequested();
                if (Profiles.Roster.ActiveId != session.Id) return;
                App.Downloads.SetCloudCollection(session.Prefix + key, songs);
            }
            catch (Exception e) when (e is MusicException or HttpRequestException)
            {
                session.Status = "Some offline items will be retried.";
            }
        }
    }

    internal static string Error(Exception e) => e switch
    {
        CloudException { Code: "device_removed" } => "This PC was removed from your Koda Cloud account.",
        CloudException { Code: "limit_reached" } => "This PC only receives changes until a device is removed from the account.",
        CloudException => e.Message,
        _ => "Koda Cloud couldn't connect. Try again.",
    };

    /// <summary>Whether the account's state on this PC is there to open: false after it's lost, when
    /// the only way on is to leave and set up again.</summary>
    internal static bool IsBroken(Exception e) => e is CloudException { Code: "local_state" };
}
