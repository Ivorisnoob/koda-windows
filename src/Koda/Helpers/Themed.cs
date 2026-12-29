using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Koda.Helpers;

/// <summary>
/// Colours for what is put together in code. A brush read from the app's resources is Windows'
/// own light or dark one: the wrong one whenever Koda is set to the other, and it stays that way
/// when the setting changes. These are styles, whose theme resources are read in the theme an
/// element is shown in and follow it, as {ThemeResource} does in XAML.
/// </summary>
internal static class Themed
{
    private static readonly Dictionary<string, Style> Made = [];

    /// <summary>A style for one kind of element that sets these properties to these theme brushes.</summary>
    public static Style Paint(string target, string? basedOn, params (string Property, string Key)[] colours)
    {
        var name = $"{target} {basedOn} {string.Join(' ', colours.Select(colour => colour.Property + colour.Key))}";
        if (Made.TryGetValue(name, out var known)) return known;
        var style = (Style)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            $"<Style xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" TargetType=\"{target}\">"
            + string.Concat(colours.Select(colour => $"<Setter Property=\"{colour.Property}\" Value=\"{{ThemeResource {colour.Key}}}\" />")) + "</Style>");
        if (basedOn is not null) style.BasedOn = (Style)Application.Current.Resources[basedOn];
        return Made[name] = style;
    }

    /// <summary>Text in one of the type ramp's styles, or in none, in this colour.</summary>
    public static Style Text(string? style, string brush) => Paint("TextBlock", style, ("Foreground", brush));

    public static Style Icon(string brush) => Paint("FontIcon", null, ("Foreground", brush));

    public static Style Ground(string brush, string target = "Border") => Paint(target, null, ("Background", brush));

    /// <summary>A card's ground and its hairline.</summary>
    public static Style Card() => Paint("Border", null, ("Background", "CardBackgroundFillColorDefaultBrush"), ("BorderBrush", "CardStrokeColorDefaultBrush"));

    /// <summary>Colours an icon that XAML made, or that had a colour of its own before.</summary>
    public static void Colour(FontIcon icon, string brush)
    {
        icon.ClearValue(IconElement.ForegroundProperty);
        icon.Style = Icon(brush);
    }

    /// <summary>
    /// Opens a dialog in Koda's theme. It shows over the window rather than in it, so without
    /// this it takes Windows' own.
    /// </summary>
    public static async Task<ContentDialogResult> OpenAsync(this ContentDialog dialog)
    {
        if (dialog.XamlRoot?.Content is FrameworkElement content) dialog.RequestedTheme = content.RequestedTheme;
        return await dialog.ShowAsync();
    }
}
