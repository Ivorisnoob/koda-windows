using Koda.Core.Cloud;
using Koda.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Koda.Friends;

/// <summary>Home's "Listening now": friends with something on, and rooms to join. It comes when Home
/// does, or while Home is at its top and somebody starts listening; it never comes or goes under
/// someone who has scrolled past it.</summary>
internal sealed class ListeningShelf : StackPanel
{
    private readonly ScrollViewer _page;
    private readonly StackPanel _rooms = new() { Spacing = 8 };
    private readonly CardPanel _cards = new();
    private readonly Keyed<RoomInvite> _invites;
    private readonly Keyed<Friend> _listening;

    public ListeningShelf(ScrollViewer page)
    {
        _page = page;
        Spacing = 12;
        Visibility = Visibility.Collapsed;
        var all = new HyperlinkButton { Content = "See all" };
        all.Click += (_, _) => FriendsUi.Go(new("friends"));
        Children.Add(Kit.Columns(12, (1, Kit.Title("Listening now")), (null, all)));
        Children.Add(_rooms);
        Children.Add(_cards);
        _invites = new(_rooms, invite => invite.Id, WaitingCard.Room);
        _listening = new(_cards, friend => friend.Id, friend => { var card = new ListeningCard(friend); return (card.Element, card.Show); });
        Loaded += (_, _) => { CloudHost.FriendsChanged += Draw; Draw(); };
        Unloaded += (_, _) => CloudHost.FriendsChanged -= Draw;
    }

    private void Draw()
    {
        var state = FriendsUi.Access == FriendsAccess.Open ? FriendsUi.State : FriendsState.Empty;
        _invites.Show(state.RoomInvites);
        _listening.Show(state.Listening.Take(6));
        _rooms.Visibility = _rooms.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _cards.Visibility = _cards.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var isWanted = _rooms.Children.Count + _cards.Children.Count > 0;
        if (_page.VerticalOffset < 12) Visibility = isWanted ? Visibility.Visible : Visibility.Collapsed;
    }
}
