using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Inferno.Client.Controls;

public partial class Avatar : UserControl
{
    public static readonly StyledProperty<string> AccentProperty =
        AvaloniaProperty.Register<Avatar, string>(nameof(Accent), "#F2A65A");

    public static readonly StyledProperty<string> DisplayNameProperty =
        AvaloniaProperty.Register<Avatar, string>(nameof(DisplayName), string.Empty);

    public static readonly StyledProperty<double> SizeProperty =
        AvaloniaProperty.Register<Avatar, double>(nameof(Size), 34d);

    public static readonly StyledProperty<bool> IsSpeakingProperty =
        AvaloniaProperty.Register<Avatar, bool>(nameof(IsSpeaking));

    public static readonly StyledProperty<bool> ShowStatusProperty =
        AvaloniaProperty.Register<Avatar, bool>(nameof(ShowStatus));

    public Avatar()
    {
        InitializeComponent();
        UpdateAll();
    }

    public string Accent
    {
        get => GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    public string DisplayName
    {
        get => GetValue(DisplayNameProperty);
        set => SetValue(DisplayNameProperty, value);
    }

    public double Size
    {
        get => GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    public bool IsSpeaking
    {
        get => GetValue(IsSpeakingProperty);
        set => SetValue(IsSpeakingProperty, value);
    }

    public bool ShowStatus
    {
        get => GetValue(ShowStatusProperty);
        set => SetValue(ShowStatusProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == AccentProperty ||
            change.Property == DisplayNameProperty ||
            change.Property == SizeProperty ||
            change.Property == IsSpeakingProperty ||
            change.Property == ShowStatusProperty)
        {
            UpdateAll();
        }
    }

    private void UpdateAll()
    {
        if (Root is null)
        {
            return;
        }

        var size = Math.Max(16, Size);
        Root.Width = size;
        Root.Height = size;
        Ring.CornerRadius = new CornerRadius(size * 0.31);
        Fill.CornerRadius = new CornerRadius(size * 0.27);
        Fill.Margin = new Thickness(size * 0.07);
        InitialsText.FontSize = Math.Max(9, size * 0.35);
        StatusDot.Width = Math.Max(7, size * 0.28);
        StatusDot.Height = Math.Max(7, size * 0.28);
        StatusDot.IsVisible = ShowStatus;

        Ring.BorderBrush = IsSpeaking
            ? new SolidColorBrush(Color.Parse("#5CE1E6"))
            : Brushes.Transparent;
        Ring.BorderThickness = IsSpeaking ? new Thickness(2) : new Thickness(2);

        var color = Color.TryParse(Accent, out var parsed) ? parsed : Color.Parse("#F2A65A");
        Fill.Background = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Lighten(color, 0.12), 0),
                new GradientStop(color, 0.6),
                new GradientStop(Darken(color, 0.12), 1)
            }
        };
        InitialsText.Text = BuildInitials(DisplayName);
    }

    private static string BuildInitials(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return "?";
        }

        var parts = displayName
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return "?";
        }

        if (parts.Length == 1)
        {
            return parts[0][..Math.Min(2, parts[0].Length)].ToUpperInvariant();
        }

        return string.Concat(parts[0][0], parts[^1][0]).ToUpperInvariant();
    }

    private static Color Lighten(Color color, double amount) => Color.FromRgb(
        (byte)Math.Min(255, color.R + (255 - color.R) * amount),
        (byte)Math.Min(255, color.G + (255 - color.G) * amount),
        (byte)Math.Min(255, color.B + (255 - color.B) * amount));

    private static Color Darken(Color color, double amount) => Color.FromRgb(
        (byte)(color.R * (1 - amount)),
        (byte)(color.G * (1 - amount)),
        (byte)(color.B * (1 - amount)));
}
