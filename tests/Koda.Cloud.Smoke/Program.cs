using System.Text.Json.Nodes;
using Koda.Core;
using Koda.Core.Cloud;

// Deliberately refuses production/remote addresses: this scenario creates, rotates and deletes
// a disposable account. Start a matching Cloud server with a fresh data directory.
if (args.Length != 1 || !Uri.TryCreate(args[0], UriKind.Absolute, out var uri) || !uri.IsLoopback)
    throw new ArgumentException("Use a disposable Cloud server on this machine.");

var scratch = Directory.CreateTempSubdirectory("koda-cloud-smoke").FullName;
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8));
var token = deadline.Token;
var first = new MemorySecrets();
var second = new MemorySecrets();
var third = new MemorySecrets();
var root = uri.GetLeftPart(UriPartial.Authority);
try
{
    await using var source = new CloudAccount(Path.Combine(scratch, "first"), first);
    await using var receiver = new CloudAccount(Path.Combine(scratch, "second"), second);
    await using var recovered = new CloudAccount(Path.Combine(scratch, "third"), third);

    var words = await source.CreateAsync(root, "First device", token);
    Require(words.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length == 24, "account creation returned recovery words");
    var code = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var firstDigits = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var secondDigits = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

    async Task<bool> Confirm(string digits, TaskCompletionSource<string> here, TaskCompletionSource<string> there, CancellationToken ct)
    {
        here.TrySetResult(digits);
        return digits.Length == 6 && digits == await there.Task.WaitAsync(ct);
    }

    var adding = source.AddDeviceAsync((txt, _) => code.TrySetResult(txt), (digits, ct) => Confirm(digits, firstDigits, secondDigits, ct), token);
    var started = await Task.WhenAny(adding, code.Task);
    if (started == adding) await adding;
    await Task.WhenAll(adding, receiver.JoinAsync(root, await code.Task.WaitAsync(token),
        (digits, ct) => Confirm(digits, secondDigits, firstDigits, ct), token));
    var sourceInfo = await source.ReadAccountAsync(token);
    var receiverInfo = await receiver.ReadAccountAsync(token);
    Require(Text(sourceInfo, "account_id") == Text(receiverInfo, "account_id"), "code pairing joined the same account");
    Require(Text(sourceInfo, "device_id") != Text(receiverInfo, "device_id"), "each device has its own identity");

    var ownLibrary = new Library(Path.Combine(scratch, "first"));
    var otherLibrary = new Library(Path.Combine(scratch, "second"));
    var item = new Song("smokeSong", "Smoke fixture", "Smoke artist", [], null, null, null, false, null);
    ownLibrary.ToggleLike(item);
    ownLibrary.RecordPlay(item, DateTimeOffset.UtcNow);
    await source.SyncLibraryPreviewAsync(ownLibrary, token);
    await receiver.SyncLibraryPreviewAsync(otherLibrary, token);
    Require(otherLibrary.IsLiked(item), "encrypted likes push and pull into the other local library");
    Require(otherLibrary.History.Any(p => p.Song.Id == item.Id), "encrypted play history reaches the other local library");
    ownLibrary.ToggleLike(item);
    ownLibrary.RemoveFromHistory(ownLibrary.History.Single().Id);
    await source.SyncLibraryPreviewAsync(ownLibrary, token);
    await receiver.SyncLibraryPreviewAsync(otherLibrary, token);
    Require(!otherLibrary.IsLiked(item) && otherLibrary.History.Length == 0,
        "unliking and deleting a play propagate as tombstones");

    var playlist = Guid.NewGuid();
    await source.EditSharedPlaylistAsync(playlist, new JsonObject
    {
        ["name"] = "Smoke playlist", ["summary"] = null, ["songs"] = new JsonArray(), ["offline"] = true,
        ["created_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
    }, token);
    await source.SynchronizeReplicaAsync(token);
    await receiver.SynchronizeReplicaAsync(token);
    Require((await receiver.ReadSharedPlaylistsAsync(token)).Any(row => row?["name"]?.GetValue<string>() == "Smoke playlist"),
        "mergeable playlist crosses devices");

    var firstName = "First listener";
    var secondName = "Joining device's local label";
    await source.SyncProfilePreviewAsync(ownLibrary, () => firstName, (expected, remote) =>
    {
        if (firstName != expected) return false;
        firstName = remote;
        return true;
    }, token);
    await receiver.SyncProfilePreviewAsync(otherLibrary, () => secondName, (expected, remote) =>
    {
        if (secondName != expected) return false;
        secondName = remote;
        return true;
    }, token);
    Require(secondName == firstName && firstName == "First listener", "joining device inherits the Cloud profile name");

    var otherSong = item with { Id = "smokeTwo", Title = "Second track" };
    var fromWindows = ownLibrary.CreatePlaylist("Original name", [item, otherSong]);
    await source.SyncLibraryPreviewAsync(ownLibrary, token);
    await receiver.SyncLibraryPreviewAsync(otherLibrary, token);
    Require(otherLibrary.UserPlaylist(fromWindows.Id)?.Songs.Length == 2, "Windows library playlist reaches another library");
    ownLibrary.RenamePlaylist(fromWindows.Id, "Name from device one");
    otherLibrary.MoveSongs([0], 2, fromWindows.Id);
    await source.SyncLibraryPreviewAsync(ownLibrary, token);
    await receiver.SyncLibraryPreviewAsync(otherLibrary, token);
    await source.SyncLibraryPreviewAsync(ownLibrary, token);
    var merged = ownLibrary.UserPlaylist(fromWindows.Id);
    Require(merged?.Name == "Name from device one" && merged.Songs[0].Id == otherSong.Id,
        "concurrent rename and reorder both survive through the shared CRDT");

    ownLibrary.ToggleSave(new AlbumSummary("offlineAlbum", "Offline fixture", "", [], null, null, null));
    await source.SyncLibraryPreviewAsync(ownLibrary, token);
    await source.SetOfflineMarkAsync("album:offlineAlbum", true, token);
    await source.SetOfflineMarkAsync("own:" + fromWindows.Id.ToString().ToUpperInvariant(), true, token);
    await source.SyncLibraryPreviewAsync(ownLibrary, token);
    await receiver.SyncLibraryPreviewAsync(otherLibrary, token);
    var marks = await receiver.ReadOfflineMarksAsync(token);
    Require(marks.Contains("album:offlineAlbum") && marks.Contains("own:" + fromWindows.Id.ToString().ToUpperInvariant()),
        "saved-album and own-playlist offline marks cross devices");
    otherLibrary.ToggleSave(otherLibrary.Albums.Single(x => x.Id == "offlineAlbum"));
    await receiver.SyncLibraryPreviewAsync(otherLibrary, token);
    await source.SyncLibraryPreviewAsync(ownLibrary, token);
    Require(!(await source.ReadOfflineMarksAsync(token)).Contains("album:offlineAlbum"),
        "unsaving an album removes its offline mark on the other device");

    await source.QueueDeliveryAsync(Text(receiverInfo, "device_id"), "open_item",
        new CloudItem("song", item.Id, item.Title, item.ArtistLine, null, null), token);
    await source.SyncLibraryPreviewAsync(ownLibrary, token);
    await receiver.SyncLibraryPreviewAsync(otherLibrary, token);
    Require((await receiver.TakeInboxAsync(token)).Single().Item.Id == item.Id, "offline send is delivered to its target");
    Require((await receiver.TakeInboxAsync(token)).Count == 0, "offline sends are consumed at most once");
    await receiver.SyncLibraryPreviewAsync(otherLibrary, token);

    var incoming = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
    var liveOne = new CloudLive(source, (_, _) => Task.CompletedTask);
    var liveTwo = new CloudLive(receiver, (frame, _) =>
    {
        if (frame["message"] is JsonObject message) incoming.TrySetResult(message);
        return Task.CompletedTask;
    });
    using (var liveCancellation = CancellationTokenSource.CreateLinkedTokenSource(token))
    {
        var a = liveOne.RunAsync(liveCancellation.Token);
        var b = liveTwo.RunAsync(liveCancellation.Token);
        try
        {
            while (!liveOne.IsConnected || !liveTwo.IsConnected) await Task.Delay(50, token);
            var sent = await liveOne.SendAsync(new JsonObject
            {
                ["kind"] = "command",
                ["target_device_id"] = Text(receiverInfo, "device_id"),
                ["action"] = "seek",
                ["position_ms"] = 25_000L,
            }, Text(receiverInfo, "device_id"), true, token);
            Require(sent, "authenticated Cloud WebSocket accepts a sealed frame");
            var decoded = await incoming.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Require(Text(decoded, "action") == "seek" && decoded["position_ms"]?.GetValue<long>() == 25_000,
                "the other device verifies and decodes the live command");
        }
        finally
        {
            await liveCancellation.CancelAsync();
            await Task.WhenAll(a, b);
        }
    }

    await recovered.RecoverAsync(root, words, "Recovered device", token);
    var recoveredInfo = await recovered.ReadAccountAsync(token);
    Require(Text(recoveredInfo, "account_id") == Text(sourceInfo, "account_id"), "recovery and key rotation work");
    var updatedWords = await recovered.ReplaceRecoveryWordsAsync(token);
    Require(updatedWords != words, "recovery words can be replaced");
    var remove = Text(receiverInfo, "device_id");
    await source.RemoveAsync(remove, token);
    var active = (await source.ReadAccountAsync(token))["devices"]!.AsArray();
    Require(active.Any(row => row?["device_id"]?.GetValue<string>() == remove &&
        row?["active"]?.GetValue<bool>() == false), "device can be removed");
    await source.DeleteCloudAccountAsync(token);
    Require(first.Read() is null, "account deletion clears local credentials");

    FriendsScenario.Run(root, scratch, token);
}
finally { Directory.Delete(scratch, recursive: true); }

static string Text(JsonObject value, string key) => value[key]?.GetValue<string>() ?? throw new InvalidOperationException($"Missing {key}.");
static void Require(bool condition, string check)
{
    if (!condition) throw new InvalidOperationException(check);
    Console.WriteLine($"PASS: {check}");
}

sealed class MemorySecrets : ISecretStore
{
    private string? _secret;
    public string? Read() => _secret;
    public void Write(string? value) => _secret = value;
}
