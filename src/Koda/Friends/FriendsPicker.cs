using Koda.Core.Cloud;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Koda.Friends;

/// <summary>Picking friends: everyone with a tick box, and a field to find someone once there are many.</summary>
internal sealed class FriendsPicker : StackPanel
{
    private readonly HashSet<string> _chosen;
    private readonly IReadOnlySet<string> _already;
    private readonly StackPanel _rows = new();
    private readonly IReadOnlyList<Friend> _friends = FriendsUi.State.Friends;

    public event Action? Changed;

    /// <summary>In the order of the list.</summary>
    public Friend[] Chosen => [.. _friends.Where(friend => _chosen.Contains(friend.Id))];
    public string[] Ids => [.. Chosen.Select(friend => friend.Id)];

    /// <param name="already">Those who are in it, or were asked: shown, and not to pick again.</param>
    public FriendsPicker(IEnumerable<string> chosen, IEnumerable<string>? already = null)
    {
        _already = (already ?? []).ToHashSet();
        _chosen = chosen.Where(id => !_already.Contains(id) && _friends.Any(f => f.Id == id && !f.IsForked)).ToHashSet();
        Spacing = 8;
        if (_friends.Count > 8)
        {
            var find = new TextBox { PlaceholderText = "Find a friend" };
            AutomationProperties.SetName(find, "Find a friend");
            find.TextChanged += (_, _) => Draw(find.Text);
            Children.Add(find);
        }

        Children.Add(new ScrollViewer { Content = _rows, MaxHeight = 260, Padding = new Thickness(0, 0, 12, 0) });
        Draw("");
    }

    private void Draw(string query)
    {
        _rows.Children.Clear();
        foreach (var friend in _friends.Where(friend => query.Trim().Length == 0 || friend.Matches(query)))
        {
            var isIn = _already.Contains(friend.Id);
            var detail = isIn ? "Already asked" : friend.IsForked ? "Compare safety codes first" : friend.IsListening ? friend.StatusLine : null;
            var box = new CheckBox
            {
                Content = Kit.TextRow(Face.Of(friend).Draw(32), friend.Name, detail), IsChecked = isIn || _chosen.Contains(friend.Id), IsEnabled = !isIn && !friend.IsForked,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = 48, VerticalContentAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(box, friend.Name);
            box.Checked += (_, _) => { if (_chosen.Add(friend.Id)) Changed?.Invoke(); };
            box.Unchecked += (_, _) => { if (_chosen.Remove(friend.Id)) Changed?.Invoke(); };
            _rows.Children.Add(box);
        }

        if (_rows.Children.Count == 0) _rows.Children.Add(Kit.Caption(_friends.Count == 0 ? "Add a friend first." : "Nobody by that name here."));
    }
}
