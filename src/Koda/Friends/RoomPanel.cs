using System.Collections.ObjectModel;
using Koda.Core;
using Koda.Core.Cloud;
using Koda.Helpers;
using Koda.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Koda.Friends;

/// <summary>A row of the room's queue, as the list draws it.</summary>
public sealed record RoomSongRow(string Id, string Title, string Subtitle, Artwork? Artwork);

/// <summary>
/// The room this PC is in, beside whatever page is open: who is here, what plays, what comes next
/// with who added it, and the chat.
/// </summary>
internal sealed class RoomPanel : Grid
{
    /// <summary>What is one click away; the room takes any.</summary>
    private static readonly string[] Reactions = ["❤️", "🔥", "😂", "🎉", "👏", "😮"];

    private readonly TextBlock _title = Kit.Strong("", 1);
    private readonly TextBlock _host = Kit.Caption("", 1);
    private readonly Button _more;
    private readonly StackPanel _people = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly StackPanel _state;
    private readonly TextBlock _stateText = Kit.Text("");
    private readonly Button _stateButton;
    private readonly Grid _now;
    private readonly ContentControl _cover = new();
    private readonly TextBlock _nowTitle = Kit.Strong("", 1);
    private readonly TextBlock _nowArtist = Kit.Caption("", 1);
    private readonly ActivityBar _bar = new();
    private readonly SelectorBar _tabs = new();
    private readonly SelectorBarItem _nextTab = new() { Text = "Up next" };
    private readonly SelectorBarItem _chatTab = new() { Text = "Chat" };
    private readonly ListView _queue;
    private readonly TextBlock _nothing = Kit.Caption("");
    private readonly ObservableCollection<RoomSongRow> _rows = [];
    private readonly ScrollViewer _chat;
    private readonly StackPanel _lines = new() { Spacing = 4, Padding = new Thickness(16, 8, 16, 8) };
    private readonly TextBlock _noChat = Kit.Caption("Say something about what's on. The chat is only for those in the room, and goes with it.");
    private readonly TextBox _message;
    private readonly Button _send;
    private readonly Grid _write;
    private readonly Grid _room = new();
    private readonly StackPanel _joining = new() { Spacing = 12, Padding = new Thickness(24, 48, 24, 24) };
    private readonly DispatcherTimer _settle = new() { Interval = TimeSpan.FromSeconds(4) };
    private string? _onNow, _drawnPeople, _drawnJoining, _lastLine, _roomId;
    /// <summary>Rows as they were just dragged, until the host's next word has them so.</summary>
    private string[]? _dragged;
    private long _draggedAt;
    private bool _isDragging;

    public event Action? CloseRequested;

    public RoomPanel()
    {
        Style = Themed.Ground("SolidBackgroundFillColorBaseBrush", "Grid");
        AutomationProperties.SetName(this, "Room");
        AutomationProperties.SetHeadingLevel(_title, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);

        _more = Kit.IconButton("\uE712", "Room options", size: 32);
        var menu = new MenuFlyout();
        menu.Opening += (_, _) => FillMenu(menu);
        _more.Flyout = menu;
        var close = Kit.IconButton("\uE711", "Hide the room", () => CloseRequested?.Invoke(), 32);
        var header = Kit.Columns(4, (1, Kit.Stack(0, _title, _host)), (null, _more), (null, close));
        header.Margin = new Thickness(16, 10, 8, 4);

        var people = new ScrollViewer
        {
            Content = _people, HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(12, 4, 12, 8),
        };

        _stateButton = Kit.Button("Rejoin", null, () => CloudHost.Room?.Rejoin(), accent: true);
        _stateButton.HorizontalAlignment = HorizontalAlignment.Left;
        _state = Kit.Stack(8, _stateText, _stateButton);
        _state.Style = Themed.Ground("SubtleFillColorSecondaryBrush", "StackPanel");
        _state.CornerRadius = new CornerRadius(8);
        _state.Padding = new Thickness(12, 10, 12, 10);
        _state.Margin = new Thickness(16, 0, 16, 8);

        _now = Kit.Columns(12, (null, _cover), (1, Kit.Stack(2, _nowTitle, _nowArtist, _bar)));
        _now.Margin = new Thickness(16, 0, 16, 8);

        var reactions = new Grid { Margin = new Thickness(12, 0, 12, 4) };
        foreach (var emoji in Reactions)
        {
            var button = new Button
            {
                Content = new TextBlock { Text = emoji, FontSize = 20 }, HorizontalAlignment = HorizontalAlignment.Stretch, Height = 40, Padding = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0),
            };
            AutomationProperties.SetName(button, $"React with {emoji}");
            button.Click += (_, _) => CloudHost.Room?.React(emoji);
            reactions.ColumnDefinitions.Add(new ColumnDefinition());
            SetColumn(button, reactions.ColumnDefinitions.Count - 1);
            reactions.Children.Add(button);
        }

        _tabs.Items.Add(_nextTab);
        _tabs.Items.Add(_chatTab);
        _tabs.SelectedItem = _nextTab;
        _tabs.SelectionChanged += (_, _) => { Draw(); if (IsChat) ToEnd(); };
        _tabs.Margin = new Thickness(4, 0, 4, 0);

        _queue = new ListView
        {
            ItemsSource = _rows, SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true, AllowDrop = true,
            ItemTemplate = Kit.Res<DataTemplate>("CardRowTemplate"), ItemContainerStyle = Kit.Res<Style>("CatalogRowStyle"), Padding = new Thickness(4, 0, 4, 12),
        };
        AutomationProperties.SetName(_queue, "Up next in the room");
        _queue.ItemClick += (_, args) => { if (CloudHost.Room is { CanControl: true } room && Find(args.ClickedItem) is { } row) room.PlayNow(row); };
        _queue.ContextRequested += OnRowMenu;
        _queue.DragItemsStarting += (_, _) => _isDragging = true;
        _queue.DragItemsCompleted += (_, args) =>
        {
            _isDragging = false;
            if (args.Items.FirstOrDefault() is RoomSongRow moved) Move(moved.Id, _rows.IndexOf(moved));
            Draw();
        };
        _nothing.Margin = new Thickness(16, 12, 16, 12);
        _nothing.VerticalAlignment = VerticalAlignment.Top;

        _chat = new ScrollViewer { Content = _lines };
        AutomationProperties.SetName(_chat, "Chat");
        _noChat.Margin = new Thickness(16, 12, 16, 12);
        _noChat.VerticalAlignment = VerticalAlignment.Top;
        _message = Kit.Box(null, "Message", FriendsText.ChatBytes);
        _message.TextWrapping = TextWrapping.Wrap;
        _message.MaxHeight = 96;
        _send = Kit.IconButton("\uE724", "Send", Say, 32);
        _send.IsEnabled = false;
        _message.TextChanged += (_, _) => _send.IsEnabled = _message.Text.Trim().Length > 0;
        _message.KeyDown += (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter) { args.Handled = true; Say(); } };
        _write = Kit.Columns(6, (1, _message), (null, _send));
        _write.Margin = new Thickness(16, 8, 10, 12);

        FrameworkElement[] parts = [header, people, _state, _now, reactions, _tabs];
        foreach (var part in parts)
        {
            _room.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            SetRow(part, _room.RowDefinitions.Count - 1);
            _room.Children.Add(part);
        }

        _room.RowDefinitions.Add(new RowDefinition());
        _room.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        foreach (var part in new FrameworkElement[] { _queue, _nothing, _chat, _noChat }) { SetRow(part, parts.Length); _room.Children.Add(part); }
        SetRow(_write, parts.Length + 1);
        _room.Children.Add(_write);
        Children.Add(_room);
        Children.Add(_joining);

        // The host has said how the queue is now, or never will.
        _settle.Tick += (_, _) => { _settle.Stop(); _dragged = null; Draw(); };
        Loaded += (_, _) => { CloudHost.RoomChanged += Draw; CloudHost.FriendsChanged += Draw; Draw(); };
        Unloaded += (_, _) =>
        {
            CloudHost.RoomChanged -= Draw;
            CloudHost.FriendsChanged -= Draw;
            _settle.Stop();
            if (CloudHost.Room is { } room) room.IsChatOnScreen = false;
        };
    }

    private bool IsChat => _tabs.SelectedItem == _chatTab;
    private static Visibility Any(bool any) => any ? Visibility.Visible : Visibility.Collapsed;
    private static CloudRoom.Row? Find(object? row) => row is RoomSongRow shown ? CloudHost.Room?.UpNext.FirstOrDefault(r => r.Id == shown.Id) : null;

    /// <summary>Straight to the chat, from a line that came in.</summary>
    public void ShowChat() => _tabs.SelectedItem = _chatTab;

    private void Draw()
    {
        if (CloudHost.Room is not { } room) return;
        var here = room.Room;
        _room.Visibility = Any(here is not null);
        _joining.Visibility = Any(here is null && room.Joining is not null);
        if (here is null)
        {
            if (room.Joining is { } joining) DrawJoining(room, joining);
            return;
        }

        if (_roomId != here.Id)
        {
            _roomId = here.Id;
            (_lastLine, _dragged, _drawnPeople, _onNow) = (null, null, null, null);
            _lines.Children.Clear();
            _message.Text = "";
        }

        var state = FriendsUi.State;
        _title.Text = here.Title.Length > 0 ? here.Title : "Your room";
        _host.Text = here.IsHosting ? "You're hosting" : $"Hosted by {FriendsText.FirstName(here.HostName ?? "a friend")}";
        DrawPeople(state, here);
        DrawState(room, here);
        DrawNow(state, room, here);
        DrawQueue(state, room, here);
        DrawChat(state, here);

        _chatTab.Text = room.Unread > 0 && !IsChat ? $"Chat ({room.Unread})" : "Chat";
        _queue.Visibility = Any(!IsChat);
        _nothing.Visibility = Any(!IsChat && _rows.Count == 0);
        _chat.Visibility = _write.Visibility = Any(IsChat);
        _noChat.Visibility = Any(IsChat && here.Chat.Count == 0);
        room.IsChatOnScreen = IsChat && Visibility == Visibility.Visible;
    }

    private void DrawJoining(CloudRoom room, Room joining)
    {
        var drawn = $"{joining.Id}{joining.Title}{joining.Members.Count}";
        if (drawn == _drawnJoining && _joining.Children.Count > 0) return;
        _drawnJoining = drawn;
        _joining.Children.Clear();
        var ring = new ProgressRing { Width = 24, Height = 24 };
        AutomationProperties.SetName(ring, "Joining");
        foreach (var part in new FrameworkElement[]
        {
            Face.Stack([.. joining.Members.Select(Face.Of)], 48), Kit.Strong($"Joining {(joining.Title.Length == 0 ? "the room" : joining.Title)}"),
            Kit.Caption($"{FriendsText.FirstName(joining.HostName ?? "The host")}'s device lets you in."), ring, Kit.Button("Cancel", null, () => room.Leave()),
        })
        {
            part.HorizontalAlignment = HorizontalAlignment.Center;
            _joining.Children.Add(part);
        }
    }

    // MARK: Who is here

    private void DrawPeople(FriendsState state, Room here)
    {
        var drawn = string.Join('|', here.Members.Select(m => $"{m.Id}{m.Name}{m.Picture?.Length}")) + "/" + string.Join('|', here.Invited) + here.Host + here.IsHosting + state.Friends.Count;
        if (drawn == _drawnPeople) return;
        _drawnPeople = drawn;
        _people.Children.Clear();
        foreach (var member in here.Members)
        {
            var isHost = member.Id == here.Host;
            var cell = Person(Face.Of(member).Draw(44), member.IsMe ? "You" : FriendsText.FirstName(member.Name), isHost ? "Host" : null);
            var canGive = here.IsHosting && !member.IsMe;
            if (!canGive && state.Find(member.Id) is null) continue;
            var menu = new MenuFlyout();
            if (canGive) menu.Items.Add(SongMenu.Item($"Make {FriendsText.FirstName(member.Name)} the host", "\uE8D7", () => CloudHost.Friends?.Send("room_give_host", new() { ["account_id"] = member.Id })));
            if (state.Find(member.Id) is not null) menu.Items.Add(SongMenu.Item($"Show {FriendsText.FirstName(member.Name)}", "\uE77B", () => FriendsUi.OpenFriend(member.Id)));
            cell.Flyout = menu;
        }

        foreach (var id in here.Invited.Where(id => here.Member(id) is null))
        {
            var face = Face.Of(state, id);
            var picture = face.Draw(44);
            picture.Opacity = 0.45;
            Person(picture, face.FirstName, "Invited");
        }

        if (here.IsHosting)
            Person(new Border { Width = 44, Height = 44, CornerRadius = new CornerRadius(22), Style = Themed.Ground("SubtleFillColorSecondaryBrush"), Child = Kit.Icon("\uE710", 16) }, "Invite", null,
                () => _ = FriendDialogs.InviteToRoomAsync());
    }

    private Button Person(FrameworkElement picture, string name, string? note, Action? click = null)
    {
        picture.HorizontalAlignment = HorizontalAlignment.Center;
        var label = Kit.Text(name, "CaptionTextBlockStyle", lines: 1);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        var under = note is null ? null : Kit.Caption(note, 1);
        if (under is not null) under.HorizontalAlignment = HorizontalAlignment.Center;
        var cell = Kit.Pressable(Kit.Stack(2, picture, label, under), note is null ? name : $"{name}, {note}", click ?? (() => { }), 4);
        cell.Width = 72;
        cell.VerticalAlignment = VerticalAlignment.Top;
        _people.Children.Add(cell);
        return cell;
    }

    // MARK: What is on

    /// <summary>Why this PC isn't playing what the room does, or why nobody hears anything, with the way out of it.</summary>
    private void DrawState(CloudRoom room, Room here)
    {
        var (text, action) = room.IsHeld ? ("Paused here. The room plays on.", "Rejoin")
            : room.Unplayable is not null ? ("This one won't play here. You're back with everyone at the next.", "Try again")
            : room.IsOnlyHere ? ("Live streams can't be shared. Everyone is back with you once something else is on.", null)
            : room.OnNow is null ? (here.IsHosting ? "Play something, and everyone hears it." : $"Waiting for {FriendsText.FirstName(here.HostName ?? "the host")} to play something.", null)
            : here.IsHosting && !here.Others.Any() ? (here.Invited.Count > 0 ? "Nobody has come in yet. They can join as long as the room is on." : "It's only you here. Invite someone.", (string?)null)
            : ("", null);
        if (_stateText.Text != text && text.Length > 0) Kit.Announce(text);
        _stateText.Text = text;
        _state.Visibility = Any(text.Length > 0);
        _stateButton.Visibility = Any(action is not null);
        if (action is null) return;
        _stateButton.Content = action;
        AutomationProperties.SetName(_stateButton, action);
    }

    private void DrawNow(FriendsState state, CloudRoom room, Room here)
    {
        var now = room.OnNow;
        _now.Visibility = Any(now is not null);
        if (now is null) { _onNow = null; _bar.Fraction = null; return; }
        if (_onNow != now.Id + now.Item.Id) { _onNow = now.Id + now.Item.Id; _cover.Content = Items.Cover(now.Item, 56); }
        _nowTitle.Text = now.Item.Title;
        _nowArtist.Text = Byline(state, here, now);
        var said = here.Playback;
        _bar.Fraction = said?.Current?.Id == now.Id && now.Item.DurationMs is > 0 and var length ? server => Math.Clamp(said.Position(server) * 1000 / length, 0, 1) : null;
    }

    private static string Byline(FriendsState state, Room here, CloudRoom.Row row) => string.Join(" · ", new[]
    {
        row.Item.Artist, row.AddedBy is { } by && by != here.Host ? $"Added by {(by == state.Me.Account ? "you" : Face.Of(state, by).FirstName)}" : "",
    }.Where(s => s.Length > 0));

    // MARK: Up next

    private void DrawQueue(FriendsState state, CloudRoom room, Room here)
    {
        if (_isDragging) return;
        if (_dragged is not null && here.Playback?.Version != _draggedAt) { _dragged = null; _settle.Stop(); }
        var rows = room.UpNext.Select(row => new RoomSongRow(row.Id, row.Item.Title, Byline(state, here, row), Items.Artwork(row.Item)));
        if (_dragged is { } order) rows = rows.OrderBy(row => Array.IndexOf(order, row.Id) is var at and >= 0 ? at : int.MaxValue);
        RoomSongRow[] now = [.. rows];
        for (var i = 0; i < now.Length; i++)
        {
            if (i < _rows.Count && _rows[i].Id == now[i].Id) { if (_rows[i] != now[i]) _rows[i] = now[i]; continue; }
            var found = -1;
            for (var j = i + 1; j < _rows.Count; j++) if (_rows[j].Id == now[i].Id) { found = j; break; }
            if (found >= 0) _rows.RemoveAt(found);
            _rows.Insert(i, now[i]);
        }

        while (_rows.Count > now.Length) _rows.RemoveAt(_rows.Count - 1);
        _queue.CanDragItems = _queue.CanReorderItems = room.CanControl;
        _nothing.Text = room.CanControl ? "Nothing up next. Add songs from any song's menu, and everyone hears them." : "Nothing up next.";
    }

    private void Move(string id, int to)
    {
        if (CloudHost.Room is not { } room || room.UpNext.FirstOrDefault(row => row.Id == id) is not { } row || to < 0) return;
        // The host's own player has it at once; anyone else waits for the host.
        if (room.IsFollowing)
        {
            var ids = room.UpNext.Select(r => r.Id).Where(other => other != id).ToList();
            ids.Insert(Math.Min(to, ids.Count), id);
            (_dragged, _draggedAt) = ([.. ids], room.Room?.Playback?.Version ?? 0);
            _settle.Stop();
            _settle.Start();
        }

        room.Move(row, to);
    }

    private void OnRowMenu(UIElement sender, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs args)
    {
        var context = (args.OriginalSource as FrameworkElement)?.DataContext ?? (args.OriginalSource as ListViewItem)?.Content;
        if (CloudHost.Room is not { } room || Find(context as RoomSongRow ?? (args.OriginalSource as ListViewItem)?.Content) is not { } row) return;
        args.Handled = true;
        var menu = new MenuFlyout();
        if (room.CanControl)
        {
            menu.Items.Add(SongMenu.Item("Play now", "\uE768", () => room.PlayNow(row)));
            menu.Items.Add(SongMenu.Item("Play next", "\uE8A5", () => { Move(row.Id, 0); Draw(); }));
            menu.Items.Add(SongMenu.Item("Remove for everyone", "\uE738", () => room.Remove(row)));
        }

        if (row.Item.Kind == "song")
        {
            if (menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
            var song = CloudHost.ToSong(row.Item);
            var liked = App.Library.IsLiked(song);
            menu.Items.Add(SongMenu.Item(liked ? "Remove from Liked" : "Add to Liked", liked ? "\uEB52" : "\uEB51", () => App.Library.ToggleLike(song)));
            menu.Items.Add(SongMenu.PlaylistSubmenu(song));
        }

        if (menu.Items.Count == 0) return;
        if (args.TryGetPosition(_queue, out var at)) menu.ShowAt(_queue, at); else menu.ShowAt((FrameworkElement)args.OriginalSource);
    }

    // MARK: Chat

    private void DrawChat(FriendsState state, Room here)
    {
        if (here.Chat.Count == 0) { _lines.Children.Clear(); _lastLine = null; return; }
        if (here.Chat[^1].Id == _lastLine) return;
        // Only what came since; lines are never changed.
        var from = 0;
        for (var i = here.Chat.Count - 1; i >= 0; i--) if (here.Chat[i].Id == _lastLine) { from = i + 1; break; }
        if (from == 0) _lines.Children.Clear();
        var wasAtEnd = _chat.VerticalOffset >= _chat.ScrollableHeight - 60;
        var isMine = false;
        for (var i = from; i < here.Chat.Count; i++)
        {
            var line = here.Chat[i];
            isMine = line.From == state.Me.Account;
            var continues = i > 0 && here.Chat[i - 1].From == line.From;
            _lines.Children.Add(Bubble(line.Text, Face.Of(state, line.From), isMine, continues));
            if (from > 0 && !isMine && IsChat) Kit.Announce($"{Face.Of(state, line.From).FirstName}: {line.Text}");
        }

        _lastLine = here.Chat[^1].Id;
        if (wasAtEnd || isMine || from == 0) ToEnd();
    }

    private void ToEnd() => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
    {
        _chat.UpdateLayout();
        _chat.ChangeView(null, _chat.ScrollableHeight, null);
    });

    private static StackPanel Bubble(string text, Face face, bool isMine, bool continues)
    {
        var words = Kit.Text(text, brush: isMine ? "TextOnAccentFillColorPrimaryBrush" : null);
        words.IsTextSelectionEnabled = true;
        var bubble = new Border
        {
            Style = Themed.Ground(isMine ? "AccentFillColorDefaultBrush" : "SubtleFillColorSecondaryBrush"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 7, 12, 8),
            MaxWidth = 250, HorizontalAlignment = isMine ? HorizontalAlignment.Right : HorizontalAlignment.Left, Child = words,
        };
        var line = Kit.Stack(3, isMine || continues ? null : Kit.Row(6, face.Draw(20), Kit.Caption(face.FirstName, 1)), bubble);
        line.Margin = new Thickness(0, continues ? 0 : 8, 0, 0);
        AutomationProperties.SetName(bubble, $"{(isMine ? "You" : face.Name)}: {text}");
        return line;
    }

    private void Say()
    {
        var text = _message.Text.Trim();
        if (text.Length == 0) return;
        _message.Text = "";
        CloudHost.Friends?.Send("room_chat", new() { ["text"] = text });
    }

    // MARK: Options

    private static void FillMenu(MenuFlyout menu)
    {
        menu.Items.Clear();
        if (CloudHost.Room is not { Room: { } here } room) return;
        if (here.IsHosting)
        {
            var open = new ToggleMenuFlyoutItem { Text = "Everyone can control", IsChecked = here.IsOpen };
            open.Click += (_, _) => room.SetOpenToAll(open.IsChecked);
            menu.Items.Add(open);
            menu.Items.Add(SongMenu.Item("Invite…", "\uE8FA", () => _ = FriendDialogs.InviteToRoomAsync()));
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(SongMenu.Item("End room…", "\uE8BB", async () =>
            {
                if (await Dialogs.ConfirmAsync("End the room?", "What you're playing plays on for you. To keep the room going without you, make someone else the host first.", "End for everyone"))
                    room.Leave(endingForAll: true);
            }));
            return;
        }

        if (!room.IsHeld && room.CanControl) menu.Items.Add(SongMenu.Item("Pause only here", "\uE769", room.PauseHere));
        menu.Items.Add(SongMenu.Item("Leave room", "\uE8BB", () => room.Leave()));
    }
}

/// <summary>Reactions rising over the window, each from its foot to nowhere in three seconds and a
/// half; where Windows shows no animations they fade in place.</summary>
internal static class Floating
{
    public static void Show(Canvas over, CloudRoom.Reaction reaction)
    {
        var state = FriendsUi.State;
        var face = reaction.IsMine ? null : Face.Of(state, reaction.From);
        var sign = Kit.Stack(-4, new TextBlock { Text = reaction.Emoji, FontSize = 44 }, face?.Draw(22));
        foreach (var part in sign.Children.OfType<FrameworkElement>()) part.HorizontalAlignment = HorizontalAlignment.Center;
        AutomationProperties.SetAccessibilityView(sign, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        // Spread by its number, so several at once don't cover one another.
        var across = reaction.Id * 47 % 100 / 100d;
        Canvas.SetLeft(sign, over.ActualWidth * (0.2 + 0.6 * across));
        var moves = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        Canvas.SetTop(sign, over.ActualHeight * (moves ? 0.8 : 0.45));
        var move = new TranslateTransform();
        sign.RenderTransform = move;
        over.Children.Add(sign);
        var story = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        var fade = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimationUsingKeyFrames();
        foreach (var (at, value) in new[] { (0d, 0d), (0.25, 1), (2.9, 1), (3.5, 0) })
            fade.KeyFrames.Add(new Microsoft.UI.Xaml.Media.Animation.LinearDoubleKeyFrame { KeyTime = TimeSpan.FromSeconds(at), Value = value });
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fade, sign);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fade, "Opacity");
        story.Children.Add(fade);
        if (moves)
        {
            var rise = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                From = 0, To = -over.ActualHeight * 0.62, Duration = TimeSpan.FromSeconds(3.5),
                EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut },
            };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(rise, move);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(rise, "Y");
            story.Children.Add(rise);
        }

        story.Completed += (_, _) => over.Children.Remove(sign);
        story.Begin();
        if (face is not null) Kit.Announce($"{face.FirstName} reacted with {reaction.Emoji}");
    }
}
