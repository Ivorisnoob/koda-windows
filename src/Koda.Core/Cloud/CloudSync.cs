using System.Text.Json;
using System.Text.Json.Nodes;

namespace Koda.Core.Cloud;

public sealed partial class CloudAccount
{
    // Only collections with a complete projection can be acknowledged.
    private static readonly string[] ProjectedCollections = ["likes", "playlists", "history", "profile", "keep_offline", "inbox", "own_playlists"];
    private ulong? _cloudPlaylists;
    private string? _playlistState;

    private void ClosePlaylists()
    {
        if (_cloudPlaylists is { } lists) Call("playlists.close", new() { ["playlists"] = lists });
        _cloudPlaylists = null;
    }

    private JsonObject Playlists(string method, JsonObject? args = null)
    {
        _cloudPlaylists ??= Id(Call("playlists.open", new() { ["state"] = _playlistState }), "playlists");
        args ??= new();
        args["playlists"] = _cloudPlaylists.Value;
        return Call(method, args);
    }

    internal Task EditSharedPlaylistAsync(Guid id, JsonObject? draft, CancellationToken ct = default) => Serial(async () =>
    {
        await ReadCollections(ct);
        if (!_serverCollections.Contains("own_playlists"))
            throw new CloudException("unsupported_collection", "This server doesn't support mergeable playlists.");
        _usesReplica = true;
        Playlists("playlists.edit", new()
        {
            ["account"] = Handle, ["now_ms"] = Now, ["id"] = id.ToString().ToUpperInvariant(), ["playlist"] = draft?.DeepClone(),
        });
        Save();
        return true;
    }, ct);

    internal Task<JsonArray> ReadSharedPlaylistsAsync(CancellationToken ct = default) => Serial(() =>
        Task.FromResult(Playlists("playlists.list")["playlists"]?.DeepClone().AsArray() ?? new JsonArray()), ct);
    private CloudCollections _replica = new();
    private readonly HashSet<string> _restored = new(StringComparer.Ordinal);
    private HashSet<string> _serverCollections = new(StringComparer.Ordinal);
    private long _statusAt;

    private void ReadReplica(JsonObject? saved)
    {
        ClosePlaylists();
        _playlistState = Str(saved ?? new JsonObject(), "playlist_state");
        _replica = new();
        _restored.Clear();
        _serverCollections.Clear();
        _statusAt = 0;
        foreach (var collection in ProjectedCollections)
        {
            if (saved?["collections"]?[collection] is JsonObject body) _replica.ApplySnapshot(collection, body);
        }
        if (saved?["restored"] is JsonArray restored)
            foreach (var name in restored) if (name is not null) _restored.Add(name.GetValue<string>());
    }

    private JsonObject SaveReplica(string protocol)
    {
        var collectionStates = new JsonObject();
        foreach (var name in ProjectedCollections) collectionStates[name] = _replica.Snapshot(name);
        return new()
        {
            ["windows_state_version"] = 1, ["client_state"] = protocol, ["collections"] = collectionStates,
            ["playlist_state"] = _cloudPlaylists is null ? _playlistState : Need(Playlists("playlists.save"), "state"),
            ["restored"] = new JsonArray(_restored.OrderBy(n => n, StringComparer.Ordinal).Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()),
        };
    }

    private async Task ReadCollections(CancellationToken ct)
    {
        if (Now - _statusAt < 15 * 60 * 1000) return;
        var response = await Send(HttpMethod.Get, "/v1/status", ct);
        var values = JsonNode.Parse(response)?["collections"]?.AsArray()
            ?? throw new CloudException("status", "The server did not advertise its sync collections.");
        _serverCollections = values.Where(x => x is not null).Select(x => x!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        _statusAt = Now;
    }

    private void ApplyOperations(JsonObject result)
    {
        if (result["changes"] is not JsonArray changes) return;
        if (_serverCollections.Contains("own_playlists"))
        {
            var playlistChanges = new JsonArray();
            foreach (var change in changes.OfType<JsonObject>())
                if (Str(change, "collection") is "playlists" or "own_playlists") playlistChanges.Add(change.DeepClone());
            if (playlistChanges.Count > 0) Playlists("playlists.apply", new() { ["changes"] = playlistChanges });
        }
        foreach (var operation in changes.OfType<JsonObject>()) _replica.Apply(operation);
    }

    // A local change is queued in the native client and saved together with its projected value.
    // The caller must bind writes to the correct active profile, not to an interchangeable Library.
    internal Task StageChangeAsync(string collection, string key, JsonNode? value, CancellationToken ct = default) => Serial(async () =>
    {
        await ReadCollections(ct);
        _usesReplica = true;
        if (collection == "own_playlists" || !ProjectedCollections.Contains(collection) || !_serverCollections.Contains(collection))
            throw new CloudException("unsupported_collection", "This server doesn't support that Windows Cloud collection.");
        var change = new JsonObject { ["k"] = key, ["v"] = value?.DeepClone() };
        // Validate before the native client records an outgoing mutation.
        var probe = new CloudCollections();
        if (!probe.Apply(collection, change, new CloudCollections.Clock(0, 0, new string('0', 32))))
            throw new CloudException("invalid_change", "The change doesn't belong to this Cloud collection.");
        var packet = Account("account.write", new()
        {
            ["collection"] = collection, ["change"] = B64(JsonSerializer.SerializeToUtf8Bytes(change)), ["now_ms"] = Now,
        });
        if (CloudCollections.Clock.Read(packet["hlc_ms"], packet["hlc_count"], packet["device_id"]) is not { } clock)
            throw new CloudException("protocol", "Writing a Cloud change didn't return its version.");
        _replica.Apply(collection, change, clock);
        Save();
        return true;
    }, ct);

    /// <summary>
    /// Pull and project the supported collections. Kept separate from the local-library
    /// adapter so a draft cannot change the listener's library before interoperability QA.
    /// </summary>
    internal Task SynchronizeReplicaAsync(CancellationToken ct = default) => Serial(async () =>
    {
        try
        {
            _usesReplica = true;
            var token = await Session(ct);
            await FetchChain(token, ct);
            await EnsureRotated(token, ct);
            Save();
            await ReadCollections(ct);
            if (_serverCollections.Except(ProjectedCollections).Any())
                throw new CloudException("parity_required", "Windows does not yet support all collections on this server.");
            foreach (var name in ProjectedCollections.Where(_serverCollections.Contains))
                if (!_restored.Contains(name)) await Restore(name, token, ct);
            await PushPending(token, ct);
            await PullPages(token, ct);
            if (_serverCollections.Contains("own_playlists"))
            {
                Playlists("playlists.convert", new() { ["account"] = Handle, ["now_ms"] = Now });
                Save();
                await PushPending(token, ct);
            }
            var ack = Account("account.ack");
            if (Str(ack, "body") is not null)
            {
                await Send(HttpMethod.Post, "/v1/sync/ack", ct, Body(ack), token);
                Account("account.acked");
                Save();
            }
            await PublishSnapshots(token, ct);
            return true;
        }
        catch (CloudException e) when (e.Code == "session_expired") { _token = null; throw; }
    }, ct);

    private async Task Restore(string collection, string token, CancellationToken ct)
    {
        var list = await Send(HttpMethod.Get, "/v1/sync/snapshots?collection=" + Uri.EscapeDataString(collection), ct, token: token);
        var chosen = Account("account.snapshot_pick", new() { ["collection"] = collection, ["body"] = B64(list) });
        if (Str(chosen, "snapshot_id") is { } id)
        {
            var parts = chosen["parts"]?.GetValue<int>() ?? 0;
            if (parts is < 1 or > 4096) throw new CloudException("snapshot_parts", "The Cloud snapshot part count is invalid.");
            for (var index = 1; index <= parts; index++)
            {
                var part = await Send(HttpMethod.Get, SnapshotPath(id, index), ct, token: token);
                Account("account.snapshot_take_part", new() { ["n"] = index, ["body"] = B64(part) });
            }
            var restored = Account("account.snapshot_restore");
            if (Str(restored, "collection") != collection || JsonNode.Parse(Body(restored)) is not JsonObject snapshot)
                throw new CloudException("snapshot_content", "The Cloud snapshot could not be read.");
            if (_serverCollections.Contains("own_playlists") && collection is ("playlists" or "own_playlists"))
                Playlists("playlists.apply_snapshot", new() { ["collection"] = collection, ["body"] = restored["body"]!.DeepClone() });
            if (collection != "own_playlists") _replica.ApplySnapshot(collection, snapshot);
        }
        _restored.Add(collection);
        Save();
    }

    private static string SnapshotPath(string id, int index) => $"/v1/sync/snapshots/{Uri.EscapeDataString(id)}/parts/{index}";

    private async Task PushPending(string token, CancellationToken ct)
    {
        var staleRetries = 0;
        while (true)
        {
            var pending = Account("account.push");
            if (Str(pending, "body") is null) return;
            try { await Send(HttpMethod.Post, "/v1/sync/push", ct, Body(pending), token); }
            catch (CloudException e) when (e.Code == "stale_epoch" && staleRetries++ < 3)
            {
                await FetchChain(token, ct);
                Account("account.push_stale");
                Save();
                continue;
            }
            Account("account.pushed", new() { ["count"] = pending["count"]!.DeepClone() });
            Save();
        }
    }

    private async Task PullPages(string token, CancellationToken ct)
    {
        bool more;
        do
        {
            var cursor = Str(Account("account.cursor"), "cursor");
            var path = "/v1/sync/pull" + (string.IsNullOrEmpty(cursor) ? "" : "?cursor=" + Uri.EscapeDataString(cursor));
            var bytes = await Send(HttpMethod.Get, path, ct, token: token);
            var pulled = Account("account.pull", new() { ["body"] = B64(bytes), ["now_ms"] = Now });
            ApplyOperations(pulled);
            // Stage the replica and cursor together before requesting additional pages.
            Save();
            if (Flag(pulled, "need_chain"))
            {
                await FetchChain(token, ct);
                ApplyOperations(Account("account.retry", new() { ["now_ms"] = Now }));
                Save();
            }
            more = Flag(pulled, "has_more");
        } while (more);
    }

    private async Task PublishSnapshots(string token, CancellationToken ct)
    {
        var names = Account("account.snapshot_due", new() { ["now_ms"] = Now })["collections"]?.AsArray() ?? new JsonArray();
        foreach (var node in names)
        {
            var name = node?.GetValue<string>();
            if (name is null || !ProjectedCollections.Contains(name) || !_restored.Contains(name)) continue;
            var snapshot = name == "own_playlists"
                ? Need(Playlists("playlists.snapshot", new() { ["collection"] = name }), "body")
                : B64(JsonSerializer.SerializeToUtf8Bytes(_replica.Snapshot(name)));
            if (JsonNode.Parse(Convert.FromBase64String(snapshot))?["items"] is not JsonArray { Count: > 0 }) continue;
            var request = Account("account.snapshot", new()
            {
                ["collection"] = name, ["body"] = snapshot, ["now_ms"] = Now,
            });
            var made = await Send(HttpMethod.Post, "/v1/sync/snapshots", ct, Body(request), token);
            var id = Need(Call("snapshot.created", new() { ["body"] = B64(made) }), "snapshot_id");
            var parts = request["parts"]?.GetValue<int>() ?? 0;
            if (parts is < 1 or > 4096) throw new CloudException("snapshot_parts", "The Cloud snapshot part count is invalid.");
            for (var index = 1; index <= parts; index++)
            {
                var part = Account("account.snapshot_part", new() { ["n"] = index });
                await Send(HttpMethod.Put, SnapshotPath(id, index), ct, Body(part), token);
            }
            Account("account.snapshot_uploaded");
            Save();
        }
    }
}
