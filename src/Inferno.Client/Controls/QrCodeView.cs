using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using QRCoder;

namespace Inferno.Client.Controls;

/// <summary>
/// Draws <see cref="Text"/> as a QR code: black modules on white with the
/// quiet zone around them, also in the dark theme (scanners expect dark on
/// light). Each module is a whole number of pixels, so the code stays sharp.
/// </summary>
public sealed class QrCodeView : Control
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<QrCodeView, string?>(nameof(Text));

    private bool[,]? _modules;

    static QrCodeView()
    {
        AffectsRender<QrCodeView>(TextProperty);
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>The modules of the code, quiet zone included; null for no text.</summary>
    internal static bool[,]? Encode(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var rows = data.ModuleMatrix;
        var size = rows.Count;
        var modules = new bool[size, size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                modules[y, x] = rows[y][x];
            }
        }

        return modules;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty)
        {
            _modules = Encode(Text);
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var side = double.IsFinite(Width) ? Width : 220;
        return new Size(side, side);
    }

    public override void Render(DrawingContext context)
    {
        var side = Math.Min(Bounds.Width, Bounds.Height);
        if (side <= 0)
        {
            return;
        }

        context.FillRectangle(Brushes.White, new Rect(0, 0, side, side));
        if (_modules is not { } modules)
        {
            return;
        }

        var count = modules.GetLength(0);
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        // Whole device pixels per module; the rest is extra margin.
        var module = Math.Max(1, Math.Floor(side * scale / count)) / scale;
        var offset = (side - module * count) / 2;
        var geometry = new StreamGeometry();
        using (var stream = geometry.Open())
        {
            for (var y = 0; y < count; y++)
            {
                var x = 0;
                while (x < count)
                {
                    if (!modules[y, x])
                    {
                        x++;
                        continue;
                    }

                    var start = x;
                    while (x < count && modules[y, x])
                    {
                        x++;
                    }

                    var left = offset + start * module;
                    var top = offset + y * module;
                    var right = offset + x * module;
                    var bottom = top + module;
                    stream.BeginFigure(new Point(left, top), isFilled: true);
                    stream.LineTo(new Point(right, top));
                    stream.LineTo(new Point(right, bottom));
                    stream.LineTo(new Point(left, bottom));
                    stream.EndFigure(isClosed: true);
                }
            }
        }

        context.DrawGeometry(Brushes.Black, null, geometry);
    }
}
