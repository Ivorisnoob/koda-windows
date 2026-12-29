using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Koda.Core.Cloud;

/// <summary>One local profile's device on one Cloud account. All protocol mutations are serialized.</summary>
/// <remarks>
/// Two locks. <c>_gate</c> keeps one account operation (a sync, a pairing, a rename) running at a time,
/// network included. <c>_state</c> guards the client state and the saved file: an operation holds it
/// except while it waits on the network (<see cref="Send"/>), so the live connection's sealing, reading
/// and clock, which need only <c>_state</c>, go on during a sync instead of timing out behind it. A wait
/// on the network is a point where an operation can already fail and leave its state to the next save,
/// so a live save there writes nothing a failed sync couldn't.
/// </remarks>
public sealed partial class CloudAccount : IAsyncDisposable
{
    public const string DefaultServer = "https://koda-cloud.onrender.com";
    private readonly ICloudNative _native;
    private readonly ICloudTransport _http;
    private readonly ISecretStore _secrets;
    private readonly string _folder;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly SemaphoreSlim _state = new(1);
    // Set inside an operation, which holds _state, so Send knows it has the lock to let go of.
    private static readonly AsyncLocal<bool> InOperation = new();
    private ulong? _account;
    private Uri? _origin;
    private string? _token;
    private long _expires;
    private string? _savedKeys;
    private bool _closed;
    private bool _canSeedName;

    public CloudAccount(string folder, ISecretStore secrets)
        : this(folder, secrets, new CloudNative(), new CloudTransport()) { }

    internal CloudAccount(string folder, ISecretStore secrets, ICloudNative native, ICloudTransport http)
    {
        _folder = folder; _secrets = secrets; _native = native; _http = http;
    }

    private string StateFile => Path.Combine(_folder, "cloud-state");
    private bool _usesReplica;
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private ulong Handle => _account ?? throw new CloudException("no_account", "Connect this profile to Koda Cloud first.");
    private Uri Server => _origin ?? throw new CloudException("no_account", "No Koda Cloud server is set.");
    private static string? Str(JsonObject j, string k) => j[k]?.GetValue<string>();
    private static string Need(JsonObject j, string k) => Str(j, k) ?? throw new CloudException("protocol", $"The Cloud client did not return {k}.");
    private static bool Flag(JsonObject j, string k) => j[k]?.GetValue<bool>() == true;
    private static string B64(byte[] bytes) => Convert.ToBase64String(bytes);
    private static byte[] Body(JsonObject j) => Convert.FromBase64String(Need(j, "body"));
    private static ulong Id(JsonObject j, string k) => j[k]?.GetValue<ulong>() ?? throw new CloudException("protocol", "The Cloud client didn't return an account handle.");

    private JsonObject Call(string method, JsonObject? args = null) => _native.Call(method, args);
    private JsonObject Account(string method, JsonObject? args = null, ulong? handle = null)
    {
        args ??= new(); args["account"] = handle ?? Handle;
        return Call(method, args);
    }
    private async Task<byte[]> Send(HttpMethod method, string path, CancellationToken ct, byte[]? body = null, string? token = null, Uri? origin = null)
    {
        var to = origin ?? Server;
        if (!InOperation.Value) return await _http.SendAsync(to, method, path, body, token, ct);
        _state.Release();
        try { return await _http.SendAsync(to, method, path, body, token, ct); }
        // Not cancellable: the operation must hold the lock again before it touches state or returns.
        finally { await _state.WaitAsync(); }
    }

    /// <summary>Lets the state go while an operation waits on something slow that isn't the network
    /// (the listener comparing pairing digits).</summary>
    private async Task<T> Outside<T>(Func<Task<T>> wait)
    {
        if (!InOperation.Value) return await wait();
        _state.Release();
        try { return await wait(); }
        finally { await _state.WaitAsync(); }
    }

    private Uri ParseOrigin(string text)
    {
        text = text.Trim();
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        var origin = new Uri(Need(Call("origin", new() { ["url"] = text }), "origin"));
        if (origin.Scheme != "https" && (origin.Scheme != "http" || !origin.IsLoopback))
            throw new CloudException("origin", "Koda Cloud needs HTTPS, except on this computer for local testing.");
        return origin;
    }

    private static string DeviceName(string input)
    {
        var name = new StringBuilder();
        var bytes = 0;
        foreach (var rune in input.Trim().EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > 64) break;
            bytes += rune.Utf8SequenceLength;
            name.Append(rune.ToString());
        }
        return name.Length == 0 ? "Windows PC" : name.ToString();
    }

    private async Task<T> Serial<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await _state.WaitAsync(ct);
            try
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                InOperation.Value = true;
                return await action();
            }
            finally { InOperation.Value = false; _state.Release(); }
        }
        finally { _gate.Release(); }
    }

    /// <summary>A short step on the client state that doesn't wait for a running operation: the live
    /// connection's. It must not touch the network.</summary>
    private async Task<T> Live<T>(Func<T> step, CancellationToken ct)
    {
        await _state.WaitAsync(ct);
        try { ObjectDisposedException.ThrowIf(_closed, this); return step(); }
        finally { _state.Release(); }
    }

    private JsonObject Info() => Account("account.info");

    public Task<JsonObject?> OpenAsync(CancellationToken ct = default) => Serial<JsonObject?>(() =>
    {
        if (_account is not null) return Task.FromResult<JsonObject?>(Info());
        var keys = _secrets.Read();
        if (keys is null) return Task.FromResult<JsonObject?>(null);
        var state = File.Exists(StateFile) ? File.ReadAllText(StateFile) : null;
        if (state is null) throw new CloudException("local_state", "The Cloud device state is missing. Recover or pair this device again.");
        var saved = state.StartsWith("{\"windows_state_version\":", StringComparison.Ordinal)
            ? JsonNode.Parse(state)?.AsObject() : null;
        _usesReplica = saved is not null;
        ReadReplica(saved);
        var handle = Id(Call("account.open", new() { ["keys"] = keys, ["state"] = saved is null ? state : Need(saved, "client_state") }), "account");
        try
        {
            var info = Account("account.info", handle: handle);
            _origin = ParseOrigin(Need(info, "origin"));
            _account = handle;
            _savedKeys = keys;
            return Task.FromResult<JsonObject?>(info);
        }
        catch { Account("account.close", handle: handle); throw; }
    }, ct);

    private void Save()
    {
        // First: the state says a pull was read, and what it brought of friends comes only once.
        if (_friendsDirty) SaveFriends();
        var files = Account("account.files");
        var keys = Need(files, "keys");
        Directory.CreateDirectory(_folder);
        // Persist the client state before any caller acknowledges a page or displays its effects.
        var temp = StateFile + ".new";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var raw = Need(files, "state");
            stream.Write(Encoding.UTF8.GetBytes(_usesReplica ? SaveReplica(raw).ToJsonString() : raw));
            stream.Flush(flushToDisk: true);
        }
        if (keys != _savedKeys)
        {
            _secrets.Write(keys);
            _savedKeys = keys;
        }
        File.Move(temp, StateFile, overwrite: true);
    }

    private void Adopt(ulong handle, Uri origin, bool canSeedName = false)
    {
        _account = handle; _origin = origin; _token = null;
        ReadReplica(null);
        _canSeedName = canSeedName;
        _usesReplica = canSeedName;
        Save();
    }

    public Task<string> CreateAsync(string server, string deviceName, CancellationToken ct = default) => Serial(async () =>
    {
        EnsureDisconnected();
        var origin = ParseOrigin(server);
        var created = Call("account.create", new()
        {
            ["origin"] = origin.GetLeftPart(UriPartial.Authority), ["name"] = DeviceName(deviceName),
            ["platform"] = "windows", ["now_ms"] = Now,
        });
        var handle = Id(created, "account");
        try { await Send(HttpMethod.Post, "/v1/accounts", ct, Body(created), origin: origin); }
        catch { Account("account.close", handle: handle); throw; }
        Adopt(handle, origin, canSeedName: true);
        return Need(created, "words");
    }, ct);

    private void EnsureDisconnected()
    {
        if (_account is not null || _secrets.Read() is not null)
            throw new CloudException("already_connected", "This profile already has a Koda Cloud account.");
    }

    private async Task<string> Session(CancellationToken ct, ulong? handle = null, Uri? origin = null)
    {
        if (handle is null && _token is not null && _expires > Now + 60_000) return _token;
        var query = Account("account.challenge", handle: handle);
        var challenge = await Send(HttpMethod.Post, "/v1/auth/challenge", ct, Body(query), origin: origin);
        var signed = Account("account.session", new() { ["challenge"] = B64(challenge) }, handle);
        var response = await Send(HttpMethod.Post, "/v1/auth/session", ct, Body(signed), origin: origin);
        var session = Call("session.read", new() { ["body"] = B64(response) });
        var token = Need(session, "token");
        if (handle is null)
        {
            _token = token;
            _expires = session["expires_ms"]?.GetValue<long>() ?? 0;
        }
        return token;
    }

    private static string After(string path, JsonObject value)
        => value["after"] is { } after ? path + "?after=" + after.GetValue<ulong>().ToString(CultureInfo.InvariantCulture) : path;

    private async Task FetchChain(string token, CancellationToken ct, ulong? handle = null, Uri? origin = null)
    {
        var before = handle is null ? ChainHead() : null;
        await ReadChain(token, ct, handle, origin);
        if (before is not null && before != ChainHead()) ChainMoved?.Invoke();
    }

    private string? ChainHead() => Info() is { } info ? $"{info["head_seq"]}:{Str(info, "keys")}" : null;

    private async Task ReadChain(string token, CancellationToken ct, ulong? handle, Uri? origin)
    {
        bool more;
        do
        {
            var cursor = Account("account.chain_after", handle: handle);
            var page = await Send(HttpMethod.Get, After("/v1/chain", cursor), ct, token: token, origin: origin);
            more = Flag(Account("account.chain_page", new() { ["body"] = B64(page) }, handle), "has_more");
        } while (more);
        if (Str(Account("account.info", handle: handle), "keys") == "current") return;
        do
        {
            var cursor = Account("account.key_updates_after", handle: handle);
            var page = await Send(HttpMethod.Get, After("/v1/key-updates", cursor), ct, token: token, origin: origin);
            more = Flag(Account("account.key_updates_page", new() { ["body"] = B64(page) }, handle), "has_more");
        } while (more);
        if (Str(Account("account.apply_key_updates", handle: handle), "keys") == "missing")
            throw new CloudException("missing_keys", "This device is waiting for the account's new keys.");
    }

    public Task<JsonObject> ReadAccountAsync(CancellationToken ct = default) => Serial(async () =>
    {
        var token = await Session(ct);
        await FetchChain(token, ct);
        await EnsureRotated(token, ct);
        Save();
        return Info();
    }, ct);

    /// <summary>The words recovery words are taken from, so each typed word can be checked as it's typed.</summary>
    public string[] RecoveryWordList() =>
        [.. (Call("recovery.word_list")["words"] as JsonArray ?? []).Select(w => w?.GetValue<string>() ?? "").Where(w => w.Length > 0)];

    public Task<JsonObject> ReadUsageAsync(CancellationToken ct = default) => Serial(async () =>
        Call("usage.read", new() { ["body"] = B64(await Send(HttpMethod.Get, "/v1/account", ct, token: await Session(ct))) }), ct);

    private async Task AppendLink(string method, JsonObject args, string token, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await FetchChain(token, ct);
            args["now_ms"] = Now;
            var body = Body(Account(method, args.DeepClone().AsObject()));
            try
            {
                try { await Send(HttpMethod.Post, "/v1/chain", ct, body, token); }
                catch (HttpRequestException) { await Send(HttpMethod.Post, "/v1/chain", ct, body, token); }
            }
            catch (CloudException e)
            {
                Account("account.chain_refused");
                if (e.Code == "chain_conflict" && attempt == 0) continue;
                throw;
            }
            Account("account.chain_written");
            Save();
            return;
        }
    }

    public Task RenameAsync(string id, string name, string platform, CancellationToken ct = default) => Serial(async () =>
    {
        await AppendLink("account.rename", new() { ["device_id"] = id, ["name"] = DeviceName(name), ["platform"] = platform }, await Session(ct), ct);
        return true;
    }, ct);

    public Task RemoveAsync(string id, CancellationToken ct = default) => Serial(async () =>
    {
        await AppendLink("account.remove_device", new() { ["device_id"] = id }, await Session(ct), ct);
        return true;
    }, ct);

    public Task<string> ReplaceRecoveryWordsAsync(CancellationToken ct = default) => Serial(async () =>
    {
        var token = await Session(ct);
        await FetchChain(token, ct);
        var replace = Account("account.replace_recovery");
        await Send(HttpMethod.Put, "/v1/recovery/bundle", ct, Body(replace), token);
        Account("account.recovery_replaced");
        Save();
        return Need(replace, "words");
    }, ct);

    private string RotationFile => Path.Combine(_folder, "cloud-needs-rotation");

    public Task RecoverAsync(string server, string words, string deviceName, CancellationToken ct = default) => Serial(async () =>
    {
        EnsureDisconnected();
        var origin = ParseOrigin(server);
        var recovery = Id(Call("recovery.start", new() { ["origin"] = origin.GetLeftPart(UriPartial.Authority), ["words"] = words }), "recovery");
        JsonObject Args() => new() { ["recovery"] = recovery };
        var done = false;
        try
        {
            var challenge = await Send(HttpMethod.Post, "/v1/recovery/challenge", ct, Body(Call("recovery.challenge", Args())), origin: origin);
            var request = Args(); request["challenge"] = B64(challenge);
            var bundle = await Send(HttpMethod.Post, "/v1/recovery/bundle", ct, Body(Call("recovery.bundle", request)), origin: origin);
            request = Args(); request["body"] = B64(bundle);
            var token = Need(Call("recovery.take_bundle", request), "token");
            bool more;
            do
            {
                var page = await Send(HttpMethod.Get, After("/v1/recovery/chain", Call("recovery.chain_after", Args())), ct, token: token, origin: origin);
                request = Args(); request["body"] = B64(page);
                more = Flag(Call("recovery.chain_page", request), "has_more");
            } while (more);
            request = Args(); request["name"] = DeviceName(deviceName); request["platform"] = "windows"; request["now_ms"] = Now;
            var body = Body(Call("recovery.add_device", request));
            Directory.CreateDirectory(_folder);
            File.WriteAllText(RotationFile, "");
            await Send(HttpMethod.Post, "/v1/recovery/device", ct, body, token, origin);
            var handle = Id(Call("recovery.done", Args()), "account");
            done = true;
            Adopt(handle, origin);
            // The device is installed even if networking fails while rotating. The persisted
            // marker lets a later authenticated refresh complete the rotation.
            try { await EnsureRotated(await Session(ct), ct); }
            catch (Exception e) when (e is CloudException or HttpRequestException or OperationCanceledException) { }
            return true;
        }
        finally
        {
            if (!done) Call("recovery.close", Args());
        }
    }, ct);

    private async Task EnsureRotated(string token, CancellationToken ct)
    {
        if (!File.Exists(RotationFile)) return;
        await AppendLink("account.rotate_epoch", new(), token, ct);
        File.Delete(RotationFile);
    }

    public Task DeleteCloudAccountAsync(CancellationToken ct = default) => Serial(async () =>
    {
        var token = await Session(ct);
        var challenge = await Send(HttpMethod.Post, "/v1/account/delete-challenge", ct, token: token);
        var request = Account("account.delete", new() { ["challenge"] = B64(challenge) });
        await Send(HttpMethod.Delete, "/v1/account", ct, Body(request), token);
        DisconnectLocal();
        return true;
    }, ct);

    public Task DisconnectAsync(CancellationToken ct = default) => Serial(() =>
    {
        DisconnectLocal(); return Task.FromResult(true);
    }, ct);

    private void DisconnectLocal()
    {
        _secrets.Write(null);
        CloseFriends(forget: true);
        CloseHandle();
        _savedKeys = null;
        _usesReplica = false;
        ReadReplica(null);
        File.Delete(StateFile);
        File.Delete(StateFile + ".new");
        File.Delete(RotationFile);
    }

    private void CloseHandle()
    {
        CloseFriends(forget: false);
        ClosePlaylists();
        if (_account is not null) Account("account.close");
        _account = null; _origin = null; _token = null;
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        await _state.WaitAsync();
        try { if (!_closed) { CloseHandle(); _closed = true; } }
        finally { _state.Release(); _gate.Release(); }
    }
}
