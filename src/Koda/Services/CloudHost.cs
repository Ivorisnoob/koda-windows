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
    private static bool _switching;
    internal static event Action? Changed;
    internal static string? LastStatus => _session?.Status;
    internal static IReadOnlySet<string> Offline => _session?.Marks ?? new HashSet<string>();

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
        internal string Marker => Path.Combine(Folder, "cloud-auto-sync");
        internal bool Auto => File.Exists(Marker);
        public async ValueTask DisposeAsync()
        {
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
        return _session ??= new Session(profile);
    }

    internal static CloudAccount ActiveAccount => Current().Account;
    internal static bool BackgroundEnabled => Current().Auto;

    internal static void Start(DispatcherQueue queue)
    {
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
        _timer.Start();
        _ = BackgroundTick();
    }

    private static async Task BackgroundTick()
    {
        Session session;
        try { session = Current(); }
        catch (InvalidOperationException) { return; }
        if (!session.Auto || session.Lifetime.IsCancellationRequested) return;
        try { await Sync(session, false, session.Lifetime.Token); }
        catch (Exception e)
        {
            if (session.Lifetime.IsCancellationRequested) return;
            session.Status = Error(e);
            Changed?.Invoke();
        }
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
    }

    internal static void ProfileSwitched() { _switching = false; _ = BackgroundTick(); }

    internal static async Task ToggleBackgroundAsync(bool enabled, CancellationToken ct = default)
    {
        var session = Current();
        if (enabled)
        {
            Directory.CreateDirectory(session.Folder);
            File.WriteAllText(session.Marker, "");
            await Sync(session, true, ct);
        }
        else
        {
            File.Delete(session.Marker);
            await StopLive(session);
        }
        Changed?.Invoke();
    }

    internal static async Task StopBackgroundAsync()
    {
        var session = Current();
        File.Delete(session.Marker);
        await StopLive(session);
    }

    internal static Task SyncNowAsync(CancellationToken ct = default) => Sync(Current(), true, ct);

    private static async Task Sync(Session session, bool wait, CancellationToken ct)
    {
        using var cancellable = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Lifetime.Token);
        var token = cancellable.Token;
        if (wait) await session.SyncGate.WaitAsync(token);
        else if (!await session.SyncGate.WaitAsync(0, token)) return;
        try
        {
            if (await session.Account.OpenAsync(token) is null) return;
            await ReadDevices(session, token);
            if (session.Auto) StartLive(session);
            await session.Account.SyncProfilePreviewAsync(App.Library,
                () => Profiles.Roster.ActiveId == session.Id ? Profiles.Roster.Active.DisplayName : "",
                (expected, remote) =>
                {
                    if (Profiles.Roster.ActiveId != session.Id || Profiles.Roster.Active.DisplayName != expected) return false;
                    Profiles.Roster.Update(session.Id, profile => profile.Name = remote);
                    return true;
                }, token);
            token.ThrowIfCancellationRequested();
            if (Profiles.Roster.ActiveId != session.Id) return;
            session.Marks = await session.Account.ReadOfflineMarksAsync(token);
            session.Status = "Cloud is up to date.";
            foreach (var delivery in await session.Account.TakeInboxAsync(token))
                await ReceiveItem(delivery.Action, delivery.Item, token);
            await ApplyOffline(session, token);
        }
        finally { session.SyncGate.Release(); Changed?.Invoke(); }
    }

    internal static async Task ToggleOfflineAsync(string key, Action ensureSaved, CancellationToken ct = default)
    {
        var session = Current();
        if (key.StartsWith("playlist:VL", StringComparison.Ordinal)) key = "playlist:" + key[11..];
        if (await session.Account.OpenAsync(ct) is null)
            throw new CloudException("no_account", "Connect this profile in Settings → Koda Cloud first.");
        // Read recent remote marks before deciding whether to mark or unmark.
        await Sync(session, true, ct);
        var keep = !session.Marks.Contains(key);
        if (keep)
        {
            ensureSaved();
            await Sync(session, true, ct);
        }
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

    internal static string Error(Exception e) => e is CloudException ? e.Message : "Koda Cloud couldn't connect. Try again.";
}
