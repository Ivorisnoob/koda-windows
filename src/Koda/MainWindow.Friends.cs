using Koda.Core.Cloud;
using Koda.Friends;
using Koda.Helpers;
using Koda.Interop;
using Koda.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Koda;

/// <summary>Friends in the window: their place in the sidebar, the room beside the page and its
/// button in the title bar, and what comes in while it is open.</summary>
public sealed partial class MainWindow
{
    private const double RoomWidth = 340;
    /// <summary>Under this the room lies over the page instead of beside it.</summary>
    private const double RoomBeside = 860;

    private RoomPanel? _roomPanel;
    private bool _roomShown;
    /// <summary>The room and who was in it when it was last looked at, to say who came and went.</summary>
    private (string Room, Dictionary<string, string> People)? _inRoom;
    private readonly List<FriendsNotice> _notices = [];
    /// <summary>The notice that is up.</summary>
    private FriendsNotice? _notice;
    private DispatcherQueueTimer? _noticeTimer;
    private bool _noticeUp;
    private string _sharedSignature = "";
    private readonly List<NavigationViewItem> _sharedItems = [];
    private string? _roomButtonDrawn;
    private bool _asksWayOut;

    /// <summary>Koda is the window in front: a bar in it says what a notification would.</summary>
    internal bool IsInFront { get; private set; } = true;

    /// <summary>Where a screen reader hears what changes without being asked for.</summary>
    internal FrameworkElement Speaker => Nav;

    /// <summary>The watch page is open.</summary>
    internal bool IsWatching => ContentFrame.Content is Pages.VideoWatchPage;

    private void StartFriends(DispatcherQueue dispatch)
    {
        _noticeTimer = dispatch.CreateTimer();
        _noticeTimer.IsRepeating = false;
        _noticeTimer.Tick += (_, _) => NextNotice();
        CloudHost.FriendsChanged += FriendsChanged;
        CloudHost.RoomChanged += RoomChanged;
        CloudHost.FriendsHappened += happened => { if (FriendsUi.Notice(happened) is { } notice) Show(notice); };
        CloudHost.RoomNoted += note => Note(FriendsUi.Words(note));
        CloudHost.RoomReacted += reaction => Floating.Show(ReactionLayer, reaction);
        CloudHost.RoomWayOut += (title, leave) => _ = AskWayOutAsync(title, leave);
        CloudHost.Changed += () => dispatch.TryEnqueue(FriendsChanged);
        Activated += (_, args) => IsInFront = args.WindowActivationState != WindowActivationState.Deactivated;
        PageHost.SizeChanged += (_, _) => PlaceRoom();
        // An invite link can start Koda: it is asked about once there is a window to ask in.
        PageHost.Loaded += (_, _) => FriendDialogs.GoOn();
        FriendsChanged();
    }

    private void FriendsChanged()
    {
        var state = FriendsUi.State;
        SetBadge(FriendsItem, state.Waiting + state.Unseen);
        AutomationProperties.SetName(FriendsItem, state.Waiting + state.Unseen is > 0 and var waiting ? $"Friends, {waiting} new" : "Friends");
        TogetherButton.Visibility = FriendsUi.CanSend ? Visibility.Visible : Visibility.Collapsed;
        RebuildSharedPlaylists(state);
        RoomChanged();
        FriendDialogs.GoOn();
    }

    /// <summary>Playlists kept with friends, among the listener's own.</summary>
    private void RebuildSharedPlaylists(FriendsState state)
    {
        var signature = string.Join('|', state.Playlists.Select(p => p.Id + p.Name));
        if (signature == _sharedSignature) return;
        _sharedSignature = signature;
        foreach (var old in _sharedItems) Nav.MenuItems.Remove(old);
        _sharedItems.Clear();
        // Last of the list, before New Playlist: the listener's own are put in from above.
        var at = Nav.MenuItems.IndexOf(NewPlaylistItem);
        foreach (var playlist in state.Playlists)
        {
            var item = new NavigationViewItem { Content = playlist.Name, Tag = $"shared:{playlist.Id}", Icon = new FontIcon { Glyph = "\uE902" } };
            ToolTipService.SetToolTip(item, $"{playlist.Name}, shared with friends");
            Nav.MenuItems.Insert(at++, item);
            _sharedItems.Add(item);
        }

        if (_currentTag is { } tag && tag.StartsWith("shared:", StringComparison.Ordinal)) SelectTag(tag);
    }

    // MARK: The room

    private void OnTogetherClick(object sender, RoutedEventArgs e)
    {
        if (CloudHost.Room is { Room: not null } or { Joining: not null }) ShowRoom(!_roomShown); else FriendsUi.StartRoom([]);
    }

    private void OnRoomClick(object sender, RoutedEventArgs e) => ShowRoom(!_roomShown);

    internal void ShowRoom(bool shown)
    {
        shown = shown && CloudHost.Room is { Room: not null } or { Joining: not null };
        if (shown && _roomPanel is null)
        {
            _roomPanel = new RoomPanel();
            _roomPanel.CloseRequested += () => ShowRoom(false);
        }

        _roomShown = shown;
        // Out of the tree while hidden, so it does nothing.
        RoomHost.Child = shown ? _roomPanel : null;
        PlaceRoom();
    }

    private void PlaceRoom()
    {
        RoomHost.Visibility = _roomShown ? Visibility.Visible : Visibility.Collapsed;
        var beside = PageHost.ActualWidth >= RoomBeside;
        RoomHost.Width = Math.Min(RoomWidth, Math.Max(240, PageHost.ActualWidth));
        Grid.SetColumn(RoomHost, beside ? 1 : 0);
        RoomHost.HorizontalAlignment = HorizontalAlignment.Right;
    }

    private void RoomChanged()
    {
        var room = CloudHost.Room;
        var here = room?.Room ?? room?.Joining;
        if (here is null)
        {
            _inRoom = null;
            if (_roomShown) ShowRoom(false);
        }
        else if (room!.Room is { IsJoined: true } joined)
        {
            var people = joined.Others.ToDictionary(p => p.Id, p => FriendsText.FirstName(p.Name));
            if (_inRoom is { } before && before.Room == joined.Id)
            {
                string[] came = [.. people.Where(p => !before.People.ContainsKey(p.Key)).Select(p => p.Value)];
                string[] went = [.. before.People.Where(p => !people.ContainsKey(p.Key)).Select(p => p.Value)];
                if (came.Length > 0) Note($"{string.Join(" and ", came)} joined.");
                else if (went.Length > 0) Note($"{string.Join(" and ", went)} left.");
            }

            _inRoom = (joined.Id, people);
            // Joined from somewhere else: the notice that asked has its answer.
            _notices.RemoveAll(notice => notice.Place.Kind == "join" && notice.Place.Id == joined.Id);
            if (_notice?.Place is { Kind: "join" } asked && asked.Id == joined.Id) CloseNotice();
        }

        DrawRoomButton(room, here);
    }

    /// <summary>The room, wherever the listener is in the app: the faces in it, and what is new in its chat.</summary>
    private void DrawRoomButton(CloudRoom? room, Room? here)
    {
        RoomButton.Visibility = here is null ? Visibility.Collapsed : Visibility.Visible;
        if (room is null || here is null)
        {
            if (_roomButtonDrawn is null) return;
            _roomButtonDrawn = null;
            UpdateTitleBarRegions();
            return;
        }

        Face[] others = [.. (here.Others.Any() ? here.Others : here.Members).Select(Face.Of)];
        var label = room.Room is null ? "Joining" : room.IsHeld ? "Paused here" : room.Unplayable is not null ? "Won't play here"
            : !here.Others.Any() ? "Only you" : here.Others.Count() == 1 ? $"With {others[0].FirstName}" : $"{here.Members.Count} together";
        var drawn = $"{label}{room.Unread}{string.Join('|', others.Select(f => f.Id + f.Picture?.Length))}";
        if (drawn == _roomButtonDrawn) return;
        _roomButtonDrawn = drawn;
        var unread = room.Unread > 0 ? new InfoBadge { Value = room.Unread } : null;
        RoomButton.Content = Kit.Row(8, Face.Stack(others, 20, 3), new TextBlock { Text = label, FontSize = 12 }, unread);
        AutomationProperties.SetName(RoomButton, $"{(here.Title.Length == 0 ? "Room" : here.Title)}, {label}{(room.Unread > 0 ? $", {room.Unread} unread" : "")}");
        // Its size is known after the next layout, and its place in the title bar takes clicks from then on.
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, UpdateTitleBarRegions);
    }

    /// <summary>Playing something of their own while the host picks: that means leaving the room.</summary>
    private async Task AskWayOutAsync(string title, Action leave)
    {
        if (_asksWayOut) return;
        _asksWayOut = true;
        try
        {
            var host = CloudHost.Room?.Room?.HostName is { Length: > 0 } name ? FriendsText.FirstName(name) : "the host";
            if (await Dialogs.ConfirmAsync("Leave the room?", $"Only {host} picks what plays in there. To play {(title.Length == 0 ? "this" : $"“{title}”")} here, you leave the room.", "Leave and play")) leave();
        }
        finally { _asksWayOut = false; }
    }

    // MARK: Notices

    private void Show(FriendsNotice notice)
    {
        if (!IsInFront && notice.Notifies) Notifications.FromFriend(notice, Profiles.Roster.ActiveId);
        // Asked into the room this PC is in already, by the answer that let it in.
        if (notice.Place.Kind == "join" && CloudHost.Room?.Room?.Id == notice.Place.Id) return;
        _notices.RemoveAll(waiting => waiting.Key == notice.Key);
        _notices.Add(notice);
        if (_noticeUp || _noticeTimer is null) return;
        // Those of one answer from the server come together.
        _noticeUp = true;
        _noticeTimer.Interval = TimeSpan.FromMilliseconds(250);
        _noticeTimer.Start();
    }

    private void NextNotice()
    {
        FriendNotice.IsOpen = false;
        _notice = null;
        if (_notices.Count == 0) { _noticeUp = false; return; }
        FriendsNotice next;
        if (_notices.Count > 2)
        {
            var onlyItems = _notices.All(notice => notice.Place.Kind == "received");
            next = new(null, onlyItems ? $"{_notices.Count} things sent to you" : $"{_notices.Count} things from your friends", "", onlyItems ? new("received") : new("friends"), "several");
            _notices.Clear();
        }
        else
        {
            next = _notices[0];
            _notices.RemoveAt(0);
        }

        _notice = next;
        FriendNotice.Title = next.Title;
        FriendNotice.Message = next.Text;
        FriendNotice.IconSource = next.Face?.Picture is { } picture && Pictures.Of(picture) is { } image ? new ImageIconSource { ImageSource = image } : new FontIconSource { Glyph = "\uE902" };
        FriendNotice.ActionButton = Kit.Button(next.Action, null, () => { CloseNotice(); FriendsUi.Go(next.Place); });
        FriendNotice.IsOpen = true;
        _noticeTimer!.Interval = TimeSpan.FromSeconds(7);
        _noticeTimer.Start();
    }

    // Once the bar has closed itself: opened again for the next notice within its own click, it would close that one too.
    private void OnNoticeClosed(InfoBar sender, object args) => DispatcherQueue.TryEnqueue(CloseNotice);

    private void CloseNotice()
    {
        FriendNotice.IsOpen = false;
        _noticeTimer?.Stop();
        NextNotice();
    }

    /// <summary>A notification was clicked: to what it was about, if this is still the profile it came for.</summary>
    internal void OpenFriendsPlace(string profile, string place)
    {
        ShowFromTray();
        if (FriendsPlace.Read(place) is not { } to) return;
        if (profile != Profiles.Roster.ActiveId.ToString()) { Note("That was for another profile. Switch to it to see it."); return; }
        FriendsUi.Go(to);
    }
}
