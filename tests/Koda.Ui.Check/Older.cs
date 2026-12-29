using System.Reflection;
using System.Text.Json.Nodes;
using Koda.Core;
using Koda.Core.Cloud;
using Koda.Core.LastFm;
using Koda.Core.Video;
using Koda.Helpers;
using Koda.Pages;
using Koda.Playback;
using Koda.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Koda;

/// <summary>
/// The screens that were there before friends, opened with Koda set to the theme Windows isn't
/// in: every text, icon and ground on them has to be the shade its own theme gives it.
/// </summary>
internal static partial class UiCheck
{
    private static bool IsOlderPart => Environment.GetEnvironmentVariable("KODA_UI_CHECK_PART") == "older";

    private static async Task OlderAsync(string server)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var shell = App.Shell!;
        shell.AppWindow.MoveAndResize(new(0, 0, 1280, 860));
        await Task.Delay(2500);
        var windows = Application.Current.RequestedTheme;
        var theme = windows == ApplicationTheme.Light ? Theme.Dark : Theme.Light;
        Say($"--- Windows is {windows}, Koda is set to {theme}");
        App.Settings.Update(settings => { settings.Theme = theme; settings.ShowsVideos = true; });
        ShellChrome.ApplyTheme();
        var mode = theme == Theme.Dark ? "dark" : "light";

        // Real songs where YouTube answers this machine, made up ones where it doesn't.
        Song[] songs;
        try { songs = [.. (await EngineHost.Music.SearchAsync("rick astley", SearchFilter.Songs, stop.Token)).Songs.Take(12)]; }
        catch (Exception e) { Say("no songs from YouTube: " + e.Message); songs = []; }
        if (songs.Length == 0) songs = [.. Enumerable.Range(1, 8).Select(n => FriendsScenario.Song("s" + n))];
        for (var i = 0; i < songs.Length; i++) App.Library.RecordPlay(songs[i], DateTimeOffset.UtcNow.AddDays(-i % 6).AddMinutes(-i));
        for (var i = 0; i < 6; i++) App.Library.AddListening(1200 + 700 * i, songs[0], DateTimeOffset.UtcNow.AddDays(-i));
        foreach (var song in songs.Take(5)) App.Library.ToggleLike(song);
        var playlist = App.Library.CreatePlaylist("Four covers", songs);
        App.Library.Hide(FriendsScenario.Song("hidden"));

        // The way it went wrong before has to be seen by this check, or it proves nothing.
        _step = "a wrong shade on purpose";
        var page = (Page)Shown()!;
        var was = page.Content;
        page.Content = new Border
        {
            Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
            Child = new TextBlock { Text = "Wrong", Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] },
        };
        await Task.Delay(300);
        Need(WrongShades().Count >= 2, "a colour from Windows' theme is caught");
        page.Content = was;

        await Named("home", () => shell.NavigateRoot(typeof(HomePage), null, "home"), 3000);
        await Named("browse", () => shell.NavigateRoot(typeof(BrowsePage), null, "browse"), 2000);
        await Named("search, loading", () => shell.NavigateRoot(typeof(SearchPage), "queen", "search"), 150);
        await Named("search", () => { }, 2500);
        await Named("history", () => shell.NavigateRoot(typeof(HistoryPage), null, "history"));
        await Named("liked songs", () => shell.NavigateRoot(typeof(SongsPage), "liked", "liked"));
        await Named("your playlists", () => shell.NavigateRoot(typeof(LibraryGridPage), "playlists", "playlists"));
        await Named("a playlist", () => shell.NavigateRoot(typeof(UserPlaylistPage), playlist.Id, "playlists"), 2000);
        await Named("listening stats", () => shell.NavigateRoot(typeof(StatsPage), null, "stats"), 1500);
        if (songs.FirstOrDefault(song => song.Album is not null)?.Album is { } album)
        {
            await Named("an album, loading", () => Navigator.Go(typeof(Koda.Pages.AlbumPage), album.Id), 150);
            await Named("an album", () => { }, 2500);
        }

        if (songs.SelectMany(song => song.Artists).FirstOrDefault(artist => artist.Id is not null)?.Id is { } artistId)
            await Named("an artist", () => Navigator.Go(typeof(Koda.Pages.ArtistPage), artistId), 3000);

        await Named("Last.fm", () => shell.NavigateRoot(typeof(LastFmPage), null, "lastfm"));
        // Signed in it lists what was played; the rows are put in as it would, without an account.
        await Named("Last.fm, rows", () =>
        {
            var row = typeof(LastFmPage).GetMethod("Row", Hidden)!;
            var rows = new StackPanel { Margin = new Thickness(24) };
            foreach (var now in new[] { true, false })
                rows.Children.Add((UIElement)row.Invoke(null, [new LastFmTrack("Together Forever", "Rick Astley", "Whenever You Need Somebody", null, now, DateTimeOffset.UtcNow.AddHours(-1))])!);
            ((Page)Shown()!).Content = rows;
        });

        await Named("Koda Cloud, no account", () => Navigator.Go(typeof(CloudPage)), 2000);
        await Named("Koda Cloud, recovering", () => Call(Shown()!, "ShowRecoverAsync", CancellationToken.None));
        await Named("Koda Cloud, joining", () => Call(Shown()!, "ShowJoin"));
        await CloudHost.ActiveAccount.CreateAsync(server, "Check PC", stop.Token);
        await CloudHost.RefreshAccountAsync(stop.Token);
        await CloudHost.SyncNowAsync(stop.Token);
        await Named("Koda Cloud", () => { shell.NavigateRoot(typeof(HomePage), null, "home"); Navigator.Go(typeof(CloudPage)); }, 2500);
        await Named("Koda Cloud, recovery words", () => Call(Shown()!, "ShowWords", string.Join(' ', Enumerable.Repeat("example", 24)), false));
        // What another device of the listener's would bring up.
        Grid? other = null;
        var own = (UIElement)Field(shell, "PlayerBar")!;
        await Named("another device playing", () =>
        {
            var remote = new CloudHost.Remote("phone", "Phone", Song("Alison"), true, 20_000, 60);
            var both = new StackPanel { Spacing = 24, Margin = new Thickness(24) };
            // It puts itself where the player bar is.
            other = (Grid)Call(shell, "RemoteBar")!;
            own.Visibility = Visibility.Collapsed;
            both.Children.Add((UIElement)Call(shell, "DevicesPanel")!);
            both.Children.Add((UIElement)Call(shell, "DeviceEntry", new CloudHost.Device("phone", "Phone", true, null))!);
            ((TextBlock)Field(shell, "_remoteTitle")!).Text = remote.Item.Title;
            ((TextBlock)Field(shell, "_remoteWhere")!).Text = "Playing on Phone";
            ((Page)Shown()!).Content = both;
        });
        if (other?.Parent is Grid host) host.Children.Remove(other);
        own.Visibility = Visibility.Visible;

        await Named("settings", () => shell.NavigateRoot(typeof(SettingsPage), null, "settings"), 2000);
        await Named("profiles", () => _ = ProfilesDialog.ShowAsync());
        await Close();
        await Named("new playlist", () => _ = Dialogs.CreatePlaylistAsync([]));
        await Close();
        await Named("lossless server", () => _ = Dialogs.AskLosslessServerAsync("", ""));
        await Close();
        await Named("a question", () => _ = Dialogs.ConfirmAsync("Delete it?", "This can't be undone.", "Delete"));
        await Close();
        await Named("sharing lyrics", () => _ = LyricsShare.ShowAsync(songs[0],
            [.. Enumerable.Range(0, 6).Select(n => new LyricLine(n, n * 4, $"The line at number {n + 1}", [], [], null, LyricVoice.Lead))], 0), 2000);
        await Close();

        await Named("a song in the player bar", () => _ = PlaybackService.Instance.PlayNowAsync(songs[0], songs), 3000);
        App.Library.ToggleLike(songs[0]);
        App.Library.ToggleLike(songs[0]);
        await Named("now playing", () => Navigator.Go(typeof(NowPlayingPage)), 2500);

        await Named("videos", () => Navigator.Go(typeof(VideoListPage), new VideoListRequest(VideoListKind.Search, "rick astley")), 3500);
        await Named("exploring videos", () => Navigator.Go(typeof(VideoExplorePage)), 3000);
        await Named("a video", () => shell.OpenVideo(new Video("dQw4w9WgXcQ", "Never Gonna Give You Up", new ChannelRef("UCuAXFkgsw1L7xaCfnd5JJOw", "Rick Astley"), Duration: 213)), 6000);
        await Named("a video, comments", () =>
        {
            // As YouTube would send it, in case it doesn't to this machine.
            var list = (Panel)Field(Shown()!, "CommentsList")!;
            list.Children.Insert(0, (UIElement)Call(Shown()!, "BuildComment",
                new VideoComment("c", "@someone", null, null, "Still here in 2026.", "2 days ago", "12", "", false, false))!);
            var at = list as FrameworkElement;
            while (at is not null and not Expander) at = at.Parent as FrameworkElement;
            if (at is Expander comments) comments.IsExpanded = true;
            list.StartBringIntoView();
        }, 1500);
        await Named("keyboard shortcuts", () => Call(Shown()!, "ShowShortcuts"));
        await Close();
        await Named("a channel", () => Navigator.Go(typeof(VideoChannelPage), "UCuAXFkgsw1L7xaCfnd5JJOw"), 3500);

        // Pages that are open turn when the setting does, and go back to Windows' own with it.
        await Named("listening stats again", () => shell.NavigateRoot(typeof(StatsPage), null, "stats"), 1500);
        await Step("listening stats, back with Windows", () =>
        {
            App.Settings.Update(settings => settings.Theme = Theme.System);
            ShellChrome.ApplyTheme();
        });

        async Task Named(string name, Action act, int wait = 1200)
        {
            // One that fails doesn't keep the rest from being looked at.
            try { await Step($"{name}, {mode}", act, wait); }
            catch (Exception e) { Say($"THROWN in {name}: {e}"); Problems.Enqueue($"{name}, {mode}: {e.Message}"); }
        }
    }

    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

    private static object? Call(object on, string method, params object?[] args) => on.GetType().GetMethod(method, Hidden)!.Invoke(on, args);
    private static object? Field(object on, string field) => on.GetType().GetField(field, Hidden)!.GetValue(on);
    private static object? Shown() => ((Frame)Field(App.Shell!, "ContentFrame")!).Content;

    // MARK: Shades

    // The shades only one of the two themes has, from WinUI's own colours. The accent's come from Windows.
    private static readonly Dictionary<string, ElementTheme> Shades = new()
    {
        ["#E4000000"] = ElementTheme.Light, ["#9E000000"] = ElementTheme.Light, ["#72000000"] = ElementTheme.Light, ["#5C000000"] = ElementTheme.Light,
        ["#09000000"] = ElementTheme.Light, ["#0F000000"] = ElementTheme.Light,
        ["#C5FFFFFF"] = ElementTheme.Dark, ["#87FFFFFF"] = ElementTheme.Dark, ["#5DFFFFFF"] = ElementTheme.Dark,
        ["#0FFFFFFF"] = ElementTheme.Dark, ["#0DFFFFFF"] = ElementTheme.Dark, ["#15FFFFFF"] = ElementTheme.Dark,
    };

    /// <summary>Every element on the screen, dialogs too, against the theme it is shown in.</summary>
    private static List<string> WrongShades()
    {
        if (Shades.Count == 12)
        {
            foreach (var (key, theme) in new[] { ("SystemAccentColorDark2", ElementTheme.Light), ("SystemAccentColorDark1", ElementTheme.Light), ("SystemAccentColorLight3", ElementTheme.Dark), ("SystemAccentColorLight2", ElementTheme.Dark) })
                if (Application.Current.Resources[key] is Windows.UI.Color colour) Shades.TryAdd(colour.ToString(), theme);
        }

        var root = App.Shell!.Content;
        var seen = 0;
        var wrong = new List<string>();
        Look(root);
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)) if (popup.Child is { } child) Look(child);
        Say($"shades: {_step}: {seen} looked at, {wrong.Count} wrong");
        return wrong;

        void Look(DependencyObject from)
        {
            if (from is UIElement { Visibility: Visibility.Collapsed }) return;
            if (from is FrameworkElement element)
            {
                switch (element)
                {
                    // A notice's own mark is dark on its colour in the dark, and light on it in the light.
                    case TextBlock { Name: "StandardIcon" }: break;
                    case TextBlock text when text.Text.Length > 0: See(element, "text", text.Foreground, text.Text); break;
                    case FontIcon icon: See(element, "icon", icon.Foreground, icon.Name); break;
                    case Border border: See(element, "ground", border.Background, border.Name); See(element, "edge", border.BorderBrush, border.Name); break;
                    case Panel panel: See(element, "ground", panel.Background, panel.Name); break;
                    case Shape shape: See(element, "shape", shape.Fill, shape.Name); break;
                }
            }

            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(from); i++) Look(VisualTreeHelper.GetChild(from, i));
        }

        void See(FrameworkElement element, string what, Brush? brush, string name)
        {
            if (brush is not SolidColorBrush { Color: var colour }) return;
            seen++;
            if (Shades.TryGetValue(colour.ToString(), out var only) && only != element.ActualTheme)
                wrong.Add($"{what} “{(name.Length > 40 ? name[..40] : name)}” is {colour} on a {element.ActualTheme} screen, in {Where(element)}");
        }

        static string Where(DependencyObject element)
        {
            var names = new List<string>();
            for (var at = element; at is not null && names.Count < 4; at = VisualTreeHelper.GetParent(at)) names.Add(at is FrameworkElement { Name.Length: > 0 } named ? $"{at.GetType().Name} {named.Name}" : at.GetType().Name);
            return string.Join(" < ", names);
        }
    }
}
