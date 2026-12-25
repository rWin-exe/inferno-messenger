using System.Globalization;
using Avalonia.Data.Converters;
using Inferno.Client.Localization;

namespace Inferno.Client.Converters;

public sealed class LocalizeConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string text ? AppLocalization.Translate(text) : value;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value;
}
