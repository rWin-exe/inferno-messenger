using Avalonia.Media;
using Inferno.Client.Converters;
using Xunit;

namespace Inferno.Tests;

/// <summary>Names in the color someone picked stay readable on the light theme.</summary>
public sealed class NameColorTests
{
    [Theory]
    [InlineData("#7ADBE0")]
    [InlineData("#F2A65A")]
    [InlineData("#FFE066")]
    [InlineData("#A78BFA")]
    [InlineData("#FFFFFF")]
    public void On_the_light_theme_a_name_has_at_least_4_5_to_1(string chosen)
    {
        var color = AccentBrushConverter.Readable(Color.Parse(chosen), lightTheme: true);

        Assert.True(AccentBrushConverter.ContrastOnWhite(color.R / 255.0, color.G / 255.0, color.B / 255.0) >= 4.5);
    }

    [Fact]
    public void On_the_dark_theme_the_chosen_color_stays() =>
        Assert.Equal(Color.Parse("#7ADBE0"), AccentBrushConverter.Readable(Color.Parse("#7ADBE0"), lightTheme: false));

    [Fact]
    public void A_dark_enough_color_is_left_as_it_is() =>
        Assert.Equal(Color.Parse("#1D4ED8"), AccentBrushConverter.Readable(Color.Parse("#1D4ED8"), lightTheme: true));
}
