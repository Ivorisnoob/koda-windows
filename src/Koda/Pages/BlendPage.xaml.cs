using Koda.Core;
using Koda.Core.Cloud;
using Koda.Friends;
using Koda.Helpers;
using Koda.Playback;
using Koda.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;

namespace Koda.Pages;

/// <summary>A blend: how much the two have in common, and one mix of what both play, new every week.</summary>
public sealed partial class BlendPage : Page
{
    private string _id = "";
    private string? _drawn;
    private bool _isLeaving, _isCounted;
    private readonly DispatcherTimer _count = new() { Interval = TimeSpan.FromMilliseconds(16) };

    public BlendPage()
    {
        InitializeComponent();
        Loaded += (_, _) => { CloudHost.FriendsChanged += Draw; Draw(); };
        Unloaded += (_, _) => { CloudHost.FriendsChanged -= Draw; _count.Stop(); };
    }

    protected override void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args);
        if (args.Parameter is not string id || id == _id) return;
        (_id, _drawn, _isCounted) = (id, null, false);
        Draw();
    }

    private void Draw()
    {
        if (_isLeaving) return;
        var state = FriendsUi.State;
        var blend = state.Blends.FirstOrDefault(b => b.Id == _id);
        // Only what the page shows: friends' playing changes the state every few seconds.
        var drawn = blend is null ? "gone" : $"{blend.IsReady}{blend.Week}{blend.MatchPercent}{string.Join(',', blend.Songs.Select(s => s.Item.Id))}{state.NameOf(blend.With)}{state.PictureOf(blend.With)?.Length}{state.Me.Picture?.Length}";
        if (drawn == _drawn) return;
        _drawn = drawn;
        Body.Children.Clear();
        _count.Stop();
        if (blend is null)
        {
            Body.Children.Add(Kit.Title("This blend has ended"));
            Body.Children.Add(Kit.Text("You can start a new one from your friend's page.", brush: "TextFillColorSecondaryBrush"));
            return;
        }

        var friend = Face.Of(state, blend.With);
        var faces = Face.Stack([Face.Me(state), friend], 112, 2);
        var heading = Kit.Text($"You and {friend.FirstName}", "TitleLargeTextBlockStyle");
        AutomationProperties.SetHeadingLevel(heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1);
        (Song Song, BlendPart From)[] songs = [.. blend.Songs.Where(entry => entry.Item.Kind == "song").Select(entry => (Song: CloudHost.ToSong(entry.Item), entry.From)).DistinctBy(entry => entry.Song.Id)];
        Song[] queue = [.. songs.Select(entry => entry.Song)];
        var more = Kit.IconButton("\uE712", "More");
        more.Flyout = Menu(blend, friend, queue);
        if (!blend.IsReady)
        {
            Body.Children.Add(Kit.Columns(24, (null, faces), (1, Kit.Stack(6, heading,
                Kit.Text("Your blend is ready as soon as you're both in it. It's made on your devices from what each of you plays most.", brush: "TextFillColorSecondaryBrush"),
                Kit.Row(8, Kit.Icon("\uE823", 14), Kit.Caption($"Waiting for {friend.FirstName}"), more)))));
            return;
        }

        var percent = Kit.Text($"{blend.MatchPercent}%", "DisplayTextBlockStyle", "AccentTextFillColorPrimaryBrush");
        AutomationProperties.SetName(percent, $"{blend.MatchPercent} percent in common");
        Count(percent, blend.MatchPercent);
        var words = blend.MatchPercent switch
        {
            >= 70 => "You could share one pair of headphones.",
            >= 35 => "Enough in common to agree, enough to surprise you.",
            _ => "You two have a lot to show each other.",
        };
        var play = Kit.Button("Play", "\uF5B0", () => { if (queue.Length > 0) _ = PlaybackService.Instance.PlayNowAsync(queue[0], queue); }, accent: true);
        var shuffle = Kit.Button("Shuffle", "\uE8B1", () => _ = PlaybackService.Instance.ShuffleAsync(queue));
        play.IsEnabled = shuffle.IsEnabled = queue.Length > 0;
        Body.Children.Add(Kit.Columns(24, (null, faces), (1, Kit.Stack(4, heading, Kit.Text(words, brush: "TextFillColorSecondaryBrush"), Kit.Caption("New every week"),
            new Border { Height = 6 }, Kit.Row(8, play, shuffle, more))), (null, percent)));

        var rows = new StackPanel { Spacing = 2 };
        foreach (var (song, from) in songs)
        {
            var whose = from switch { BlendPart.Both => "You both play this", BlendPart.Me => "From you", _ => $"From {friend.FirstName}" };
            var who = from switch { BlendPart.Both => new[] { Face.Me(state), friend }, BlendPart.Me => [Face.Me(state)], _ => [friend] };
            var stack = Face.Stack(who, 24, 2);
            Kit.Name(stack, whose);
            rows.Children.Add(Items.Row(CloudItem.Of(song), whose, () => _ = PlaybackService.Instance.PlayNowAsync(song, queue), stack));
        }

        Body.Children.Add(rows);
    }

    /// <summary>The number counts up to what it is, once a visit, where Windows shows animations.</summary>
    private void Count(TextBlock text, int to)
    {
        if (_isCounted || !new Windows.UI.ViewManagement.UISettings().AnimationsEnabled) return;
        _isCounted = true;
        text.Text = "0%";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void Tick(object? sender, object args)
        {
            var part = Math.Min(1, clock.Elapsed.TotalSeconds / 1.2);
            text.Text = $"{(int)Math.Round(to * (1 - Math.Pow(1 - part, 3)))}%";
            if (part < 1) return;
            _count.Stop();
            _count.Tick -= Tick;
        }

        _count.Tick += Tick;
        _count.Start();
    }

    private MenuFlyout Menu(Blend blend, Face friend, Song[] songs)
    {
        var menu = new MenuFlyout();
        if (blend.IsReady)
        {
            menu.Items.Add(SongMenu.Item("Add to queue", "\uE71C", () => PlaybackService.Instance.AddToQueue(songs)));
            menu.Items.Add(SongMenu.Item("Save as a playlist", "\uE74E", () =>
            {
                App.Library.CreatePlaylist($"Blend with {friend.FirstName}", songs);
                App.Shell?.Note($"Saved “Blend with {friend.FirstName}” to your playlists.");
            }));
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        menu.Items.Add(SongMenu.Item($"Show {friend.FirstName}", "\uE77B", () => FriendsUi.OpenFriend(friend.Id)));
        menu.Items.Add(SongMenu.Item("End blend…", "\uE8BB", () => _ = EndAsync()));
        return menu;
    }

    private async Task EndAsync()
    {
        if (!await Dialogs.ConfirmAsync("End this blend?", "The mix goes away for both of you. Playlists saved from it stay, and so do you two.", "End blend") || CloudHost.Friends is not { } friends) return;
        _isLeaving = true;
        var outcome = await friends.PerformAsync("blend_end", new() { ["blend"] = _id });
        if (outcome.IsRefused) { _isLeaving = false; App.Shell?.Note(outcome.Problem!); return; }
        if (outcome.IsWaiting) App.Shell?.Note("It ends once you're back online.");
        FriendsUi.Go(new("friends"));
    }
}
