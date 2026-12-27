using Koda.Core;
using Koda.Core.Cloud;
using Koda.Helpers;
using Koda.Playback;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Koda.Friends;

/// <summary>The pieces Friends' pages, dialogs and the room are put together from in code: text in
/// the type ramp, cards, rows and buttons as Settings and the Koda Cloud page draw theirs.</summary>
internal static class Kit
{
    internal static T Res<T>(string key) => (T)Application.Current.Resources[key];

    private static readonly Dictionary<string, Style> Painted = [];

    /// <summary>
    /// A style that colours an element from the theme it is shown in. A brush read from the app's
    /// resources is Windows' own light or dark one, which is the wrong one when Koda is set to
    /// the other, and it stays that way when the setting changes; a style's theme resource follows.
    /// </summary>
    internal static Style Paint(string target, string? basedOn, params (string Property, string Key)[] colours)
    {
        var name = $"{target} {basedOn} {string.Join(' ', colours.Select(colour => colour.Property + colour.Key))}";
        if (Painted.TryGetValue(name, out var known)) return known;
        var style = (Style)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            $"<Style xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" TargetType=\"{target}\">"
            + string.Concat(colours.Select(colour => $"<Setter Property=\"{colour.Property}\" Value=\"{{ThemeResource {colour.Key}}}\" />")) + "</Style>");
        if (basedOn is not null) style.BasedOn = Res<Style>(basedOn);
        return Painted[name] = style;
    }

    internal static Style TextStyle(string style, string brush) => Paint("TextBlock", style, ("Foreground", brush));
    internal static Style Ground(string brush, string target = "Border") => Paint(target, null, ("Background", brush));

    internal static TextBlock Text(string text, string style = "BodyTextBlockStyle", string? brush = null, int lines = 0) => new()
    {
        Text = text, Style = TextStyle(style, brush ?? "TextFillColorPrimaryBrush"),
        TextWrapping = lines == 1 ? TextWrapping.NoWrap : TextWrapping.Wrap, MaxLines = lines,
        TextTrimming = lines == 0 ? TextTrimming.None : TextTrimming.CharacterEllipsis,
    };

    internal static TextBlock Title(string text)
    {
        var title = Text(text, "SubtitleTextBlockStyle");
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        return title;
    }

    internal static TextBlock Strong(string text, int lines = 0) => Text(text, "BodyStrongTextBlockStyle", lines: lines);
    internal static TextBlock Caption(string text, int lines = 0) => Text(text, "CaptionTextBlockStyle", "TextFillColorSecondaryBrush", lines);

    internal static StackPanel Stack(double spacing, params UIElement?[] children)
    {
        var stack = new StackPanel { Spacing = spacing };
        foreach (var child in children) if (child is not null) stack.Children.Add(child);
        return stack;
    }

    internal static StackPanel Row(double spacing, params UIElement?[] children)
    {
        var row = Stack(spacing, children);
        row.Orientation = Orientation.Horizontal;
        foreach (var child in children) if (child is FrameworkElement element) element.VerticalAlignment = VerticalAlignment.Center;
        return row;
    }

    /// <summary>Columns side by side; a null width is as wide as what is in it, a number is its share of the rest.</summary>
    internal static Grid Columns(double spacing, params (double? Share, FrameworkElement? Child)[] columns)
    {
        var grid = new Grid { ColumnSpacing = spacing };
        foreach (var (share, child) in columns)
        {
            if (child is null) continue;
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = share is { } part ? new GridLength(part, GridUnitType.Star) : GridLength.Auto });
            Grid.SetColumn(child, grid.ColumnDefinitions.Count - 1);
            if (child.VerticalAlignment == VerticalAlignment.Stretch && child is not Border) child.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(child);
        }

        return grid;
    }

    internal static Border Card(UIElement child, double padding = 16) => new()
    {
        Style = Paint("Border", null, ("Background", "CardBackgroundFillColorDefaultBrush"), ("BorderBrush", "CardStrokeColorDefaultBrush")),
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(padding), Child = child,
    };

    internal static Border Divider() => new() { Height = 1, Style = Ground("DividerStrokeColorDefaultBrush") };

    internal static Button Button(string text, string? glyph, Action click, bool accent = false)
    {
        var button = new Button { Content = glyph is null ? text : Label(glyph, text) };
        if (accent) button.Style = Res<Style>("AccentButtonStyle");
        button.Click += (_, _) => click();
        AutomationProperties.SetName(button, text);
        return button;
    }

    internal static StackPanel Label(string glyph, string text) => Row(8, new FontIcon { Glyph = glyph, FontSize = 14 }, new TextBlock { Text = text });

    internal static Button IconButton(string glyph, string name, Action? click = null, double size = 36)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = size > 32 ? 16 : 14 }, Width = size, Height = size, Padding = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0),
        };
        Name(button, name);
        if (click is not null) button.Click += (_, _) => click();
        return button;
    }

    internal static void Name(FrameworkElement element, string name)
    {
        AutomationProperties.SetName(element, name);
        ToolTipService.SetToolTip(element, name);
    }

    /// <summary>A whole card or row to press: no button chrome of its own but the hover and focus of one.</summary>
    internal static Button Pressable(UIElement content, string name, Action click, double padding = 12, bool card = false)
    {
        var button = new Button
        {
            Content = content, Padding = new Thickness(padding), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, CornerRadius = new CornerRadius(8),
        };
        if (card)
        {
            button.Style = Paint("Button", "DefaultButtonStyle", ("Background", "CardBackgroundFillColorDefaultBrush"), ("BorderBrush", "CardStrokeColorDefaultBrush"));
        }
        else
        {
            button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            button.BorderThickness = new Thickness(0);
        }

        button.Click += (_, _) => click();
        AutomationProperties.SetName(button, name);
        return button;
    }

    /// <summary>A title and a line under it, a picture or an icon before them and something to press after.</summary>
    internal static Grid TextRow(FrameworkElement? before, string title, string? detail, FrameworkElement? after = null) => Columns(14,
        (null, before), (1, Stack(1, Text(title, lines: 1), detail is { Length: > 0 } ? Caption(detail, lines: 2) : null)), (null, after));

    internal static FontIcon Icon(string glyph, double size = 16, string brush = "TextFillColorSecondaryBrush") => new() { Glyph = glyph, FontSize = size, Style = Paint("FontIcon", null, ("Foreground", brush)) };

    internal static Border Tile(string glyph) => new()
    {
        Width = 40, Height = 40, CornerRadius = new CornerRadius(8), Style = Ground("SubtleFillColorSecondaryBrush"),
        Child = Icon(glyph, 18, "AccentTextFillColorPrimaryBrush"),
    };

    /// <summary>What a screen reader says when something changes without being asked for.</summary>
    internal static void Announce(string text)
    {
        // A panel has no peer to speak from; the window's navigation always does.
        if (App.Shell?.Speaker is { } from) FrameworkElementAutomationPeer.CreatePeerForElement(from)?.RaiseNotificationEvent(
            AutomationNotificationKind.ActionCompleted, AutomationNotificationProcessing.CurrentThenMostRecent, text, "koda-friends");
    }

    internal static ToggleSwitch Switch(string name, bool on, Action<bool> changed)
    {
        var toggle = new ToggleSwitch { IsOn = on, OnContent = "", OffContent = "", MinWidth = 0 };
        AutomationProperties.SetName(toggle, name);
        toggle.Toggled += (_, _) => changed(toggle.IsOn);
        return toggle;
    }

    /// <summary>A text box that holds no more bytes than the server takes.</summary>
    internal static TextBox Box(string? header, string placeholder, int bytes, string text = "", bool lines = false)
    {
        var box = new TextBox { Header = header, PlaceholderText = placeholder, Text = text, AcceptsReturn = lines, TextWrapping = lines ? TextWrapping.Wrap : TextWrapping.NoWrap };
        if (lines) box.MaxHeight = 120;
        AutomationProperties.SetName(box, header ?? placeholder);
        box.TextChanging += (_, _) =>
        {
            var kept = FriendsText.Clipped(box.Text, bytes);
            if (kept.Length == box.Text.Length) return;
            var at = Math.Min(box.SelectionStart, kept.Length);
            box.Text = kept;
            box.SelectionStart = at;
        };
        return box;
    }
}

/// <summary>Someone, as they are drawn: their name and picture, wherever the state knows them from.</summary>
internal sealed record Face(string Id, string Name, string? Picture)
{
    public string FirstName => FriendsText.FirstName(Name);

    public static Face Of(FriendsState state, string account) => new(account, state.NameOf(account) is { Length: > 0 } name ? name : "A friend", state.PictureOf(account));
    public static Face Of(Friend friend) => new(friend.Id, friend.Name, friend.Picture);
    public static Face Of(Room.Person person) => new(person.Id, person.Name, person.Picture);
    public static Face Me(FriendsState state) => new(state.Me.Account, state.Me.Name.Length > 0 ? state.Me.Name : "You", state.Me.Picture);

    /// <summary>Windows' own portrait: the picture, else initials.</summary>
    public PersonPicture Draw(double size)
    {
        var picture = new PersonPicture { Width = size, Height = size, DisplayName = Name };
        AutomationProperties.SetAccessibilityView(picture, AccessibilityView.Raw);
        Show(picture);
        return picture;
    }

    public void Show(PersonPicture on)
    {
        on.DisplayName = Name;
        on.ProfilePicture = Pictures.Of(Picture);
    }

    /// <summary>Several overlapping, and how many more there are.</summary>
    public static StackPanel Stack(IReadOnlyList<Face> faces, double size, int limit = 4)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var face in faces.Take(limit))
        {
            var picture = face.Draw(size);
            if (row.Children.Count > 0) picture.Margin = new Thickness(-size * 0.3, 0, 0, 0);
            row.Children.Add(picture);
        }

        if (faces.Count > limit)
        {
            var more = Kit.Caption($"+{faces.Count - limit}");
            more.Margin = new Thickness(6, 0, 0, 0);
            more.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(more);
        }

        return row;
    }
}

/// <summary>Friends' pictures, decoded once: they arrive as text in a state that is read again every few seconds.</summary>
internal static class Pictures
{
    private static readonly Dictionary<string, BitmapImage> Known = new(StringComparer.Ordinal);

    public static BitmapImage? Of(string? base64)
    {
        if (string.IsNullOrEmpty(base64)) return null;
        if (Known.TryGetValue(base64, out var known)) return known;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64); }
        catch (FormatException) { return null; }
        if (Known.Count > 300) Known.Clear();
        // Drawn at 176 at most; decoded no larger than the 256 they are sent at.
        var image = Known[base64] = new BitmapImage { DecodePixelWidth = FriendsText.PictureSide };
        _ = LoadAsync(image, bytes);
        return image;

        static async Task LoadAsync(BitmapImage image, byte[] bytes)
        {
            try
            {
                using var stream = new MemoryStream(bytes);
                await image.SetSourceAsync(stream.AsRandomAccessStream());
            }
            catch (Exception) { } // not a picture: the initials stay
        }
    }
}

/// <summary>What a friend plays, sends or likes, as Koda draws and opens it.</summary>
internal static class Items
{
    public static Artwork? Artwork(CloudItem item) => Uri.TryCreate(item.ArtworkUrl, UriKind.Absolute, out var url) ? new Artwork(url) : null;

    public static Border Cover(CloudItem item, double size, double radius = 6)
    {
        var image = new Image { Stretch = Stretch.UniformToFill };
        Art.SetPixels(image, (int)size);
        Art.SetSource(image, Artwork(item));
        var grid = new Grid();
        grid.Children.Add(Kit.Icon(Glyph(item), size * 0.35, "TextFillColorTertiaryBrush"));
        grid.Children.Add(image);
        return new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(item.Kind == "artist" ? size / 2 : radius),
            Style = Kit.Ground("SubtleFillColorSecondaryBrush"), Child = grid,
        };
    }

    public static string Glyph(CloudItem item) => item.Kind switch { "video" => "\uE714", "album" => "\uE93C", "playlist" => "\uE8FD", "artist" => "\uE77B", _ => "\uE8D6" };

    /// <summary>"a song", for "Maya sent you a song".</summary>
    public static string InWords(CloudItem item) => item.Kind switch { "video" => "a video", "album" => "an album", "playlist" => "a playlist", "artist" => "an artist", _ => "a song" };

    /// <summary>"Album · Its artist"; a song needs no saying.</summary>
    public static string Line(CloudItem item)
    {
        var kind = item.Kind switch { "video" => "Video", "album" => "Album", "playlist" => "Playlist", "artist" => "Artist", _ => "" };
        return string.Join(" · ", new[] { kind, item.Artist }.Where(s => s.Length > 0));
    }

    public static bool IsSong(CloudItem item) => item.Kind is "song" or "video";

    /// <summary>A row that plays or opens what it shows, with the song's own menu on a right click.</summary>
    public static Button Row(CloudItem item, string? detail = null, Action? click = null, FrameworkElement? after = null)
    {
        var line = string.Join(" · ", new[] { Line(item), detail ?? "" }.Where(s => s.Length > 0));
        var row = Kit.Pressable(Kit.TextRow(Cover(item, 44), item.Title, line, after), $"{item.Title}, {line}", click ?? (() => FriendsUi.Open(item)), 8);
        row.ContextRequested += (_, args) =>
        {
            args.Handled = true;
            Menu(item).ShowAt(row);
        };
        return row;
    }

    public static MenuFlyout Menu(CloudItem item)
    {
        if (item.Kind == "song") return SongMenu.Build(Services.CloudHost.ToSong(item), []);
        var menu = new MenuFlyout();
        menu.Items.Add(SongMenu.Item("Play", "\uE768", () => FriendsUi.Play(item)));
        if (!IsSong(item)) menu.Items.Add(SongMenu.Item("Open", Glyph(item), () => FriendsUi.Open(item)));
        menu.Items.Add(SongMenu.Item("Send to Device…", "\uE8B6", () => _ = Pages.CloudSendDialog.ShowAsync(item)));
        if (FriendsUi.CanSend) menu.Items.Add(FriendsUi.SendMenuItem(item));
        return menu;
    }
}

/// <summary>How far a friend's song is, running by itself between what they say.</summary>
internal sealed class ActivityBar : Grid
{
    private readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 1, VerticalAlignment = VerticalAlignment.Center };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Func<long, double?>? _fraction;

    public ActivityBar()
    {
        Children.Add(_bar);
        AutomationProperties.SetAccessibilityView(_bar, AccessibilityView.Raw);
        _timer.Tick += (_, _) => Draw();
        Loaded += (_, _) => { Draw(); _timer.Start(); };
        Unloaded += (_, _) => _timer.Stop();
    }

    public FriendActivity.Playback? Now { set => Fraction = value is null ? null : value.Fraction; }
    /// <summary>How far it is at a moment of the server's clock, in milliseconds.</summary>
    public Func<long, double?>? Fraction { set { _fraction = value; Draw(); } }

    private void Draw()
    {
        var part = _fraction?.Invoke(Services.CloudHost.Friends?.ServerNow ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _bar.Visibility = part is null ? Visibility.Collapsed : Visibility.Visible;
        _bar.Value = part ?? 0;
    }
}

/// <summary>Cards side by side, as many as fit at their least width, all as wide as each other.</summary>
internal sealed class CardPanel : Panel
{
    public double MinWidthOfCard { get; init; } = 300;
    public double MaxWidthOfCard { get; init; } = 460;
    public double Gap { get; init; } = 12;

    private (int Columns, double Width) Fit(double width)
    {
        if (double.IsInfinity(width)) return (Math.Max(1, Children.Count), MinWidthOfCard);
        var columns = Math.Max(1, (int)((width + Gap) / (MinWidthOfCard + Gap)));
        return (columns, Math.Max(0, Math.Min(MaxWidthOfCard, (width - Gap * (columns - 1)) / columns)));
    }

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size available)
    {
        var (columns, width) = Fit(available.Width);
        double height = 0, row = 0;
        for (var i = 0; i < Children.Count; i++)
        {
            Children[i].Measure(new(width, double.PositiveInfinity));
            row = Math.Max(row, Children[i].DesiredSize.Height);
            if ((i + 1) % columns != 0 && i != Children.Count - 1) continue;
            height += row + (height > 0 ? Gap : 0);
            row = 0;
        }

        return new(double.IsInfinity(available.Width) ? columns * (width + Gap) - Gap : available.Width, height);
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size final)
    {
        var (columns, width) = Fit(final.Width);
        double y = 0;
        for (var start = 0; start < Children.Count; start += columns)
        {
            var end = Math.Min(Children.Count, start + columns);
            double row = 0;
            for (var i = start; i < end; i++) row = Math.Max(row, Children[i].DesiredSize.Height);
            for (var i = start; i < end; i++) Children[i].Arrange(new((i - start) * (width + Gap), y, width, row));
            y += row + Gap;
        }

        return final;
    }
}

/// <summary>
/// The children of a panel kept in step with a list, each by its key: what stays is updated where
/// it is, so a state read every few seconds never takes the focus, a menu or a switch away.
/// </summary>
internal sealed class Keyed<T>(Panel panel, Func<T, string> key, Func<T, (FrameworkElement Element, Action<T> Update)> make)
{
    private readonly Dictionary<string, (FrameworkElement Element, Action<T> Update)> _made = new(StringComparer.Ordinal);

    public void Show(IEnumerable<T> items)
    {
        var at = 0;
        var kept = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var id = key(item);
            if (!kept.Add(id)) continue;
            if (!_made.TryGetValue(id, out var made)) _made[id] = made = make(item);
            made.Update(item);
            var now = panel.Children.IndexOf(made.Element);
            if (now != at)
            {
                if (now >= 0) panel.Children.RemoveAt(now);
                panel.Children.Insert(at, made.Element);
            }

            at++;
        }

        while (panel.Children.Count > at) panel.Children.RemoveAt(at);
        foreach (var gone in _made.Keys.Where(id => !kept.Contains(id)).ToArray()) _made.Remove(gone);
    }

    public void Clear() => Show([]);
}

/// <summary>A button that waits on the server: a ring while it does, and what went wrong in words under it.</summary>
internal sealed class Work
{
    private readonly List<Control> _held = [];
    public InfoBar Problem { get; } = new() { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false };
    public ProgressRing Ring { get; } = new() { Width = 16, Height = 16, IsActive = false, Visibility = Visibility.Collapsed };
    public bool IsBusy { get; private set; }

    /// <summary>Disabled while something is under way.</summary>
    public T Hold<T>(T control) where T : Control { _held.Add(control); return control; }

    public void Say(string? problem)
    {
        Problem.Message = problem ?? "";
        Problem.IsOpen = problem is { Length: > 0 };
    }

    public async Task<FriendsOutcome?> RunAsync(Func<CloudFriends, Task<FriendsOutcome>> action)
    {
        if (IsBusy || Services.CloudHost.Friends is not { } friends) return null;
        IsBusy = true;
        Say(null);
        Ring.IsActive = true;
        Ring.Visibility = Visibility.Visible;
        // What was off for another reason stays off.
        var off = _held.Where(control => control.IsEnabled).ToArray();
        foreach (var control in off) control.IsEnabled = false;
        try
        {
            var outcome = await action(friends);
            if (outcome.IsRefused) Say(outcome.Problem);
            return outcome;
        }
        finally
        {
            IsBusy = false;
            Ring.IsActive = false;
            Ring.Visibility = Visibility.Collapsed;
            foreach (var control in off) control.IsEnabled = true;
        }
    }
}
