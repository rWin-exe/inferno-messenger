using System.Globalization;
using System.Xml.Linq;
using Inferno.Client.Services;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// The colours of <c>src/Inferno.Client/Styles/Tokens.axaml</c> and the
/// accents of <see cref="ThemeService"/> keep text readable in both themes:
/// WCAG 2 contrast of at least 4.5:1 for text, and 3:1 for the edge of a
/// dialog against the dimmed window behind it.
/// </summary>
public sealed class DesignTokenTests
{
    private const double TextContrast = 4.5;
    private const double ComponentContrast = 3.0;

    private static readonly string[] Surfaces = ["Canvas", "Surface", "Raised", "RaisedHover", "Inset", "Overlay"];

    // Colours that are used for text and icons on any surface.
    private static readonly string[] TextColours =
        ["Text", "TextSecondary", "TextTertiary", "Success", "Warning", "Danger", "Voice", "Private"];

    // Colours with a soft background and a text colour of their own (banners, tags).
    private static readonly string[] Meanings = ["Success", "Warning", "Danger", "Voice", "Private"];

    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>> Tokens =
        new(LoadTokens);

    public static TheoryData<string> Themes => new() { "Dark", "Light" };

    [Theory]
    [MemberData(nameof(Themes))]
    public void Every_text_colour_is_readable_on_every_surface(string theme)
    {
        var colours = Tokens.Value[theme];
        foreach (var text in TextColours)
        {
            foreach (var surface in Surfaces)
            {
                var ratio = Contrast(colours[text], colours[surface]);
                Assert.True(
                    ratio >= TextContrast,
                    $"{theme}: {text} on {surface} has {ratio:0.00}:1, needs {TextContrast}:1.");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void Notices_are_readable_in_their_own_colours(string theme)
    {
        var colours = Tokens.Value[theme];
        foreach (var meaning in Meanings)
        {
            var ratio = Contrast(colours[meaning + "Text"], colours[meaning + "Soft"]);
            Assert.True(
                ratio >= TextContrast,
                $"{theme}: {meaning}Text on {meaning}Soft has {ratio:0.00}:1, needs {TextContrast}:1.");
        }
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void A_dialog_stands_out_from_the_dimmed_window(string theme)
    {
        var colours = Tokens.Value[theme];
        var dimmed = Over(colours["Scrim"], colours["Canvas"]);

        // Either its frame or its surface separates the dialog from what lies behind it.
        var edge = Math.Max(Contrast(colours["DialogBorder"], dimmed), Contrast(colours["Overlay"], dimmed));
        Assert.True(edge >= ComponentContrast, $"{theme}: a dialog has {edge:0.00}:1 against the dimmed window.");

        // Menus and tooltips lie on the undimmed window.
        var frame = Contrast(colours["DialogBorder"], colours["Canvas"]);
        Assert.True(frame >= ComponentContrast, $"{theme}: DialogBorder has {frame:0.00}:1 on Canvas.");
    }

    [Fact]
    public void Both_themes_name_the_same_tokens()
    {
        Assert.Equal(
            Tokens.Value["Dark"].Keys.Order(StringComparer.Ordinal),
            Tokens.Value["Light"].Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Every_accent_is_readable_in_both_themes()
    {
        var dark = Tokens.Value["Dark"];
        var light = Tokens.Value["Light"];
        foreach (var (name, palette) in ThemeService.AccentPalettes)
        {
            // Text on the accent fill (primary buttons, badges).
            Assert.True(Contrast(dark["OnAccent"], palette.Base) >= TextContrast, $"{name}: text on the accent.");

            // The accent as text: the base colour in the dark theme, the deeper one in the light theme.
            foreach (var surface in Surfaces)
            {
                Assert.True(
                    Contrast(palette.Base, dark[surface]) >= TextContrast,
                    $"{name}: accent text on dark {surface}.");
                Assert.True(
                    Contrast(palette.TextLight, light[surface]) >= TextContrast,
                    $"{name}: accent text on light {surface}.");
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_type_scale_stays_readable_at_every_text_size(bool mobile)
    {
        foreach (var size in ThemeService.FontScales)
        {
            var scale = ThemeService.TypeScale(size.Value, mobile);
            Assert.True(scale["FontSizeCaption"] >= 10.5, $"{size.Value}: caption {scale["FontSizeCaption"]}.");
            Assert.True(scale["FontSizeFootnote"] >= 11.5, $"{size.Value}: footnote {scale["FontSizeFootnote"]}.");
            Assert.True(scale["FontSizeBody"] >= (mobile ? 14 : 12.5), $"{size.Value}: body {scale["FontSizeBody"]}.");

            // Each step of the scale is larger than the one before it.
            string[] order =
            [
                "FontSizeCaption", "FontSizeFootnote", "FontSizeBody", "FontSizeSubtitle", "FontSizeTitle",
                "FontSizeTitleLarge", "FontSizeDisplay"
            ];
            for (var i = 1; i < order.Length; i++)
            {
                Assert.True(scale[order[i]] > scale[order[i - 1]], $"{size.Value}: {order[i]} after {order[i - 1]}.");
            }
        }

        Assert.True(
            ThemeService.TypeScale("normal", mobile: true)["FontSizeBody"]
            > ThemeService.TypeScale("normal", mobile: false)["FontSizeBody"]);
    }

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> LoadTokens()
    {
        var path = Path.Combine(
            VersionConsistencyTests.RepositoryRoot(), "src", "Inferno.Client", "Styles", "Tokens.axaml");
        var document = XDocument.Load(path);
        XNamespace avalonia = "https://github.com/avaloniaui";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

        var themes = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var dictionary in document.Descendants(avalonia + "ResourceDictionary"))
        {
            var key = (string?)dictionary.Attribute(xaml + "Key");
            if (key is not ("Dark" or "Light"))
            {
                continue;
            }

            var colours = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var colour in dictionary.Elements(avalonia + "Color"))
            {
                var name = (string?)colour.Attribute(xaml + "Key") ?? string.Empty;
                if (name.EndsWith("Color", StringComparison.Ordinal))
                {
                    colours[name[..^"Color".Length]] = colour.Value.Trim();
                }
            }

            themes[key] = colours;
        }

        Assert.Equal(2, themes.Count);
        return themes;
    }

    private static double Contrast(string first, string second)
    {
        var a = Luminance(first);
        var b = Luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static double Luminance(string colour)
    {
        var (_, r, g, b) = Parse(colour);
        return (0.2126 * Channel(r)) + (0.7152 * Channel(g)) + (0.0722 * Channel(b));

        static double Channel(int value)
        {
            var c = value / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
    }

    // A translucent colour (#AARRGGBB) laid over an opaque one.
    private static string Over(string top, string bottom)
    {
        var (alpha, r, g, b) = Parse(top);
        var (_, r2, g2, b2) = Parse(bottom);
        var a = alpha / 255.0;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"#{Blend(r, r2):X2}{Blend(g, g2):X2}{Blend(b, b2):X2}");

        int Blend(int upper, int lower) => (int)Math.Round((upper * a) + (lower * (1 - a)));
    }

    private static (int A, int R, int G, int B) Parse(string colour)
    {
        var hex = colour.TrimStart('#');
        var alpha = 255;
        if (hex.Length == 8)
        {
            alpha = int.Parse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            hex = hex[2..];
        }

        return (
            alpha,
            int.Parse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            int.Parse(hex[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            int.Parse(hex[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }
}
