using Koda.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Koda.Helpers;

/// <summary>A playlist's cover made of its songs' own, for the listener's playlists and the shared ones.</summary>
internal static class PlaylistMosaic
{
    public static void Show(Grid mosaic, Border tileOf, FontIcon glyph, IReadOnlyList<Song> songs)
    {
        // Keep the fallback glyph at the back; the covers go over it.
        while (mosaic.Children.Count > 1)
        {
            mosaic.Children.RemoveAt(1);
        }

        // Distinct covers, as the Mac shows them: four tile the square, fewer is the first one whole.
        var seen = new HashSet<string>();
        var art = songs.Select(s => s.Artwork).OfType<Artwork>()
            .Where(a => seen.Add(a.Url.ToString()))
            .Take(4)
            .ToArray();
        if (art.Length == 0)
        {
            tileOf.Background = AccentGradient();
            glyph.Foreground = new SolidColorBrush(Colors.White);
            return;
        }

        tileOf.Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
        glyph.Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"];
        if (art.Length < 4)
        {
            var single = new Border
            {
                CornerRadius = new CornerRadius(16),
                Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
                Child = new Image { Stretch = Stretch.UniformToFill },
            };
            Art.SetSource((Image)single.Child, art[0]);
            Grid.SetColumnSpan(single, 2);
            Grid.SetRowSpan(single, 2);
            mosaic.Children.Add(single);
            return;
        }

        var corners = new[]
        {
            new CornerRadius(16, 0, 0, 0),
            new CornerRadius(0, 16, 0, 0),
            new CornerRadius(0, 0, 0, 16),
            new CornerRadius(0, 0, 16, 0),
        };
        for (var i = 0; i < 4; i++)
        {
            var image = new Image { Stretch = Stretch.UniformToFill };
            Art.SetSource(image, art[i]);
            var tile = new Border
            {
                CornerRadius = corners[i],
                Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
                Child = image,
            };
            Grid.SetColumn(tile, i % 2);
            Grid.SetRow(tile, i / 2);
            mosaic.Children.Add(tile);
        }
    }

    /// <summary>The Mac's empty playlist cover: the accent fading away behind a white note.</summary>
    private static Brush AccentGradient()
    {
        var accent = (Windows.UI.Color)Application.Current.Resources["SystemAccentColor"];
        return new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = new Windows.Foundation.Point(1, 1),
            GradientStops =
            {
                new GradientStop { Color = Color.FromArgb(0xD9, accent.R, accent.G, accent.B), Offset = 0 },
                new GradientStop { Color = Color.FromArgb(0x59, accent.R, accent.G, accent.B), Offset = 1 },
            },
        };
    }
}
