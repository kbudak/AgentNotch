using System.Text.RegularExpressions;
using System.Xml.Linq;
using AgentNotch.App.UI;
using Xunit;

namespace AgentNotch.Tests;

/// <summary>
/// The theme system is all string keys resolved at runtime: a token that only one
/// palette defines, or a view that asks for a key nobody declares, fails silently
/// as an unstyled control rather than as a build error. These read the shipped XAML
/// as XML — no WPF Application needed — and pin both halves of that contract.
/// </summary>
public class ThemeTests
{
    private const string Ns = "{http://schemas.microsoft.com/winfx/2006/xaml}";

    private static string UiDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AgentNotch.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir); // tests must run from inside the repo
        return Path.Combine(dir!.FullName, "src", "AgentNotch.App", "UI");
    }

    private static HashSet<string> KeysOf(string xamlPath, HashSet<string>? visited = null)
    {
        // Minimal inherits the base Island token dictionary, so inspect nested
        // ResourceDictionary Source entries as well as keys written in this file.
        // This keeps the test aligned with WPF's actual resource lookup rules.
        visited ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fullPath = Path.GetFullPath(xamlPath);
        if (!visited.Add(fullPath)) return new HashSet<string>(StringComparer.Ordinal);

        var document = XDocument.Load(fullPath);
        var keys = document.Descendants()
            .Select(e => (string?)e.Attribute(Ns + "Key"))
            .Where(k => k is not null)
            .Select(k => k!)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var source in document.Descendants()
                     .Where(e => e.Name.LocalName == "ResourceDictionary")
                     .Select(e => (string?)e.Attribute("Source"))
                     .Where(s => !string.IsNullOrWhiteSpace(s)))
        {
            var inherited = KeysOf(Path.Combine(Path.GetDirectoryName(fullPath)!, source!), visited);
            keys.UnionWith(inherited);
        }
        return keys;
    }

    /// <summary>Every selectable theme, as (id, its declared keys). Adding a theme to
    /// <see cref="ThemeManager.All"/> without shipping its palette fails here.</summary>
    private static IEnumerable<(string Id, HashSet<string> Keys)> Palettes()
    {
        var ui = UiDir();
        foreach (var id in ThemeManager.All)
        {
            var file = ThemeManager.FileOf(id) + ".xaml";
            var path = Path.Combine(ui, "Themes", file);
            Assert.True(File.Exists(path), $"theme '{id}' has no palette at {file}");
            yield return (id, KeysOf(path));
        }
    }

    [Fact]
    public void EveryThemeHasItsOwnPaletteFile()
    {
        // FileOf falls back to Island for an unknown id; without this, a theme added
        // to All but not to FileOf would quietly borrow Island's palette.
        var files = ThemeManager.All.Select(ThemeManager.FileOf).ToList();
        Assert.Equal(files.Count, files.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void AllPalettesDeclareTheSameTokens()
    {
        var palettes = Palettes().ToList();
        var island = palettes.Single(p => p.Id == ThemeManager.Island).Keys;

        Assert.NotEmpty(island);
        foreach (var (id, keys) in palettes)
        {
            Assert.Empty(island.Except(keys));  // this theme is missing an island token
            Assert.Empty(keys.Except(island));  // island is missing this theme's token
        }
    }

    [Fact]
    public void EveryDynamicResourceKeyIsDeclaredByAllPalettes()
    {
        var ui = UiDir();
        // Theme.xaml holds the styles; the rest are the views that consume them.
        var referenced = Directory.EnumerateFiles(ui, "*.xaml", SearchOption.AllDirectories)
            .Where(p => !p.Contains(Path.Combine("UI", "Themes"), StringComparison.Ordinal))
            .SelectMany(p => Regex.Matches(File.ReadAllText(p), @"\{DynamicResource (\w+)\}")
                                  .Select(m => m.Groups[1].Value))
            .ToHashSet(StringComparer.Ordinal);

        Assert.NotEmpty(referenced);
        foreach (var (id, keys) in Palettes())
            Assert.Empty(referenced.Except(keys));
    }

    [Theory]
    [InlineData("atari", true)]
    [InlineData("atari-dark", true)]
    [InlineData(" ATARI-DARK ", true)]
    [InlineData("island", false)]
    [InlineData("console", false)]
    [InlineData(null, false)]
    public void BothAtariVariantsAreOnePickerChoice(string? id, bool expected)
        => Assert.Equal(expected, ThemeManager.IsAtari(id));

    [Fact]
    public void TheDarkSwitchSelectsTheVariant()
    {
        Assert.Equal(ThemeManager.AtariDark, ThemeManager.AtariVariant(dark: true));
        Assert.Equal(ThemeManager.Atari, ThemeManager.AtariVariant(dark: false));
    }

    [Theory]
    [InlineData("console", ThemeManager.Console)]
    [InlineData("CONSOLE", ThemeManager.Console)]
    [InlineData("glass", ThemeManager.Glass)]
    [InlineData(" GLASS ", ThemeManager.Glass)]
    [InlineData("minimal", ThemeManager.Minimal)]
    [InlineData(" MINIMAL ", ThemeManager.Minimal)]
    [InlineData("atelier", ThemeManager.Atelier)]
    [InlineData(" ATELIER ", ThemeManager.Atelier)]
    [InlineData("atari", ThemeManager.Atari)]
    [InlineData(" Atari ", ThemeManager.Atari)]
    [InlineData("atari-dark", ThemeManager.AtariDark)]
    [InlineData("ATARI-DARK", ThemeManager.AtariDark)]
    [InlineData(" island ", ThemeManager.Island)]
    [InlineData("", ThemeManager.Island)]
    [InlineData(null, ThemeManager.Island)]
    [InlineData("solarized", ThemeManager.Island)] // a hand-edited config must not unstyle the app
    public void UnknownThemeIdsFallBackToIsland(string? input, string expected)
        => Assert.Equal(expected, ThemeManager.Normalize(input));

    [Fact]
    public void SwitchingThemeRaisesStateKindAndShellStateForConverterRepaint()
    {
        var vm = new AgentNotch.App.ViewModels.MainViewModel();
        vm.PreviewTheme(ThemeManager.Minimal);

        var raised = new HashSet<string>();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName is not null) raised.Add(e.PropertyName); };

        vm.PreviewTheme(ThemeManager.AtariDark);

        Assert.Contains(nameof(vm.StateKind), raised);
        Assert.Contains(nameof(vm.ShellState), raised);
        Assert.Contains(nameof(vm.CollapsedParts), raised);
    }
}
