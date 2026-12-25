using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Styling;

namespace Inferno.Client.Converters;

/// <summary>
/// The color someone chose for their account, as a brush: for names (made
/// readable on the light theme) or, with <see cref="Soft"/>, as a faint tint.
/// </summary>
public sealed class AccentBrushConverter : IValueConverter
{
    public bool Soft { get; set; }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string text || !Color.TryParse(text, out var color))
        {
            color = Color.Parse("#F2A65A");
        }

        if (Soft)
        {
            return new SolidColorBrush(Color.FromArgb(48, color.R, color.G, color.B));
        }

        var light = Avalonia.Application.Current?.ActualThemeVariant == ThemeVariant.Light;
        return new SolidColorBrush(Readable(color, light));
    }

    /// <summary>
    /// On the light theme a name color is darkened until it has 4.5:1
    /// against white, like every other text; the colors people pick are
    /// light enough for the dark theme as they are.
    /// </summary>
    public static Color Readable(Color color, bool lightTheme)
    {
        if (!lightTheme)
        {
            return color;
        }

        var (r, g, b) = (color.R / 255.0, color.G / 255.0, color.B / 255.0);
        for (var step = 0; step < 40 && ContrastOnWhite(r, g, b) < 4.5; step++)
        {
            r *= 0.92;
            g *= 0.92;
            b *= 0.92;
        }

        return Color.FromArgb(color.A, (byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
    }

    public static double ContrastOnWhite(double r, double g, double b)
    {
        static double Linear(double channel) =>
            channel <= 0.03928 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);

        var luminance = (0.2126 * Linear(r)) + (0.7152 * Linear(g)) + (0.0722 * Linear(b));
        return 1.05 / (luminance + 0.05);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
