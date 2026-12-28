using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json.Nodes;
using Koda.Core;
using Koda.Core.Cloud;
using Koda.Friends;
using Koda.Helpers;
using Koda.Pages;
using Koda.Playback;
using Koda.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics.Imaging;

namespace Koda;

/// <summary>
/// Opens every friends screen of the real app, on a throwaway account on a server on this machine
/// with a pretend friend, and fails when one of them throws, a code on it can't be scanned, or
/// something is in the colours of the theme it isn't shown in. The other screens are in Older.cs.
/// Compiled in only by <c>-p:KodaUiCheck=true</c> (the workflow's own build), never in a release.
/// </summary>
internal static partial class UiCheck
{
    private static readonly ConcurrentQueue<string> Problems = [];
    private static readonly string Folder = Environment.GetEnvironmentVariable("KODA_UI_CHECK_FOLDER") ?? Path.GetTempPath();
    private static string _step = "start";
    private static int _shots;
    [ThreadStatic] private static bool _isNoting;

    internal static async void Start()
    {
        if (Environment.GetEnvironmentVariable("KODA_UI_CHECK") is not { Length: > 0 } server || !new Uri(server).IsLoopback) return;
        Directory.CreateDirectory(Folder);
        // Thrown and caught again counts: that is how a blank code goes unseen.
        AppDomain.CurrentDomain.FirstChanceException += (_, args) =>
        {
            if (_isNoting || args.Exception is OperationCanceledException or HttpRequestException or IOException or System.Net.Sockets.SocketException or System.Net.WebSockets.WebSocketException) return;
            _isNoting = true;
            try
            {
                var stack = Environment.StackTrace;
                // Asking the client what it knows, and the code writer the machine's encodings: both expect a no.
                if (stack.Contains("get_ClientHasFriends") || stack.Contains(" at ZXing.")) return;
                var ours = stack.Split('\n').Where(line => line.Contains(" at Koda.") && !line.Contains("UiCheck")).Take(12).ToArray();
                var isScreen = ours.Any(line => line.Contains("Koda.Friends.") || line.Contains("Koda.Pages.") || line.Contains("MainWindow") || line.Contains("CloudRoom") || line.Contains("CloudFriends"));
                Say($"{(isScreen ? "THROWN" : "thrown elsewhere")} {args.Exception.GetType().Name}: {args.Exception.Message}\n{string.Join('\n', ours)}");
                // The older pages say so themselves when YouTube turns this machine away.
                if (isScreen && !(IsOlderPart && args.Exception is MusicException)) Problems.Enqueue($"{_step}: {args.Exception.GetType().Name}: {args.Exception.Message}");
            }
            finally { _isNoting = false; }
        };
        Application.Current.UnhandledException += (_, args) => { args.Handled = true; Problems.Enqueue($"{_step}: unhandled {args.Exception}"); Say($"UNHANDLED {args.Exception}"); };
        _ = Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(_ => { Say("TIMED OUT in " + _step); TerminateProcess(-1, 3); }, TaskScheduler.Default);
        try
        {
            if (IsOlderPart) await OlderAsync(server);
            else await RunAsync(server);
        }
        catch (Exception e)
        {
            Problems.Enqueue($"{_step}: {e}");
        }

        // The keys are Windows' to keep, not the data folder's, and the next run is another account.
        new Interop.CredentialStore(Koda.Core.Profiles.ProfileRoster.CloudCredentialTarget(Profiles.Roster.Active)).Write(null);
        foreach (var problem in Problems.Distinct()) Say("PROBLEM " + problem);
        Say(Problems.IsEmpty ? IsOlderPart ? "PASS: every older screen has its own theme's colours" : "PASS: every friends screen opened" : "FAILED");
        // At once: what plays has threads that an orderly end would wait for.
        TerminateProcess(-1, Problems.IsEmpty ? 0u : 1);
    }

    private static async Task RunAsync(string server)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var shell = App.Shell!;
        shell.AppWindow.MoveAndResize(new(0, 0, 1280, 860));
        await Task.Delay(2500);
        await Shot("home, no account");
        await Step("friends, no account", () => FriendsUi.Go(new("friends")));

        _step = "making an account";
        await CloudHost.ActiveAccount.CreateAsync(server, "Check PC", stop.Token);
        await CloudHost.RefreshAccountAsync(stop.Token);
        await CloudHost.SyncNowAsync(stop.Token);
        await Until(() => FriendsUi.Access == FriendsAccess.Open, "friends open in the app");
        var friends = CloudHost.Friends!;
        await Do("set_profile", new() { ["name"] = "Alex Reed", ["bio"] = "Checks screens" });
        await using var mia = await FriendsScenario.Device.OpenAsync(server, Path.Combine(Folder, "mia"), "Mia Lind", stop.Token);
        await mia.Do("set_profile", new() { ["name"] = "Mia Lind", ["bio"] = "Mostly shoegaze" });
        await Step("friends, nobody yet", () => { });

        // The code has to be there to scan, not only to be asked for.
        await Step("add a friend", () => _ = FriendDialogs.AddFriendAsync(), 2500);
        Need(Dialog() is not null, "the add friend dialog is open");
        var link = FriendsUi.State.Invites[0].Link;
        Need(Scan() == link, "the code to become friends can be scanned off the screen");
        await mia.Do("add_by_link", new() { ["link"] = link, ["note"] = "It's Mia" }, e => e is FriendsEvent.FriendAdded);
        await Until(() => FriendsUi.State.Friends.Count == 1, "they are friends");
        await Step("add a friend, added", () => { });
        await Close();
        var id = FriendsUi.State.Friends[0].Id;
        var me = FriendsUi.State.Me.Account;

        mia.Songs.Queue.Add(new(FriendsScenario.Pretend.NewRow(), Song("Second Song")));
        mia.Songs.Play("Alison", 230);
        await mia.Do("set_sharing", new() { ["account_id"] = me, ["share"] = true });
        await mia.Do("send_item", new() { ["to"] = new JsonArray(me), ["item"] = Song("Sent Song").Write(), ["note"] = "You'll like the bridge" });
        await mia.Do("send_item", new() { ["to"] = new JsonArray(me), ["item"] = new CloudItem("album", "MPREb_check", "An Album", "Some Band", null, null).Write(), ["note"] = "" });
        await Until(() => FriendsUi.State.Unseen == 2 && FriendsUi.State.Friends[0].Activity?.Playing is not null, "what Mia sent and plays is here");
        await Step("friends", () => FriendsUi.Go(new("friends")));
        await Step("sent to you", () => FriendsUi.Go(new("received")));
        await Step("home, a friend listening", () => shell.NavigateRoot(typeof(HomePage), null, "home"));
        await Step("a friend", () => FriendsUi.OpenFriend(id));
        await Step("safety code", () => _ = FriendDialogs.SafetyCodeAsync(id), 2000);
        Need(Scan()?.StartsWith("koda-cloud://safety?", StringComparison.Ordinal) == true, "the safety code can be scanned off the screen");
        await Close();
        await Step("your card", () => Navigator.Go(typeof(MyCardPage)), 2000);
        await Step("send a song", () => _ = FriendDialogs.SendAsync(Song("To Send"), []));
        await Close();
        await Step("send, choosing the song", () => _ = FriendDialogs.SendAsync(null, [id]));
        await Close();

        await Step("new shared playlist", () => _ = FriendDialogs.NewPlaylistAsync("Road Trip", "", [], [id]));
        await Close();
        var made = await Do("playlist_create", new()
        {
            ["name"] = "Road Trip", ["summary"] = "For the drive", ["songs"] = SharedPlaylistSongs.Write([FriendsScenario.Song("a1"), FriendsScenario.Song("b2"), FriendsScenario.Song("c3")]), ["invite"] = new JsonArray(id),
        });
        var playlist = made.Text("playlist")!;
        await Until(() => mia.State.PlaylistInvites.Count == 1, "Mia is asked to the playlist");
        await mia.Do("playlist_answer", new() { ["playlist"] = playlist, ["join"] = true });
        await Step("a shared playlist", () => FriendsUi.Go(new("playlist", playlist)), 2000);
        await mia.Friends.EditAsync(playlist, new SharedPlaylistEdit.Add([FriendsScenario.Song("MiasPick")], id));
        await Until(() => Shows("MiasPick"), "a friend's song shows up on the open page");
        await Step("a shared playlist, a song from a friend", () => { });
        await Step("people", () => _ = FriendDialogs.PeopleAsync(playlist));
        await Close();
        await Step("edit details", () => _ = FriendDialogs.EditPlaylistAsync("Road Trip", "For the drive"));
        await Close();

        foreach (var song in new[] { "both", "mine" }) App.Library.RecordPlay(FriendsScenario.Song(song), DateTimeOffset.UtcNow.AddDays(-1));
        foreach (var song in new[] { "both", "both", "hers" }) mia.Plays.Add(PlayEvent.New(FriendsScenario.Song(song), DateTimeOffset.UtcNow.AddDays(-2)));
        await Do("blend_start", new() { ["account_id"] = id });
        await Until(() => mia.State.BlendInvites.Count == 1, "Mia is asked to blend");
        await mia.Do("blend_answer", new() { ["blend"] = mia.State.BlendInvites[0].Id, ["join"] = true });
        await Until(() => FriendsUi.State.Blends is [{ IsReady: true }], "the blend is made");
        await Step("a blend", () => FriendsUi.Go(new("blend", FriendsUi.State.Blends[0].Id)), 2000);

        // A room of this PC's own, then one of Mia's.
        await Step("start a room", () => _ = FriendDialogs.StartRoomAsync([id]));
        await Close();
        await Do("room_start", new() { ["title"] = "Friday", ["item"] = null, ["invite"] = new JsonArray(id), ["open_control"] = true });
        await Until(() => mia.State.RoomInvites.Count == 1, "Mia is asked in");
        await mia.Do("room_answer", new() { ["room"] = mia.State.RoomInvites[0].Id, ["join"] = true }, e => e is FriendsEvent.RoomJoined);
        await Step("a room, hosting", () => shell.ShowRoom(true), 2000);
        await mia.Do("room_chat", new() { ["text"] = "this part!" });
        mia.Friends.Room.React("🔥");
        await Step("a room, chat and a reaction", () => { }, 700);
        await Step("invite to the room", () => _ = FriendDialogs.InviteToRoomAsync());
        await Close();
        CloudHost.Room!.Leave(endingForAll: true);
        await Until(() => FriendsUi.State.Room is null && mia.State.Room is null, "the room ends");
        await Step("after the room", () => { });

        await mia.Do("room_start", new() { ["title"] = "Mia's room", ["item"] = Song("Alison").Write(), ["invite"] = new JsonArray(me), ["open_control"] = false });
        await Until(() => FriendsUi.State.RoomInvites.Count == 1, "Mia asks this PC in");
        await Step("home, asked into a room", () => shell.NavigateRoot(typeof(HomePage), null, "home"));
        Need((await FriendsUi.JoinAsync(friends, FriendsUi.State.RoomInvites[0].Id)).IsDone, "joining works");
        await Until(() => CloudHost.Room?.Role == RoomRole.Following, "this PC follows");
        // A real song, so the real player has something to keep up with.
        mia.Songs.Load(new(FriendsScenario.Pretend.NewRow(), new("song", "dQw4w9WgXcQ", "Never Gonna Give You Up", "Rick Astley", null, 213_000)), [], 20, true);
        await Step("a room, following", () => { }, 6000);
        for (var i = 0; i < 5; i++, await Task.Delay(2000))
            Say($"in the room: here {PlaybackService.Instance.PositionSeconds:0.00} {(PlaybackService.Instance.IsPlaying ? "playing" : "not playing")}, Mia {mia.Songs.Position:0.00}, unplayable {CloudHost.Room.Unplayable ?? "no"}");
        await Step("a room, following a while", () => { });
        await Step("a room in a narrow window", () => shell.AppWindow.Resize(new(700, 820)), 1500);
        await Step("friends in a narrow window", () => { shell.ShowRoom(false); FriendsUi.Go(new("friends")); }, 1500);
        shell.AppWindow.Resize(new(1280, 860));
        CloudHost.Room.Leave();
        await Until(() => FriendsUi.State.Room is null, "this PC is out of it");

        await Step("the Koda Cloud page", () => Navigator.Go(typeof(CloudPage)), 2500);
        await Step("settings", () => shell.NavigateRoot(typeof(SettingsPage), null, "settings"), 2000);
        App.Settings.Update(settings => settings.Theme = Theme.Dark);
        ShellChrome.ApplyTheme();
        var name = FriendsUi.State.Friends[0].Name;
        await Step("a friend, dark", () => FriendsUi.OpenFriend(id));
        Need(Ink(name) is > 200, "a page made while Koda is dark has light text");
        await Step("friends, dark", () => FriendsUi.Go(new("friends")));
        await Step("your card, dark", () => Navigator.Go(typeof(MyCardPage)), 2000);
        await Step("add a friend, dark", () => _ = FriendDialogs.AddFriendAsync(), 2500);
        Need(Dialog() is { ActualTheme: ElementTheme.Dark }, "a dialog is dark with the window");
        Need(Scan()?.StartsWith(link!.Split('?')[0] + "?", StringComparison.Ordinal) == true, "the code can be scanned in the dark too");
        await Close();
        await Do("room_start", new() { ["title"] = "Friday", ["item"] = null, ["invite"] = new JsonArray(id), ["open_control"] = true });
        await Do("room_chat", new() { ["text"] = "hello in here" });
        await Step("a room, dark", () => shell.ShowRoom(true), 2000);
        CloudHost.Room!.Leave(endingForAll: true);
        await Until(() => FriendsUi.State.Room is null, "that room ends");
        await Step("a friend, about to turn light", () => FriendsUi.OpenFriend(id));
        await Step("a friend, turned light", () =>
        {
            App.Settings.Update(settings => settings.Theme = Theme.Light);
            ShellChrome.ApplyTheme();
        });
        Need(Ink(name) is < 60, "a page already open turns with the setting");
        _step = "removing the friend";
        await Do("remove_friend", new() { ["account_id"] = id, ["block"] = false });
        await Step("friends, removed", () => FriendsUi.Go(new("friends")));

        async Task<JsonObject> Do(string action, JsonObject args)
        {
            var outcome = await friends.PerformAsync(action, args);
            return outcome.IsDone ? outcome.Answer : throw new InvalidOperationException($"{action}: {outcome.Kind} {outcome.Code} {outcome.Problem}");
        }
    }

    private static CloudItem Song(string title) => new("song", title.Replace(' ', '_'), title, "Some Band", null, 230_000);

    private static async Task Step(string name, Action act, int wait = 1200)
    {
        _step = name;
        act();
        await Task.Delay(wait);
        foreach (var line in WrongShades().Distinct().Take(12)) { Say("WRONG SHADE " + line); Problems.Enqueue($"{name}: {line}"); }
        await Shot(name);
    }

    private static void Need(bool condition, string text)
    {
        Say((condition ? "PASS: " : "FAILED: ") + text);
        if (!condition) Problems.Enqueue($"{_step}: not so: {text}");
    }

    private static async Task Until(Func<bool> condition, string text)
    {
        _step = text;
        await FriendsScenario.Until(condition, text, CancellationToken.None);
        Say("PASS: " + text);
    }

    private static void Say(string text)
    {
        lock (Problems) File.AppendAllText(Path.Combine(Folder, "check.txt"), text + "\n");
    }

    private static bool Shows(string text, DependencyObject? from = null)
    {
        from ??= App.Shell!.Content;
        if (from is TextBlock { Text: var words } && words.Contains(text)) return true;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(from); i++) if (Shows(text, VisualTreeHelper.GetChild(from, i))) return true;
        return false;
    }

    /// <summary>How light the biggest text with these words is drawn, 0 to 255.</summary>
    private static double? Ink(string text)
    {
        TextBlock? largest = null;
        void Look(DependencyObject from)
        {
            if (from is TextBlock { ActualWidth: > 0 } block && block.Text == text && block.FontSize > (largest?.FontSize ?? 0)) largest = block;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(from); i++) Look(VisualTreeHelper.GetChild(from, i));
        }

        Look(App.Shell!.Content);
        return largest?.Foreground is SolidColorBrush { Color: var colour } ? (colour.R + colour.G + colour.B) / 3.0 : null;
    }

    // MARK: Dialogs

    private static ContentDialog? Dialog() => VisualTreeHelper.GetOpenPopupsForXamlRoot(App.Shell!.Content.XamlRoot).Select(popup => Find(popup.Child)).FirstOrDefault(d => d is not null);

    private static ContentDialog? Find(DependencyObject? from)
    {
        if (from is null or ContentDialog) return from as ContentDialog;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(from); i++) if (Find(VisualTreeHelper.GetChild(from, i)) is { } found) return found;
        return null;
    }

    private static async Task Close()
    {
        Need(Dialog() is not null, $"“{_step}” opened its dialog");
        Dialog()?.Hide();
        await Task.Delay(500);
    }

    // MARK: Pictures

    /// <summary>The code on the screen, read as a phone would.</summary>
    private static string? Scan() => Screen() is var (pixels, width, height) ? CloudQrCodec.Read(pixels, width, height) : null;

    private static async Task Shot(string name)
    {
        var (pixels, width, height) = Screen();
        using var file = File.Create(Path.Combine(Folder, $"{++_shots:00} {name}.jpg"));
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, file.AsRandomAccessStream());
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
    }

    /// <summary>The window as it is on the desktop, dialogs and all.</summary>
    private static (byte[] Pixels, int Width, int Height) Screen()
    {
        var window = App.Shell!.AppWindow;
        int width = window.Size.Width, height = window.Size.Height;
        var screen = GetDC(0);
        var memory = CreateCompatibleDC(screen);
        var info = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
        var bitmap = CreateDIBSection(screen, ref info, 0, out var bits, 0, 0);
        var before = SelectObject(memory, bitmap);
        BitBlt(memory, 0, 0, width, height, screen, window.Position.X, window.Position.Y, 0x00CC0020);
        var pixels = new byte[width * height * 4];
        Marshal.Copy(bits, pixels, 0, pixels.Length);
        for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        SelectObject(memory, before);
        DeleteObject(bitmap);
        DeleteDC(memory);
        ReleaseDC(0, screen);
        return (pixels, width, height);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public int Size, Width, Height;
        public short Planes, Bits;
        public int Compression, SizeImage, XPerMeter, YPerMeter, Used, Important, Colour;
    }

    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(nint process, uint code);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint what);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint to, int x, int y, int width, int height, nint from, int fromX, int fromY, int how);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint what);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
}
