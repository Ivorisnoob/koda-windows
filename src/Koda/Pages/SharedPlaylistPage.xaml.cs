using System.Collections.ObjectModel;
using Koda.Core;
using Koda.Core.Cloud;
using Koda.Friends;
using Koda.Helpers;
using Koda.Playback;
using Koda.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Koda.Pages;

/// <summary>A row of a shared playlist: the song, and whose it was.</summary>
public sealed record SharedSongRow(int Number, string Id, Song Song, string? AddedBy)
{
    public string Title => Song.Title;
    public string ArtistLine => AddedBy is { Length: > 0 } who ? $"{Song.ArtistLine} · Added by {who}" : Song.ArtistLine;
    public double? Duration => Song.Duration;
}

/// <summary>A playlist kept with friends: as one of the listener's own, with the people in it, and
/// changes by anyone coming in while it is open.</summary>
public sealed partial class SharedPlaylistPage : Page
{
    private string _id = "";
    private SharedPlaylistModel? _model;
    private readonly ObservableCollection<SharedSongRow> _rows = [];
    private Song[] _songs = [];
    private bool _isLeaving;
    private string? _faces, _mosaic;

    public SharedPlaylistPage()
    {
        InitializeComponent();
        Tracks.ItemsSource = _rows;
        // Before the menu is made, which asks for the row's own actions.
        Tracks.ContextRequested += (_, args) => _pressed = (args.OriginalSource as FrameworkElement)?.DataContext is SharedSongRow row ? row.Id
            : (args.OriginalSource as ListViewItem)?.Content is SharedSongRow focused ? focused.Id : null;
        SongMenu.Attach(Tracks, () => _songs, RowActions);
        Loaded += (_, _) => { CloudHost.FriendsChanged += Render; Take(); };
        Unloaded += (_, _) =>
        {
            CloudHost.FriendsChanged -= Render;
            if (_model is null) return;
            _model.Changed -= Render;
            _model.IsDragged = false;
            _model = null;
        };
    }

    protected override void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args);
        if (args.Parameter is not string id || id == _id) return;
        _id = id;
        if (IsLoaded) Take();
    }

    private void Take()
    {
        if (_model is not null) _model.Changed -= Render;
        _model = SharedPlaylistModel.For(_id);
        if (_model is not null) { _model.Changed += Render; _model.Follow(); }
        Render();
    }

    private static SharedPlaylist? Find(string id) => FriendsUi.State.Playlists.FirstOrDefault(p => p.Id == id);

    private void Render()
    {
        if (_isLeaving) return;
        if (_model is not { } model || FriendsUi.Access != FriendsAccess.Open && !model.IsLoaded)
        {
            Say("Opening…", "");
            return;
        }

        var state = FriendsUi.State;
        if (Find(_id) is not { } playlist)
        {
            HeroTitle.Text = model.Name.Length > 0 ? model.Name : "Shared playlist";
            Say("This playlist isn't shared with you any more", "Whoever made it deleted it or took you out.");
            return;
        }

        model.Follow();
        if (model.IsDragged) return;
        HeroTitle.Text = model.IsLoaded ? model.Name : playlist.Name;
        HeroSummary.Text = model.IsLoaded ? model.Summary : playlist.Summary;
        HeroSummary.Visibility = HeroSummary.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var names = playlist.Everyone.ToDictionary(id => id, id => id == state.Me.Account ? "you" : FriendDialogs.PlaylistFace(state, playlist, id).FirstName);
        SharedSongRow[] rows = [.. model.Rows.Select((row, i) => new SharedSongRow(i + 1, row.Id, row.Song,
            row.AddedBy is null ? null : names.GetValueOrDefault(row.AddedBy) ?? FriendsText.FirstName(state.NameOf(row.AddedBy) ?? playlist.Names.GetValueOrDefault(row.AddedBy) ?? "")))];
        Keep(rows);
        _songs = [.. rows.Select(row => row.Song).DistinctBy(song => song.Id)];
        HeroDetail.Text = model.IsLoaded ? Format.SongList(_songs) : FriendsText.Songs(playlist.Songs);
        DownloadButton.Title = HeroTitle.Text;
        DownloadButton.Songs = _songs;
        var covers = string.Join('|', _songs.Take(12).Select(song => song.Id));
        if (covers != _mosaic) { _mosaic = covers; PlaylistMosaic.Show(Mosaic, MosaicTile, MosaicGlyph, _songs); }

        Face[] people = [.. playlist.Everyone.Select(id => FriendDialogs.PlaylistFace(state, playlist, id))];
        var line = PeopleLine(state, playlist, people);
        var faces = line + string.Join('|', people.Select(face => face.Picture?.Length));
        if (faces != _faces)
        {
            _faces = faces;
            PeopleButton.Content = Kit.Row(10, Face.Stack(people, 28, 5), Kit.Text(line));
            AutomationProperties.SetName(PeopleButton, $"People: {line}");
        }

        PeopleButton.Visibility = Visibility.Visible;
        InviteButton.Visibility = playlist.IsMine ? Visibility.Visible : Visibility.Collapsed;
        MoreButton.Visibility = Visibility.Visible;
        PlayButton.Visibility = ShuffleButton.Visibility = DownloadButton.Visibility = _songs.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Offline.IsOpen = CloudHost.Friends?.IsOffline == true;
        Empty.Visibility = _songs.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        if (model.IsUnreadable)
            Empty.Show("This playlist couldn't be opened", "Try again in a moment.", "\uE783", "Try again", model.Read);
        else if (_songs.Length == 0)
            Empty.Show(model.IsLoaded ? "Nothing in it yet" : "Opening…", model.IsLoaded ? "Add songs from any song's menu: right-click a song and choose Add to playlist." : "", "\uE8FD",
                "Find songs", () => App.Shell?.SearchFor(string.Empty));
        if (MoreButton.Flyout is null) { MoreButton.Flyout = new MenuFlyout(); MoreButton.Flyout.Opening += (_, _) => BuildMore((MenuFlyout)MoreButton.Flyout); }
    }

    private void Say(string title, string text)
    {
        _rows.Clear();
        _songs = [];
        PlayButton.Visibility = ShuffleButton.Visibility = DownloadButton.Visibility = InviteButton.Visibility = PeopleButton.Visibility = MoreButton.Visibility = HeroSummary.Visibility = Visibility.Collapsed;
        HeroDetail.Text = "";
        Empty.Visibility = Visibility.Visible;
        Empty.Show(title, text, "\uE902", "Back to Friends", () => FriendsUi.Go(new("friends")));
    }

    /// <summary>Puts the list in step row by row, so a friend's change moves what it changed and the page stays where it is.</summary>
    private void Keep(SharedSongRow[] rows)
    {
        if (_rows.SequenceEqual(rows)) return;
        for (var i = 0; i < rows.Length; i++)
        {
            if (i < _rows.Count && _rows[i].Id == rows[i].Id) { if (_rows[i] != rows[i]) _rows[i] = rows[i]; continue; }
            var found = -1;
            for (var j = i + 1; j < _rows.Count; j++) if (_rows[j].Id == rows[i].Id) { found = j; break; }
            if (found >= 0) { _rows.RemoveAt(found); _rows.Insert(i, rows[i]); } else _rows.Insert(i, rows[i]);
        }

        while (_rows.Count > rows.Length) _rows.RemoveAt(_rows.Count - 1);
    }

    private static string PeopleLine(FriendsState state, SharedPlaylist playlist, Face[] people)
    {
        string[] others = [.. people.Where(face => face.Id != state.Me.Account).Select(face => face.FirstName)];
        var who = others.Length switch { 0 => "Only you so far", 1 => $"You and {others[0]}", 2 => $"You, {others[0]} and {others[1]}", var n => $"You, {others[0]} and {n - 1} others" };
        var asked = playlist.Invited.Except(playlist.Everyone).Count();
        return asked == 0 ? who : $"{who} · {asked} invited";
    }

    // MARK: Doing things

    private void BuildMore(MenuFlyout menu)
    {
        menu.Items.Clear();
        if (Find(_id) is not { } playlist || _model is not { } model) return;
        var queue = SongMenu.Item("Add to queue", "\uE71C", () => PlaybackService.Instance.AddToQueue(_songs));
        queue.IsEnabled = _songs.Length > 0;
        menu.Items.Add(queue);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(SongMenu.Item("People…", "\uE902", () => _ = FriendDialogs.PeopleAsync(_id)));
        menu.Items.Add(SongMenu.Item("Edit details…", "\uE70F", async () =>
        {
            if (await FriendDialogs.EditPlaylistAsync(model.Name, model.Summary) is var (name, summary)) model.Edit(new SharedPlaylistEdit.Rename(name, summary));
        }));
        menu.Items.Add(SongMenu.Item("Save a copy", "\uE74E", () =>
        {
            App.Library.CreatePlaylist(model.Name, _songs);
            App.Shell?.Note($"Saved “{model.Name}” to your playlists.");
        }));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(playlist.IsMine
            ? SongMenu.Item("Delete for everyone…", "\uE74D", () => _ = EndAsync($"Delete “{model.Name}” for everyone?", "It goes away for everyone in it. Copies they saved stay.", "Delete", "playlist_delete"))
            : SongMenu.Item("Leave playlist…", "\uE8BB", () => _ = EndAsync($"Leave “{model.Name}”?", "The songs you added stay. Someone has to invite you again to come back.", "Leave", "playlist_leave")));
    }

    private async Task EndAsync(string title, string text, string action, string call)
    {
        if (!await Dialogs.ConfirmAsync(title, text, action) || CloudHost.Friends is not { } friends) return;
        _isLeaving = true;
        var outcome = await friends.PerformAsync(call, new() { ["playlist"] = _id });
        if (outcome.IsRefused)
        {
            _isLeaving = false;
            App.Shell?.Note(outcome.Problem!);
            return;
        }

        if (outcome.IsWaiting) App.Shell?.Note("It's done once you're back online.");
        FriendsUi.Go(new("friends"));
    }

    private IEnumerable<MenuFlyoutItemBase> RowActions(Song song)
    {
        if (_model is not { } model || _pressed is not { } row) yield break;
        var at = Array.FindIndex(model.Rows, r => r.Id == row);
        if (at < 0) yield break;
        // The neighbours as they are now: a friend can change the list while the menu is open.
        var above = at > 0 ? model.Rows[at - 1].Id : null;
        var below = at + 2 < model.Rows.Length ? model.Rows[at + 2].Id : null;
        var up = SongMenu.Item("Move up", "\uE74A", () => model.Edit(new SharedPlaylistEdit.Move([row], above)));
        up.IsEnabled = above is not null;
        yield return up;
        var down = SongMenu.Item("Move down", "\uE74B", () => model.Edit(new SharedPlaylistEdit.Move([row], below)));
        down.IsEnabled = at < model.Rows.Length - 1;
        yield return down;
        yield return SongMenu.Item("Remove for everyone", "\uE738", () => model.Edit(new SharedPlaylistEdit.Remove([row])));
    }

    /// <summary>The row the menu was opened on: a song can be in the list twice.</summary>
    private string? _pressed;

    private void OnDragStarting(object sender, DragItemsStartingEventArgs e)
    {
        if (_model is not null) _model.IsDragged = true;
    }

    private void OnDragCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        if (_model is not { } model) return;
        if (args.Items.FirstOrDefault() is SharedSongRow moved && _rows.IndexOf(moved) is var at and >= 0 && at != Array.FindIndex(model.Rows, r => r.Id == moved.Id))
            model.Edit(new SharedPlaylistEdit.Move([moved.Id], at + 1 < _rows.Count ? _rows[at + 1].Id : null));
        model.IsDragged = false;
    }

    private void OnTrackClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SharedSongRow row) _ = PlaybackService.Instance.PlayNowAsync(row.Song, _songs);
    }

    private void OnPlayClick(object sender, RoutedEventArgs e) { if (_songs.Length > 0) _ = PlaybackService.Instance.PlayNowAsync(_songs[0], _songs); }
    private void OnShuffleClick(object sender, RoutedEventArgs e) => _ = PlaybackService.Instance.ShuffleAsync(_songs);
    private void OnPeopleClick(object sender, RoutedEventArgs e) => _ = FriendDialogs.PeopleAsync(_id);
    private void OnInviteClick(object sender, RoutedEventArgs e) { if (Find(_id) is { } playlist) _ = FriendDialogs.InviteToPlaylistAsync(playlist); }
}
