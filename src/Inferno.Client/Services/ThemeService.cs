using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace Inferno.Client.Services;

public sealed class ThemeService
{
    /// <summary>The accent colours by setting value; the tests check their contrast.</summary>
    internal static IReadOnlyDictionary<string, AccentPalette> AccentPalettes => Accents;

    private static readonly Dictionary<string, AccentPalette> Accents = new(StringComparer.OrdinalIgnoreCase)
    {
        ["amber"] = new("#F2A65A", "#C97A2D", "#8A4E10", "#3A2A19", "#FFF0DE", "#F7BE7C", "#D9853B"),
        ["cyan"] = new("#5CE1E6", "#169CA3", "#086A70", "#123238", "#E0FAFC", "#8DF0F3", "#20B7BF"),
        ["violet"] = new("#A78BFA", "#7458D6", "#5136A8", "#241E3A", "#F0EBFF", "#C4B5FD", "#8B6EE8"),
        ["emerald"] = new("#6EE7A8", "#1C9A61", "#0B6B42", "#153127", "#E5FBF0", "#9BF0C3", "#2CB978"),
        ["rose"] = new("#FB7185", "#C94A5F", "#9B273B", "#341B22", "#FFE9ED", "#FDA4AF", "#E35A70")
    };

    public static readonly IReadOnlyList<(string Value, string Label)> Themes =
    [
        ("dark", "Dunkel"),
        ("light", "Hell"),
        ("system", "System")
    ];

    public static readonly IReadOnlyList<(string Value, string Label)> AccentOptions =
    [
        ("amber", "Bernstein"),
        ("cyan", "Cyan"),
        ("violet", "Violett"),
        ("emerald", "Smaragd"),
        ("rose", "Rosa")
    ];

    public static readonly IReadOnlyList<(string Value, string Label)> FontScales =
    [
        ("small", "Kompakt"),
        ("normal", "Standard"),
        ("large", "Groß")
    ];

    /// <summary>
    /// The phone heads use the larger mobile type scale; they set this
    /// before the first <see cref="Apply"/>.
    /// </summary>
    public static bool UsesMobileTypeScale { get; set; }

    // Desktop and phone type scales at the "standard" text size, in points:
    // caption, footnote, body, subtitle, title, title large, display, code, large code.
    private static readonly double[] DesktopScale = [11, 12.5, 14, 16, 20, 28, 44, 13, 22];
    private static readonly double[] MobileScale = [12, 13.5, 16, 17, 22, 30, 36, 14, 22];
    private static readonly string[] ScaleKeys =
    [
        "FontSizeCaption", "FontSizeFootnote", "FontSizeBody", "FontSizeSubtitle", "FontSizeTitle",
        "FontSizeTitleLarge", "FontSizeDisplay", "FontSizeCode", "FontSizeCodeLarge"
    ];

    private string _accent = "amber";
    private bool _followsThemeVariant;

    public void Apply(AppSettings settings)
    {
        var application = Avalonia.Application.Current;
        if (application is null)
        {
            return;
        }

        var requested = settings.Theme.ToLowerInvariant() switch
        {
            "light" => ThemeVariant.Light,
            "system" => ThemeVariant.Default,
            _ => ThemeVariant.Dark
        };
        application.RequestedThemeVariant = requested;

        // With "system" the variant can change while the app runs; the
        // accent has a light and a dark form and follows it.
        _accent = settings.Accent;
        if (!_followsThemeVariant)
        {
            application.ActualThemeVariantChanged += (_, _) =>
                ApplyAccent(_accent, application.ActualThemeVariant == ThemeVariant.Light);
            _followsThemeVariant = true;
        }

        ApplyAccent(settings.Accent, application.ActualThemeVariant == ThemeVariant.Light);
        ApplyTypeScale(settings.FontScale, UsesMobileTypeScale);
        ApplyMotion(settings.ReduceMotion);
    }

    /// <summary>The font sizes for a text size and device, by resource key.</summary>
    public static IReadOnlyDictionary<string, double> TypeScale(string? scale, bool mobile)
    {
        var factor = scale?.ToLowerInvariant() switch
        {
            "small" => 0.9,
            "large" => 1.12,
            _ => 1.0
        };
        var sizes = mobile ? MobileScale : DesktopScale;
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        for (var i = 0; i < ScaleKeys.Length; i++)
        {
            // Even the compact size keeps captions readable.
            result[ScaleKeys[i]] = Math.Round(Math.Max(sizes[i] * factor, i == 0 ? 10.5 : 11.5), 1);
        }

        return result;
    }

    private static void ApplyTypeScale(string scale, bool mobile)
    {
        foreach (var (key, size) in TypeScale(scale, mobile))
        {
            Set(key, size);
        }
    }

    private static void ApplyMotion(bool reduce)
    {
        Set("MotionFast", TimeSpan.FromMilliseconds(reduce ? 0 : 120));
        Set("MotionMedium", TimeSpan.FromMilliseconds(reduce ? 0 : 180));
        Set("MotionSlow", TimeSpan.FromMilliseconds(reduce ? 0 : 250));
    }

    private static void ApplyAccent(string accentKey, bool light)
    {
        if (Avalonia.Application.Current is null)
        {
            return;
        }

        if (!Accents.TryGetValue(accentKey ?? string.Empty, out var palette))
        {
            palette = Accents["amber"];
        }

        var accentColor = Color.Parse(palette.Base);
        var deepColor = Color.Parse(palette.Deep);
        var lightColor = Color.Parse(palette.Light);
        var textColor = Color.Parse(light ? palette.TextLight : palette.Base);
        var softColor = Color.Parse(light ? palette.SoftLight : palette.SoftDark);

        Set("AccentColor", accentColor);
        Set("AccentBrush", new SolidColorBrush(accentColor));
        Set("AccentHoverBrush", new SolidColorBrush(lightColor));
        Set("AccentPressedBrush", new SolidColorBrush(deepColor));
        Set("AccentSoftBrush", new SolidColorBrush(softColor));
        Set("AccentTextBrush", new SolidColorBrush(textColor));
        Set("AccentBorderBrush", new SolidColorBrush(light ? deepColor : Mix(softColor, accentColor, 0.45)));
        Set("AccentGradientBrush", new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(lightColor, 0),
                new GradientStop(accentColor, 0.55),
                new GradientStop(Color.Parse(palette.GradientDeep), 1)
            }
        });

        // The Fluent 2 controls (switches, sliders, check boxes, selection)
        // take the accent from these.
        Set("SystemAccentColor", accentColor);
        Set("SystemAccentColorLight1", Mix(accentColor, Colors.White, 0.2));
        Set("SystemAccentColorLight2", Mix(accentColor, Colors.White, 0.4));
        Set("SystemAccentColorLight3", Mix(accentColor, Colors.White, 0.6));
        Set("SystemAccentColorDark1", deepColor);
        Set("SystemAccentColorDark2", Mix(deepColor, Colors.Black, 0.25));
        Set("SystemAccentColorDark3", Mix(deepColor, Colors.Black, 0.5));
        Set("AccentFillColorDefaultBrush", new SolidColorBrush(accentColor));
        Set("AccentFillColorSecondaryBrush", new SolidColorBrush(lightColor));
        Set("AccentFillColorTertiaryBrush", new SolidColorBrush(deepColor));
        Set("AccentTextFillColorPrimaryBrush", new SolidColorBrush(textColor));
        Set("ToggleSwitchFillOn", new SolidColorBrush(accentColor));
        Set("ToggleSwitchFillOnPointerOver", new SolidColorBrush(lightColor));
        Set("ToggleSwitchFillOnPressed", new SolidColorBrush(deepColor));
        Set("ToggleSwitchStrokeOn", new SolidColorBrush(accentColor));
        Set("ListBoxItemBackgroundSelected", new SolidColorBrush(softColor));
        Set("ListBoxItemBackgroundSelectedPointerOver", new SolidColorBrush(softColor));
    }

    private static Color Mix(Color from, Color to, double amount) => Color.FromArgb(
        255,
        (byte)Math.Round(from.R + ((to.R - from.R) * amount)),
        (byte)Math.Round(from.G + ((to.G - from.G) * amount)),
        (byte)Math.Round(from.B + ((to.B - from.B) * amount)));

    private static void Set(string key, object value)
    {
        if (Avalonia.Application.Current is not null)
        {
            Avalonia.Application.Current.Resources[key] = value;
        }
    }

    internal sealed record AccentPalette(
        string Base,
        string Deep,
        string TextLight,
        string SoftDark,
        string SoftLight,
        string Light,
        string GradientDeep);
}
