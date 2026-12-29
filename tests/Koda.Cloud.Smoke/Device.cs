using System.Diagnostics;
using System.Text.Json.Nodes;
using Koda.Core;
using Koda.Core.Cloud;

/// <summary>An account's device with pretend players: the smoke test runs two against each other,
/// the check of the app's screens gives the app a friend.</summary>
internal static partial class FriendsScenario
{
    internal static CloudItem Item(string id, string kind = "song") => new(kind, id.Replace(' ', '_'), id, "Smoke artist", null, 200_000);
    internal static Song Song(string id) => new(id, id, "Smoke artist", [], null, 200, null, false, null);

    private static void Check(bool condition, string text)
    {
        if (!condition) throw new InvalidOperationException("FAILED: " + text);
        Console.WriteLine("PASS: " + text);
    }

    internal static Task Until(Func<bool> condition, string text, CancellationToken ct, int seconds = 20) => UntilAsync(() => Task.FromResult(condition()), text, ct, seconds);

    private static async Task UntilAsync(Func<Task<bool>> condition, string text, CancellationToken ct, int seconds = 20)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            if (watch.Elapsed.TotalSeconds > seconds) throw new InvalidOperationException("TIMED OUT: " + text);
            await Task.Delay(50, ct);
        }
        Console.WriteLine($"PASS: {text} ({watch.Elapsed.TotalSeconds:0.0} s)");
    }

    /// <summary>One PC of one account, wired as the app wires it.</summary>
    internal sealed class Device : IFriendsHost, IAsyncDisposable
    {
        public CloudAccount Account { get; }
        public CloudFriends Friends { get; }
        public Pretend Songs { get; } = new(video: false);
        public Pretend Films { get; } = new(video: true);
        public List<PlayEvent> Plays { get; } = [];
        public string Folder { get; }
        public MemorySecrets Secrets { get; }
        public bool IsPrivate { get; set; }
        public FriendsState State => Friends.State;
        private readonly CloudLive _live;
        private readonly CancellationTokenSource _stop = new();
        private readonly Library _library;
        private readonly SynchronizationContext _thread = SynchronizationContext.Current!;
        private Task? _running;

        private Device(string folder, MemorySecrets secrets)
        {
            Folder = folder;
            Secrets = secrets;
            Directory.CreateDirectory(folder);
            _library = new(folder);
            Account = new(folder, secrets);
            Friends = new(Account, this, Songs, Films);
            _live = new(Account, (frame, _) => Friends.FrameAsync(frame));
            Songs.Changed = Films.Changed = Friends.PlayingChanged;
        }

        public static async Task<Device> OpenAsync(string server, string folder, string name, CancellationToken ct)
        {
            var device = new Device(folder, new());
            await device.Account.CreateAsync(server, name + "'s PC", ct);
            return await device.StartAsync(ct);
        }

        public static async Task<Device> ReopenAsync(string folder, MemorySecrets secrets, CancellationToken ct)
        {
            var device = new Device(folder, secrets);
            await device.Account.OpenAsync(ct);
            return await device.StartAsync(ct);
        }

        private async Task<Device> StartAsync(CancellationToken ct)
        {
            await Friends.OpenAsync();
            await Account.SyncLibraryPreviewAsync(_library, ct);
            await Friends.OpenAsync();
            _running = _live.RunAsync(_stop.Token);
            await Until(() => Friends.IsReady && _live.IsConnected, "friends open", ct);
            return this;
        }

        /// <summary>An action that has to work.</summary>
        public async Task<JsonObject> Do(string action, JsonObject? args, Func<FriendsEvent, bool>? ends = null)
        {
            var outcome = await Friends.PerformAsync(action, args, ends);
            if (!outcome.IsDone) throw new InvalidOperationException($"{action}: {outcome.Kind} {outcome.Code} {outcome.Problem}");
            return outcome.Answer;
        }

        public JsonObject? Presence(long serverNow)
        {
            var deck = Films.Now is { IsPlaying: true } ? Films : Songs;
            return deck.Now is not { } now ? null : new()
            {
                ["kind"] = "presence", ["mode"] = deck.IsVideo ? "video" : "music", ["item"] = now.Row.Item.Write(), ["position_ms"] = (long)(now.Position * 1000),
                ["at_server_ms"] = serverNow, ["playing"] = now.IsPlaying, ["rate_permille"] = 1000, ["queue_length"] = 0, ["volume_percent"] = 0,
            };
        }

        public IReadOnlyList<PlayEvent> RecentPlays(int count) => [.. Plays.Take(count)];
        public IReadOnlyList<PlayEvent> AllPlays() => Plays;
        public bool IsHidden(Song song) => false;
        public void Send(IReadOnlyList<byte[]> frames) => _live.Pass(frames);
        public async void SyncSoon()
        {
            try { await Account.SyncLibraryPreviewAsync(_library, _stop.Token); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or CloudException) { }
        }

        public async ValueTask DisposeAsync()
        {
            if (_stop.IsCancellationRequested) return;
            _stop.Cancel();
            if (_running is not null) await _running;
            Friends.Dispose();
            await Account.DisposeAsync();
        }
    }

    /// <summary>A player that keeps time: it takes 0.9 s to sound after a load or a jump, and plays at the rate it is told.</summary>
    internal sealed class Pretend(bool video) : IRoomDeck
    {
        private static readonly TimeSpan StartsIn = TimeSpan.FromSeconds(0.9);
        private RoomRow? _row;
        private double _from, _rate = 1;
        private bool _plays;
        private long _soundsAt;
        public List<RoomRow> Queue { get; private set; } = [];
        public int Loads { get; private set; }
        public int Seeks { get; private set; }

        public static string NewRow() => Guid.NewGuid().ToString("N");
        private bool IsStarting => _plays && Stopwatch.GetTimestamp() < _soundsAt;
        public double Position => _from + (_plays && !IsStarting ? Stopwatch.GetElapsedTime(_soundsAt).TotalSeconds * _rate : 0);

        private void At(double position, bool plays, bool starts)
        {
            _from = position;
            _plays = plays;
            _soundsAt = Stopwatch.GetTimestamp() + (starts ? (long)(StartsIn.TotalSeconds * Stopwatch.Frequency) : 0);
            Say(starts);
        }

        /// <summary>Told of every change, and once more when it sounds.</summary>
        public Action Changed { get; set; } = () => { };
        private async void Say(bool starts)
        {
            Changed();
            if (!starts) return;
            await Task.Delay(StartsIn + TimeSpan.FromMilliseconds(50));
            Changed();
        }

        public void Play(string id, int seconds) { _row = new(NewRow(), Item(id, video ? "video" : "song") with { DurationMs = seconds * 1000 }); _rate = 1; At(0, true, true); }

        public bool IsVideo => video;
        public RoomNow? Now => _row is null ? null : new(_row, Position, _plays, IsStarting);
        public bool HasFailed => false;
        public bool IsLive => false;
        public IReadOnlyList<RoomRow> Upcoming(int limit) => [.. Queue.Take(limit)];
        public void SetRole(RoomRole? role) { if (role is null) SetRate(1); }
        public void Load(RoomRow row, IReadOnlyList<RoomRow> next, double position, bool playing) { Loads++; _row = row; Queue = [.. next]; _rate = 1; At(position, playing, true); }
        public void Arrange(RoomRow current, IReadOnlyList<RoomRow> next) => Queue = [.. next];
        public void SetPlaying(bool playing) { if (_plays != playing) At(Position, playing, false); }
        public void Seek(double position) { Seeks++; At(position, _plays, true); }
        public void SetRate(double rate) { if (IsStarting) return; At(Position, _plays, false); _rate = rate; }
        public void Press(bool play) => SetPlaying(play);
        public void Skip(bool forward) { if (Queue.Count == 0) return; _row = Queue[0]; Queue.RemoveAt(0); At(0, true, true); }
        public void Jump(double position) => At(position, _plays, true);
        public string? Add(CloudItem item, bool playNext) { var row = new RoomRow(NewRow(), item); Queue.Insert(playNext ? 0 : Queue.Count, row); return row.Id; }
        public string? PlayNow(CloudItem item) { _row = new(NewRow(), item); At(0, true, true); return _row.Id; }
        public void Move(string row, int index) { if (Queue.Find(r => r.Id == row) is { } moved) { Queue.Remove(moved); Queue.Insert(Math.Min(index, Queue.Count), moved); } }
        public void Remove(string row) => Queue.RemoveAll(r => r.Id == row);
        public void Start(string row) { while (Queue.Count > 0 && Queue[0].Id != row) Queue.RemoveAt(0); Skip(true); }
    }
}

sealed class MemorySecrets : ISecretStore
{
    private string? _secret;
    public string? Read() => _secret;
    public void Write(string? value) => _secret = value;
}
