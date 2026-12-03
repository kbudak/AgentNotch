using System.Windows;
using AgentNotch.App.Diagnostics;

namespace AgentNotch.App.UI;

/// <summary>
/// Swaps the palette dictionary that sits under the shared styles.
///
/// App.xaml merges the palette (Themes/*.xaml) into slot 0 and Theme.xaml (styles +
/// converters) into slot 1, and every colour, font and corner radius in the styles
/// and views is a DynamicResource. Replacing slot 0 therefore repaints the entire
/// notch without rebuilding a single control — see
/// <see cref="ViewModels.MainViewModel.Theme"/> for the one thing that does need a
/// nudge afterwards (converters, which return a Brush once and are not re-run by a
/// resource change).
/// </summary>
public static class ThemeManager
{
    /// <summary>The original VibeIsland look: rounded soft-black capsule.</summary>
    public const string Island = "island";

    /// <summary>Translucent, layered glass using the rounded island layout.</summary>
    public const string Glass = "glass";

    /// <summary>Soft neo-brutalism on light paper: ink outlines, hard offset shadows, colour tiles.</summary>
    public const string Atari = "atari";

    /// <summary>Atari on graphite: the same ink, shadows and tiles, dark surfaces.</summary>
    public const string AtariDark = "atari-dark";

    /// <summary>The AgentNotch Console direction: square, monospace, hairline rules.</summary>
    public const string Console = "console";

    /// <summary>A calm, icon-free version of the rounded island layout.</summary>
    public const string Minimal = "minimal";

    /// <summary>Warm editorial stone and cream instrument panel with tinted status notch.</summary>
    public const string Atelier = "atelier";

    /// <summary>Every selectable theme id, in the order the settings picker shows them.</summary>
    public static readonly string[] All = { Island, Glass, Atari, AtariDark, Console, Minimal, Atelier };

    /// <summary>
    /// Atari and Atari Dark are one choice in the picker plus a dark-mode switch;
    /// they stay two palettes underneath. True for either variant.
    /// </summary>
    public static bool IsAtari(string? id) => Normalize(id) is Atari or AtariDark;

    /// <summary>The Atari palette for the dark-mode switch's position.</summary>
    public static string AtariVariant(bool dark) => dark ? AtariDark : Atari;

    /// <summary>Unknown/missing ids fall back to Island rather than leaving the app unstyled.</summary>
    public static string Normalize(string? name)
        => Array.Find(All, t => string.Equals(t, name?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Island;

    /// <summary>
    /// The palette file (under UI/Themes, without extension) for a theme id. The one
    /// place ids map to files — ThemeTests walks <see cref="All"/> through it too, so
    /// a theme declared here without its palette fails the build's tests.
    /// </summary>
    public static string FileOf(string id) => Normalize(id) switch
    {
        Glass => "Glass",
        Atari => "Atari",
        AtariDark => "AtariDark",
        Console => "Console",
        Minimal => "Minimal",
        Atelier => "Atelier",
        _ => "Island",
    };

    /// <summary>Loads the theme's palette into slot 0. Fail-soft: a bad id keeps the current look.</summary>
    public static void Apply(string? name)
    {
        var app = Application.Current;
        if (app is null) return; // unit tests / designer — nothing to repaint

        var id = Normalize(name);
        try
        {
            var dict = new ResourceDictionary { Source = new Uri($"UI/Themes/{FileOf(id)}.xaml", UriKind.Relative) };
            if (app.Resources.MergedDictionaries.Count == 0) app.Resources.MergedDictionaries.Add(dict);
            else app.Resources.MergedDictionaries[0] = dict;
        }
        catch (Exception ex) { AppLog.Write($"theme: apply '{id}' failed: {ex.Message}"); }
    }
}
