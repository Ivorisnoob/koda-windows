using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Koda.Core.Cloud;

public sealed partial class CloudAccount
{
    /// <param name="fresh">Sign in again first: the server refused the session this device holds.</param>
    internal Task<(Uri uri, byte[] hello)> LiveHelloAsync(bool fresh, CancellationToken ct) => Serial(async () =>
    {
        if (fresh) _token = null;
        var origin = Server;
        var token = await Session(ct);
        var uri = new UriBuilder(origin) { Scheme = origin.Scheme == "https" ? "wss" : "ws", Path = "/v1/live" }.Uri;
        return (uri, Convert.FromBase64String(Need(Call("live.hello", new() { ["token"] = token }), "frame")));
    }, ct);

    internal Task<byte[]> FreshLiveHelloAsync(CancellationToken ct) => Serial(async () =>
    {
        _token = null;
        return Convert.FromBase64String(Need(Call("live.hello", new() { ["token"] = await Session(ct) }), "frame"));
    }, ct);

    // The heartbeat, presence, commands and their answers don't wait for a sync's network calls,
    // which can take longer than a command's ten seconds (see Live).
    internal Task<byte[]> LiveClockAsync(CancellationToken ct) => Live(() =>
        Convert.FromBase64String(Need(Call("live.clock", new() { ["now_ms"] = Now }), "frame")), ct);

    internal Task<long> LiveServerTimeAsync(CancellationToken ct) => Live(() =>
        Account("live.server_now", new() { ["now_ms"] = Now })["server_ms"]!.GetValue<long>(), ct);

    internal Task<byte[]> SealLiveAsync(JsonObject message, string? to, CancellationToken ct) => Live(() =>
    {
        var args = new JsonObject { ["message"] = message.DeepClone(), ["now_ms"] = Now };
        if (to is not null) args["to"] = new JsonArray(JsonValue.Create(to));
        var packed = Account("live.send", args);
        Save(); // Persist the counter before publishing the frame.
        return Convert.FromBase64String(Need(packed, "frame"));
    }, ct);

    internal Task<JsonObject> DecodeLiveAsync(byte[] bytes, CancellationToken ct) => Live(() =>
    {
        var frame = Account("live.read", new() { ["now_ms"] = Now, ["frame"] = B64(bytes) });
        if (Str(frame, "type") == "self" && frame["message"] is not null) Save(); // Persist replay protection before dispatch.
        return frame;
    }, ct);
}

/// <summary>Account-bound authenticated binary WebSocket with session renewal and reconnect.</summary>
internal sealed class CloudLive(CloudAccount account, Func<JsonObject, CancellationToken, Task> receive)
{
    private static readonly HttpMessageInvoker Network = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false,
    });
    private readonly SemaphoreSlim _send = new(1);
    private ClientWebSocket? _socket;
    private bool _connected;
    private int _running;
    private long _blockedUntil;
    private Channel<byte[]>? _passing;

    internal bool IsConnected => Volatile.Read(ref _connected);

    /// <summary>
    /// Keep a requested command while reconnecting, for at most 10 s. Never retransmit a frame
    /// if SendAsync may already have passed it to the socket; confirmation is up to the caller.
    /// </summary>
    internal async Task<bool> SendAsync(JsonObject action, string? target, bool waitForReconnect, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        var token = budget.Token;
        try
        {
            while (true)
            {
                var socket = Volatile.Read(ref _socket);
                if (IsConnected && socket?.State == WebSocketState.Open && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= Interlocked.Read(ref _blockedUntil))
                {
                    await _send.WaitAsync(token);
                    try
                    {
                        if (Volatile.Read(ref _socket) != socket || socket.State != WebSocketState.Open)
                        {
                            if (!waitForReconnect) return false;
                            continue;
                        }
                        // Seal in wire order. A retry after an ambiguous send would run a command twice.
                        var frame = await account.SealLiveAsync(action, target, token);
                        await socket.SendAsync(frame.AsMemory(), WebSocketMessageType.Binary, true, token);
                        return true;
                    }
                    finally { _send.Release(); }
                }
                if (!waitForReconnect) return false;
                await Task.Delay(100, token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        catch (WebSocketException) { return false; }
        catch (ObjectDisposedException) { return false; }
    }

    /// <summary>
    /// Sends frames that friends' client made, in the order they are given. Dropped while the
    /// connection is down: what matters of them the client says again.
    /// </summary>
    internal void Pass(IEnumerable<byte[]> frames)
    {
        if (!IsConnected || Volatile.Read(ref _passing) is not { } passing) return;
        foreach (var frame in frames) passing.Writer.TryWrite(frame);
    }

    private async Task PassOn(ClientWebSocket socket, Channel<byte[]> passing, CancellationToken ct)
    {
        try
        {
            await foreach (var frame in passing.Reader.ReadAllAsync(ct))
            {
                var wait = Interlocked.Read(ref _blockedUntil) - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait), ct);
                await SendFrame(socket, frame, ct);
            }
        }
        // The connection's own reading ends it and opens the next.
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException) { }
    }

    internal async Task RunAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0) throw new InvalidOperationException("A live loop is already running.");
        try
        {
            var backoff = 1.0;
            // The server can end a session before this device thinks it expires (a restart, a
            // clock that's off): the next hello then signs in again rather than reusing the token.
            var fresh = false;
            while (!ct.IsCancellationRequested)
            {
                var since = DateTimeOffset.UtcNow;
                using var socket = new ClientWebSocket();
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
                socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(15);
                TimeSpan retry = TimeSpan.Zero;
                try
                {
                    var (uri, hello) = await account.LiveHelloAsync(fresh, ct);
                    fresh = false;
                    using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        connect.CancelAfter(TimeSpan.FromSeconds(12));
                        await socket.ConnectAsync(uri, Network, connect.Token);
                        await SendFrame(socket, hello, connect.Token);
                    }
                    Volatile.Write(ref _socket, socket);
                    using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var heartbeat = Task.CompletedTask;
                    var passing = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
                    try
                    {
                        using var welcome = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
                        welcome.CancelAfter(TimeSpan.FromSeconds(12));
                        var first = await ReadFrame(socket, welcome.Token);
                        if (first is null) throw new WebSocketException("Cloud disconnected before sign-in.");
                        var frame = await account.DecodeLiveAsync(first, welcome.Token);
                        if (frame["type"]?.GetValue<string>() != "welcome")
                        {
                            if (StopReason(frame)) return;
                            // Anything but a pause for load is the session being refused.
                            fresh = !DelayLimit(frame);
                            throw new WebSocketException("Cloud did not accept the live session.");
                        }
                        Volatile.Write(ref _passing, passing);
                        Volatile.Write(ref _connected, true);
                        heartbeat = Task.WhenAll(Maintain(socket, frame, connection.Token), PassOn(socket, passing, connection.Token));
                        await Deliver(frame, connection.Token);
                        while (!connection.IsCancellationRequested)
                        {
                            var body = await ReadFrame(socket, connection.Token);
                            if (body is null) break;
                            frame = await account.DecodeLiveAsync(body, connection.Token);
                            if (StopReason(frame)) return;
                            if (frame["type"]?.GetValue<string>() == "bye")
                            {
                                fresh = frame["reason"]?.GetValue<string>() == "session_expired";
                                break;
                            }
                            DelayLimit(frame);
                            await Deliver(frame, connection.Token);
                        }
                    }
                    finally
                    {
                        Volatile.Write(ref _connected, false);
                        Volatile.Write(ref _socket, null);
                        Volatile.Write(ref _passing, null);
                        await connection.CancelAsync();
                        try { await heartbeat; } catch (OperationCanceledException) { }
                    }
                }
                catch (CloudException e) when (e.Code is "device_removed" or "no_account") { return; }
                catch (Exception e) when (e is CloudException or WebSocketException or HttpRequestException
                    or OperationCanceledException or ObjectDisposedException) { if (ct.IsCancellationRequested) return; }
                var elapsed = DateTimeOffset.UtcNow - since;
                if (elapsed >= TimeSpan.FromMinutes(1)) backoff = 1;
                var blocked = Math.Max(0L, Interlocked.Read(ref _blockedUntil) - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                retry = TimeSpan.FromMilliseconds(Math.Max(blocked, backoff * (750 + Random.Shared.Next(501))));
                backoff = Math.Min(60, 2 * backoff);
                await Task.Delay(retry, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { Volatile.Write(ref _running, 0); }
    }

    /// <summary>Why the server ended the live connection for good, if it did: <c>superseded</c> (this
    /// device connected again elsewhere) or <c>device_removed</c> (it was taken off the account).</summary>
    public string? StoppedBy { get; private set; }

    private bool StopReason(JsonObject frame)
    {
        if (frame["type"]?.GetValue<string>() != "bye"
            || frame["reason"]?.GetValue<string>() is not ({ } reason and ("superseded" or "device_removed"))) return false;
        StoppedBy = reason;
        return true;
    }

    /// <summary>Holds sends back for as long as an error frame asks; true when it asked for a wait.</summary>
    private bool DelayLimit(JsonObject frame)
    {
        if (frame["type"]?.GetValue<string>() != "error") return false;
        var duration = Math.Clamp(frame["retry_after_ms"]?.GetValue<long>() ?? 0, 0, 3_600_000);
        Interlocked.Exchange(ref _blockedUntil, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + duration);
        return duration > 0;
    }

    // One frame the app couldn't handle (a song that wouldn't play, a page that failed) must not
    // end the connection, which never comes back by itself.
    private async Task Deliver(JsonObject frame, CancellationToken ct)
    {
        try { await receive(frame, ct); }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            System.Diagnostics.Debug.WriteLine($"Koda Cloud: a live frame wasn't handled: {e}");
        }
    }

    private async Task Maintain(ClientWebSocket socket, JsonObject welcome, CancellationToken ct)
    {
        var renew = (welcome["session_expires_ms"]?.GetValue<long>() ?? 0) - 45_000;
        // A few readings of the server's clock at once: the client keeps the best of them, and a
        // room is only as level as its members' clocks.
        var readings = 4;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(readings-- > 0 ? TimeSpan.FromMilliseconds(400) : TimeSpan.FromSeconds(20), ct);
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (now < Interlocked.Read(ref _blockedUntil)) continue;
                byte[] frame;
                if (now >= renew)
                {
                    frame = await account.FreshLiveHelloAsync(ct);
                    renew = now + 55 * 60_000;
                }
                else frame = await account.LiveClockAsync(ct);
                await SendFrame(socket, frame, ct);
            }
        }
        catch (Exception e) when (e is CloudException or WebSocketException or HttpRequestException or ObjectDisposedException)
        {
            socket.Abort();
        }
    }

    private async Task SendFrame(ClientWebSocket socket, byte[] frame, CancellationToken ct)
    {
        await _send.WaitAsync(ct);
        try { await socket.SendAsync(frame.AsMemory(), WebSocketMessageType.Binary, true, ct); }
        finally { _send.Release(); }
    }

    private static async Task<byte[]?> ReadFrame(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            using var frame = new MemoryStream();
            ValueWebSocketReceiveResult part;
            do
            {
                part = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                if (part.MessageType == WebSocketMessageType.Close) return null;
                if (part.MessageType != WebSocketMessageType.Binary || frame.Length + part.Count > 65_536)
                    throw new WebSocketException("Invalid Cloud live frame.");
                frame.Write(buffer, 0, part.Count);
            } while (!part.EndOfMessage);
            return frame.ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
