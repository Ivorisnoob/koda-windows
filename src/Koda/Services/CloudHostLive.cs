using System.Text.Json.Nodes;
using Koda.Core;
using Koda.Core.Cloud;
using Koda.Helpers;
using Koda.Pages;
using Koda.Playback;

namespace Koda.Services;

internal static partial class CloudHost
{
    internal sealed record Device(string Id, string Name, bool Online, string? NowPlaying);
    private sealed partial class Session
    {
        internal string? DeviceId;
        internal readonly Dictionary<string, string> Devices = new(StringComparer.Ordinal);
        internal readonly HashSet<string> Online = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, (JsonObject packet, DateTimeOffset heard)> Peers = new(StringComparer.Ordinal);
        internal CancellationTokenSource? LiveCancel;
        internal CloudLive? Live;
        internal Task? LiveTask;
        internal bool SendingPresence;
        internal DateTimeOffset LastPresence;
    }

    internal static Device[] Devices => _session is { } session && session.DeviceId is not null
        ? session.Devices.Where(x => x.Key != session.DeviceId).Select(x => new Device(x.Key, x.Value,
            session.Live?.IsConnected == true && session.Online.Contains(x.Key), PlayingTitle(session, x.Key))).ToArray()
        : [];

    internal sealed record Remote(string Id, string Name, CloudItem Item, bool Playing, long PositionMs, long? Volume);

    // What the other devices that are on now are playing, freshest first, read from their presence.
    internal static Remote[] Playing => _session is { } session && session.DeviceId is not null && session.Live?.IsConnected == true
        ? session.Peers.Where(x => x.Key != session.DeviceId && session.Online.Contains(x.Key)
                && DateTimeOffset.UtcNow - x.Value.heard <= TimeSpan.FromSeconds(90))
            .OrderByDescending(x => x.Value.heard)
            .Select(x => CloudItem.Read(x.Value.packet["item"]) is { } item
                ? new Remote(x.Key, session.Devices.GetValueOrDefault(x.Key, "Another device"), item,
                    x.Value.packet["playing"]?.GetValue<bool>() == true,
                    CloudInbox.Number(x.Value.packet, "position_ms") ?? 0, CloudInbox.Number(x.Value.packet, "volume_percent"))
                : null)
            .OfType<Remote>().ToArray()
        : [];

    private static string? PlayingTitle(Session session, string id)
    {
        if (session.Live?.IsConnected != true || !session.Online.Contains(id) || !session.Peers.TryGetValue(id, out var state)
            || DateTimeOffset.UtcNow - state.heard > TimeSpan.FromSeconds(90)) return null;
        return CloudItem.Read(state.packet["item"])?.Title;
    }

    private static async Task ReadDevices(Session session, CancellationToken ct)
    {
        var info = await session.Account.OpenAsync(ct);
        if (info is null) return;
        session.DeviceId = CloudInbox.Text(info, "device_id");
        session.AccountDevices = CloudDevice.Read(info);
        session.Devices.Clear();
        foreach (var device in session.AccountDevices) session.Devices[device.Id] = device.Label;
    }

    private static void StartLive(Session session)
    {
        if (session.LiveTask is not null) return; // A superseded connection never restarts itself.
        session.LiveCancel = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime.Token);
        var live = new CloudLive(session.Account, (frame, ct) => LiveFrame(session, frame, ct));
        session.Live = live;
        session.LiveTask = Watch(live.RunAsync(session.LiveCancel.Token));

        async Task Watch(Task running)
        {
            try { await running; }
            finally
            {
                // The server ends the connection for good when this PC is taken off the account.
                if (live.StoppedBy == "device_removed" && _session == session)
                    _queue?.TryEnqueue(() => { session.Removed = true; session.Status = "This PC was removed from your Koda Cloud account."; Changed?.Invoke(); });
            }
        }
    }

    private static async Task StopLive(Session session)
    {
        if (session.LiveCancel is not { } cancel) return;
        await cancel.CancelAsync();
        try { if (session.LiveTask is { } task) await task; }
        catch (Exception e) when (e is OperationCanceledException or CloudException or HttpRequestException) { }
        finally
        {
            session.Live = null; session.LiveTask = null; session.LiveCancel = null;
            session.Online.Clear(); session.Peers.Clear(); cancel.Dispose();
        }
    }

    private static void PresencesChanged()
    {
        if (_session is { } session) _ = PublishPresence(session);
    }

    private static long Milliseconds(double sec)
        => !double.IsFinite(sec) || sec < 0 ? 0 : (long)Math.Min(sec * 1000, int.MaxValue);

    internal static CloudItem ItemFor(Song song) => new("song", song.Id, song.Title, song.ArtistLine,
        song.Artwork?.Url.ToString(), song.Duration is { } d ? Milliseconds(d) : null);

    private static Song ToSong(CloudItem item)
    {
        var art = Uri.TryCreate(item.ArtworkUrl, UriKind.Absolute, out var image) ? new Artwork(image) : null;
        return new(item.Id, item.Title.Length == 0 ? item.Id : item.Title, item.Artist, [], null,
            item.DurationMs is { } d ? d / 1000d : null, art, false, null);
    }

    private static async Task PublishPresence(Session session, bool immediate = false)
    {
        if (session.SendingPresence || session.Live?.IsConnected != true || session.Lifetime.IsCancellationRequested) return;
        var now = DateTimeOffset.UtcNow;
        if (!immediate && now - session.LastPresence < TimeSpan.FromMilliseconds(500)) return;
        session.LastPresence = now;
        session.SendingPresence = true;
        try
        {
            var ct = session.Lifetime.Token;
            var player = PlaybackService.Instance;
            var item = player.CurrentSong is { } song ? ItemFor(song).Write() : null;
            await session.Live.SendAsync(new JsonObject
            {
                ["kind"] = "presence", ["mode"] = item is null ? "idle" : "music", ["item"] = item,
                ["position_ms"] = Milliseconds(player.PositionSeconds), ["at_server_ms"] = await session.Account.LiveServerTimeAsync(ct),
                ["playing"] = item is not null && player.IsPlaying, ["rate_permille"] = 1000,
                ["queue_length"] = player.Queue.Items.Count, ["volume_percent"] = (int)Math.Clamp(App.Volume, 0, 100),
            }, null, false, ct);
        }
        catch (Exception e) when (e is CloudException or OperationCanceledException or HttpRequestException or ObjectDisposedException) { }
        finally { session.SendingPresence = false; }
    }

    private static async Task LiveFrame(Session session, JsonObject frame, CancellationToken ct)
    {
        if (_session != session || Profiles.Roster.ActiveId != session.Id) return;
        var type = CloudInbox.Text(frame, "type");
        if (type is "peers" or "welcome")
        {
            session.Online.Clear();
            foreach (var item in frame["online"]?.AsArray() ?? new JsonArray())
                if (item is not null) session.Online.Add(item.GetValue<string>());
            foreach (var id in session.Peers.Keys.Where(id => !session.Online.Contains(id)).ToArray())
                session.Peers.Remove(id);
            Changed?.Invoke();
            if (type == "welcome")
            {
                await PublishPresence(session, immediate: true);
                Hinted(session); // Anything missed while the connection was down.
            }
        }
        else if (type is "sync_hint" or "chain_hint") Hinted(session);
        else if (type == "self" && frame["message"] is JsonObject packet && CloudInbox.Text(frame, "from") is { } from)
        {
            var kind = CloudInbox.Text(packet, "kind");
            if (kind == "presence")
            {
                session.Peers[from] = (packet, DateTimeOffset.UtcNow);
                Changed?.Invoke();
            }
            else if (kind == "command" && CloudInbox.Text(packet, "target_device_id") == session.DeviceId)
            {
                await ApplyCommand(packet, ct);
                await PublishPresence(session, immediate: true);
            }
            else if (kind?.StartsWith("handoff_", StringComparison.Ordinal) == true)
                await HandoffFrame(session, from, packet, ct);
        }
    }

    private static async Task ApplyCommand(JsonObject packet, CancellationToken ct)
    {
        var player = PlaybackService.Instance;
        var action = CloudInbox.Text(packet, "action");
        var item = CloudItem.Read(packet["item"]);
        switch (action)
        {
            case "play": player.Play(); break;
            case "pause": player.Pause(); break;
            case "next": await player.NextAsync(); break;
            case "previous": await player.PreviousAsync(); break;
            case "seek": player.SeekSeconds(Math.Clamp((CloudInbox.Number(packet, "position_ms") ?? 0) / 1000d, 0, Math.Max(0, player.DurationSeconds))); break;
            case "set_volume": App.SetVolume(Math.Clamp(CloudInbox.Number(packet, "volume_percent") ?? 0, 0, 100)); player.SetVolumePercent(App.Volume); break;
            case "like" when item?.Kind == "song":
                var song = ToSong(item);
                if (!App.Library.IsLiked(song)) App.Library.ToggleLike(song);
                break;
            case "queue_add" when item?.Kind == "song":
                if (packet["play_next"]?.GetValue<bool>() == true) await player.PlayNextAsync(ToSong(item));
                else player.AddToQueue([ToSong(item)], announce: false);
                break;
            case "queue_remove" when Guid.TryParseExact(CloudInbox.Text(packet, "occurrence_id"), "N", out var remove):
                player.Remove(remove); break;
            case "queue_move" when Guid.TryParseExact(CloudInbox.Text(packet, "occurrence_id"), "N", out var move):
                var index = player.Queue.Upcoming.ToList().FindIndex(i => i.Id == move);
                var to = CloudInbox.Number(packet, "to_index");
                if (index >= 0 && to is >= 0 and <= int.MaxValue) player.MoveUpcoming(index, (int)to.Value);
                break;
            case "play_item" or "open_item" when item is not null: await ReceiveItem(action, item, ct); break;
        }
    }

    internal static async Task SendItemAsync(Device device, string action, CloudItem item, CancellationToken ct = default)
    {
        var session = Current();
        if (await session.Account.OpenAsync(ct) is null)
            throw new CloudException("no_account", "Connect this profile to Koda Cloud first.");
        if (item.Kind == "playlist" && item.Id.StartsWith("VL", StringComparison.Ordinal)) item = item with { Id = item.Id[2..] };
        var command = new JsonObject { ["kind"] = "command", ["action"] = action, ["target_device_id"] = device.Id, ["item"] = item.Write() };
        if (session.Live?.IsConnected == true && session.Online.Contains(device.Id))
        {
            // Do not fall back to an inbox after an ambiguous send, which could play twice.
            if (!await session.Live.SendAsync(command, device.Id, false, ct))
                throw new CloudException("could_not_reach", $"Couldn't reach {device.Name}.");
            App.Shell?.Note($"Sent to {device.Name}.");
            return;
        }
        await session.Account.QueueDeliveryAsync(device.Id, action, item, ct);
        await Sync(session, true, ct);
        App.Shell?.Note($"Queued for {device.Name}.");
    }

    internal static async Task<Device[]> ReadSendDevicesAsync(CancellationToken ct = default)
    {
        var session = Current();
        if (await session.Account.OpenAsync(ct) is null) return [];
        await session.Account.ReadAccountAsync(ct);
        await ReadDevices(session, ct);
        return Devices;
    }

    /// <summary>Sends a command to a device that's on now. Null once the device shows it did it,
    /// else what went wrong, in words.</summary>
    internal static async Task<string?> ControlDeviceAsync(string id, string action, long amount = 0)
    {
        var session = Current();
        if (session.Live is not { } live) return "Turn on Sync Automatically in Koda Cloud to control another device.";
        var name = session.Devices.GetValueOrDefault(id, "the device");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime.Token);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        var before = session.Peers.GetValueOrDefault(id);
        var sentAt = DateTimeOffset.UtcNow;
        var message = new JsonObject { ["kind"] = "command", ["target_device_id"] = id, ["action"] = action };
        if (action == "seek") message["position_ms"] = amount;
        if (action == "set_volume") message["volume_percent"] = amount;
        try
        {
            if (!await live.SendAsync(message, id, true, ct)) return $"Couldn't reach {name}.";
            while (!ct.IsCancellationRequested)
            {
                if (session.Peers.TryGetValue(id, out var state) && state.heard >= sentAt && state.packet != before.packet)
                {
                    var packet = state.packet;
                    var correct = action switch
                    {
                        "play" => packet["playing"]?.GetValue<bool>() == true,
                        "pause" => packet["playing"]?.GetValue<bool>() == false,
                        "seek" => Math.Abs((CloudInbox.Number(packet, "position_ms") ?? long.MaxValue) - amount) <= 2_500,
                        "set_volume" => CloudInbox.Number(packet, "volume_percent") == amount,
                        "next" or "previous" => !JsonNode.DeepEquals(packet["item"], before.packet?["item"]),
                        _ => true,
                    };
                    if (correct) return null;
                }
                await Task.Delay(125, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        return $"Couldn't confirm the command on {name}.";
    }

    private static async Task ReceiveItem(string action, CloudItem item, CancellationToken ct)
    {
        var player = PlaybackService.Instance;
        var play = action == "play_item";
        try
        {
            switch (item.Kind)
            {
                case "song":
                    var song = ToSong(item);
                    if (play) await player.PlayNowAsync(song, [song]);
                    else _ = OfferToPlay(song, Profiles.Roster.ActiveId, ct);
                    break;
                case "album":
                    if (play)
                    {
                        var album = await EngineHost.Music.AlbumAsync(item.Id, ct);
                        if (album.Songs.Length > 0) { await player.PlayNowAsync(album.Songs[0], album.Songs); break; }
                    }
                    Navigator.Go(typeof(Pages.AlbumPage), item.Id);
                    break;
                case "playlist":
                    var browseId = item.Id.StartsWith("VL", StringComparison.Ordinal) ? item.Id : "VL" + item.Id;
                    if (play)
                    {
                        var tracks = await EngineHost.Music.PlaylistSongsAsync(browseId, cancellation: ct);
                        if (tracks.Length > 0) { await player.PlayNowAsync(tracks[0], tracks); break; }
                    }
                    Navigator.Go(typeof(Pages.PlaylistPage), browseId);
                    break;
                case "artist":
                    if (play)
                    {
                        var artist = await EngineHost.Music.ArtistAsync(item.Id, ct);
                        if (artist.TopSongs.Length > 0) { await player.PlayNowAsync(artist.TopSongs[0], artist.TopSongs); break; }
                    }
                    Navigator.Go(typeof(Pages.ArtistPage), item.Id);
                    break;
                case "video":
                    if (!App.Settings.ShowsVideos)
                    {
                        App.Shell?.Note("A video was sent to this PC, but videos are turned off.");
                        break;
                    }
                    if (play || await Dialogs.ConfirmAsync("Video sent to this PC", item.Title, "Play"))
                    {
                        var songData = ToSong(item);
                        App.Shell?.OpenVideo(new Koda.Core.Video.Video(item.Id, songData.Title,
                            new Koda.Core.Video.ChannelRef(null, item.Artist), songData.Artwork, songData.Duration));
                    }
                    break;
            }
        }
        catch (Exception e) when (e is MusicException or HttpRequestException)
        {
            App.Shell?.Note("The device’s item couldn’t be opened.");
        }
    }

    private static async Task OfferToPlay(Song song, Guid profile, CancellationToken ct)
    {
        if (await Dialogs.ConfirmAsync("Sent to this PC", song.Title, "Play") &&
            !ct.IsCancellationRequested && Profiles.Roster.ActiveId == profile)
            await PlaybackService.Instance.PlayNowAsync(song, [song]);
    }
}
