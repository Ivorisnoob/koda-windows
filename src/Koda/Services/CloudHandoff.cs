using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Koda.Core;
using Koda.Core.Cloud;
using Koda.Playback;

namespace Koda.Services;

internal static partial class CloudHost
{
    private sealed record RequestedPlay(string Device, string Nonce, DateTimeOffset Until,
        TaskCompletionSource<bool> Result)
    {
        internal PlaybackService.CarriedPlay? Play;
    }
    private sealed record OfferedPlay(string Device, string Nonce, Guid Occurrence, int Generation, DateTimeOffset Until);

    private sealed partial class Session
    {
        internal RequestedPlay? Requested;
        internal OfferedPlay? Offered;
    }

    /// <summary>Takes over what another device is playing. Null once it plays here, else what went wrong.</summary>
    internal static async Task<string?> PlayHereAsync(string device)
    {
        var session = Current();
        if (session.Live is not { } live) return "Turn on Sync Automatically in Koda Cloud to take playback here.";
        if (session.Requested is not null) return "A handoff is already in progress.";
        var name = session.Devices.GetValueOrDefault(device, "that device");
        var requested = new RequestedPlay(device, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
            DateTimeOffset.UtcNow.AddSeconds(10), new(TaskCreationOptions.RunContinuationsAsynchronously));
        session.Requested = requested;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var sent = await live.SendAsync(new JsonObject
            {
                ["kind"] = "handoff_request", ["nonce"] = requested.Nonce, ["source_device_id"] = device,
            }, device, false, timeout.Token);
            if (sent && await requested.Result.Task.WaitAsync(timeout.Token)) return null;
        }
        catch (OperationCanceledException) { }
        finally { if (session.Requested == requested) session.Requested = null; }
        return $"Couldn't take playback from {name}.";
    }

    private static async Task HandoffFrame(Session session, string from, JsonObject message, CancellationToken ct)
    {
        if (session.Live is not { } live || session.DeviceId is not { } me
            || CloudInbox.Text(message, "nonce") is not { } nonce || !CloudInbox.ValidId(nonce)) return;
        var now = DateTimeOffset.UtcNow;
        var player = PlaybackService.Instance;
        switch (CloudInbox.Text(message, "kind"))
        {
            case "handoff_request":
                if (CloudInbox.Text(message, "source_device_id") != me || player.Queue.Current is not { } current
                    || session.Offered is { } open && now < open.Until) return;
                var offer = new OfferedPlay(from, nonce, current.Id, player.CloudPlaybackGeneration, now.AddSeconds(10));
                session.Offered = offer;
                player.SuspendCloudCounting(current.Id, offer.Until);
                try
                {
                    if (player.CurrentCloudPlay is { } carried)
                    {
                        var offered = await live.SendAsync(new JsonObject
                        {
                            ["kind"] = "handoff_play", ["nonce"] = nonce, ["target_device_id"] = from,
                            ["started_ms"] = carried.StartedAt.ToUnixTimeMilliseconds(), ["heard_ms"] = carried.HeardMs,
                            ["scrobbled"] = carried.Scrobbled,
                        }, from, false, ct);
                        if (!offered) { player.ResumeCloudCounting(current.Id); session.Offered = null; return; }
                    }
                    // Preserve occurrence IDs and duplicates. Limit to a window that comfortably
                    // fits the shared client's authenticated live frame even for long queues.
                    var start = Math.Max(0, (player.Queue.CurrentIndex ?? 0) - 50);
                    var queue = player.Queue.Items.Skip(start).Take(350).ToArray();
                    var included = queue.Select(x => x.Id).ToHashSet();
                    var encoded = new JsonArray(queue.Select(entry => (JsonNode?)new JsonObject
                    {
                        ["occurrence_id"] = entry.Id.ToString("N"), ["kind"] = "song", ["youtube_id"] = entry.Song.Id,
                        ["hand_queued"] = entry.HandQueued,
                    }).ToArray());
                    var unshuffled = new JsonArray(player.Queue.UnshuffledOrder.Where(included.Contains)
                        .Select(id => (JsonNode?)JsonValue.Create(id.ToString("N"))).ToArray());
                    // The clock before the position, so a wait for it doesn't leave the position behind.
                    var at = await session.Account.LiveServerTimeAsync(ct);
                    var state = new JsonObject
                    {
                        ["kind"] = "handoff_state", ["nonce"] = nonce, ["target_device_id"] = from, ["queue"] = encoded,
                        ["current_occurrence_id"] = current.Id.ToString("N"), ["current"] = ItemFor(current.Song).Write(),
                        ["position_ms"] = Milliseconds(player.PositionSeconds), ["at_server_ms"] = at,
                        ["playing"] = player.IsPlaying, ["rate_permille"] = 1000, ["shuffle"] = player.Queue.IsShuffled,
                        ["unshuffled_order"] = unshuffled, ["repeat"] = player.Queue.Repeat.ToString().ToLowerInvariant(),
                        ["radio_seed"] = player.Autoplay ? current.Song.Id : "",
                    };
                    if (player.Queue.Current?.Id != current.Id || player.CloudPlaybackGeneration != offer.Generation || !await live.SendAsync(state, from, false, ct))
                    {
                        player.ResumeCloudCounting(current.Id);
                        session.Offered = null;
                    }
                }
                catch (Exception e) when (e is CloudException or OperationCanceledException or HttpRequestException)
                {
                    player.ResumeCloudCounting(current.Id);
                    session.Offered = null;
                }
                break;

            case "handoff_play":
                if (session.Requested is { } ask && ask.Device == from && ask.Nonce == nonce && ask.Until > now
                    && CloudInbox.Text(message, "target_device_id") == me
                    && CloudInbox.Number(message, "started_ms") is > 0 and <= 253402300799999L and var started)
                {
                    ask.Play = new(DateTimeOffset.FromUnixTimeMilliseconds(started),
                        Math.Clamp(CloudInbox.Number(message, "heard_ms") ?? 0, 0, int.MaxValue),
                        message["scrobbled"]?.GetValue<bool>() == true);
                }
                break;

            case "handoff_state":
                if (session.Requested is not { } request || request.Device != from || request.Nonce != nonce || request.Until <= now
                    || CloudInbox.Text(message, "target_device_id") != me) return;
                await LoadHandoff(session, request, message, ct);
                break;

            case "handoff_done":
                if (session.Offered is { } offeredPlay && offeredPlay.Nonce == nonce && offeredPlay.Device == from
                    && offeredPlay.Until >= now && CloudInbox.Text(message, "source_device_id") == me)
                {
                    if (player.Queue.Current?.Id == offeredPlay.Occurrence && player.CloudPlaybackGeneration == offeredPlay.Generation)
                    {
                        // Moved to another device of theirs, not paused for the room.
                        player.PauseAlone();
                        Room?.StoppedHere(video: false);
                    }
                    player.ResumeCloudCounting(offeredPlay.Occurrence);
                    session.Offered = null;
                    await PublishPresence(session, immediate: true);
                }
                break;
        }
    }

    private static async Task LoadHandoff(Session session, RequestedPlay request, JsonObject message, CancellationToken ct)
    {
        var player = PlaybackService.Instance;
        if (CloudItem.Read(message["current"]) is not { Kind: "song" } item
            || !Guid.TryParseExact(CloudInbox.Text(message, "current_occurrence_id"), "N", out var current)
            || message["queue"] is not JsonArray queue)
        {
            request.Result.TrySetResult(false);
            return;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var remaining = request.Until - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return;
        timeout.CancelAfter(remaining);
        var token = timeout.Token;
        try
        {
            var byId = player.Queue.Items.Select(x => x.Song).Concat(App.Library.Liked).Concat(App.Library.Recent)
                .DistinctBy(song => song.Id).ToDictionary(song => song.Id, StringComparer.Ordinal);
            var rows = new List<(Guid Occurrence, string Id, bool HandQueued)>();
            foreach (var row in queue.OfType<JsonObject>())
            {
                var id = CloudInbox.Text(row, "youtube_id");
                if (CloudInbox.Text(row, "kind") != "song" || id is not { Length: > 0 and <= 256 }
                    || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                    || !Guid.TryParseExact(CloudInbox.Text(row, "occurrence_id"), "N", out var occurrence))
                    continue;
                rows.Add((occurrence, id, row["hand_queued"]?.GetValue<bool>() == true));
            }
            // The other device sends only ids: songs this PC hasn't seen are looked up, as Koda for
            // Android does, around the current one (30 back, 300 ahead) so the lookup stays quick.
            // A lookup that fails or runs long leaves those songs out rather than showing bare ids;
            // each 50 asked together, all at once, and what came back in time is kept.
            var at = Math.Max(0, rows.FindIndex(r => r.Occurrence == current));
            var missing = rows.Where((r, i) => i >= at - 30 && i <= at + 300 && r.Occurrence != current
                && !byId.ContainsKey(r.Id)).Select(r => r.Id).Distinct().ToArray();
            if (missing.Length > 0)
            {
                using var lookup = CancellationTokenSource.CreateLinkedTokenSource(token);
                lookup.CancelAfter(TimeSpan.FromSeconds(4));
                var chunks = missing.Chunk(50).Select(ids => EngineHost.Music.SongsAsync(ids, lookup.Token)).ToArray();
                try { await Task.WhenAll(chunks); }
                catch (Exception e) when (e is MusicException or HttpRequestException
                    || e is OperationCanceledException && !token.IsCancellationRequested) { }
                token.ThrowIfCancellationRequested();
                foreach (var chunk in chunks.Where(c => c.IsCompletedSuccessfully))
                    foreach (var song in chunk.Result) byId.TryAdd(song.Id, song);
            }
            var items = new List<QueueItem>();
            foreach (var (occurrence, id, handQueued) in rows)
            {
                var song = occurrence == current ? ToSong(item) : byId.GetValueOrDefault(id);
                if (song is not null) items.Add(new(occurrence, song, handQueued));
            }
            if (!items.Any(x => x.Id == current)) { request.Result.TrySetResult(false); return; }
            var order = (message["unshuffled_order"]?.AsArray() ?? new JsonArray())
                .Select(row => Guid.TryParseExact(row?.GetValue<string>(), "N", out var id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty);
            if (!Enum.TryParse<RepeatMode>(CloudInbox.Text(message, "repeat"), true, out var repeat)) repeat = RepeatMode.Off;
            var restored = PlayQueue.FromCloud(items, current, repeat, message["shuffle"]?.GetValue<bool>() == true, order);
            var playing = message["playing"]?.GetValue<bool>() == true;
            var when = CloudInbox.Number(message, "at_server_ms") ?? 0;
            var rate = Math.Clamp(CloudInbox.Number(message, "rate_permille") ?? 1000, 250, 3000) / 1000d;
            var serverNow = await session.Account.LiveServerTimeAsync(token);
            var elapsed = playing && when > 0 ? Math.Clamp(serverNow - when, 0, 10_000) * rate : 0;
            var position = (Math.Clamp(CloudInbox.Number(message, "position_ms") ?? 0, 0, int.MaxValue) + elapsed) / 1000d;
            var accepted = await player.AcceptCloudHandoffAsync(restored, position, playing, request.Play, token);
            if (!accepted || session.Live is not { } live)
            {
                request.Result.TrySetResult(false);
                return;
            }
            var acknowledged = await live.SendAsync(new JsonObject
            {
                ["kind"] = "handoff_done", ["nonce"] = request.Nonce, ["source_device_id"] = request.Device,
            }, request.Device, false, token);
            if (!acknowledged && player.Queue.Current?.Id == current) player.Pause();
            request.Result.TrySetResult(acknowledged);
            await PublishPresence(session, immediate: true);
        }
        catch (Exception e) when (e is CloudException or MusicException or HttpRequestException or OperationCanceledException)
        {
            if (player.Queue.Current?.Id == current) player.Pause();
            request.Result.TrySetResult(false);
        }
    }
}
