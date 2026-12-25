using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Inferno.Client.Localization;
using Inferno.Client.Services;

namespace Inferno.Client.Mobile.Views;

public partial class MobileImageViewer : UserControl
{
    private const double MinScale = 0.05;
    private const double MaxScale = 8;
    private Bitmap? _bitmap;

    // Changes with every load and on close, so a decode that finishes late
    // never shows an older image or one in a closed viewer.
    private int _generation;
    private double _scale = 1;
    private bool _fitMode = true;
    private bool _dragging;
    private Point _dragStart;
    private Vector _dragOffset;

    public MobileImageViewer()
    {
        InitializeComponent();
        SizeChanged += (_, _) =>
        {
            if (_fitMode)
            {
                Dispatcher.UIThread.Post(FitToWindow, DispatcherPriority.Background);
            }
        };
    }

    public event Action? CloseRequested;

    public void Load(string fileName, byte[] content)
    {
        FileNameText.Text = fileName;
        FileSizeText.Text = FormatSize(content.Length);

        _ = ShowAsync(content, ++_generation);
    }

    /// <summary>
    /// Decodes off the UI thread: even within the decoder's limits a large
    /// photo takes long enough to freeze the window.
    /// </summary>
    private async Task ShowAsync(byte[] content, int generation)
    {
        Bitmap? bitmap;
        try
        {
            bitmap = await Task.Run(() => SafeImageDecoder.TryDecode(content));
        }
        catch (Exception)
        {
            bitmap = null;
        }

        if (generation != _generation)
        {
            bitmap?.Dispose();
            return;
        }

        if (bitmap is null)
        {
            FileSizeText.Text = AppLocalization.Translate("Dieses Bildformat konnte nicht angezeigt werden.");
            return;
        }

        _bitmap?.Dispose();
        _bitmap = bitmap;
        PreviewImage.Source = bitmap;
        Dispatcher.UIThread.Post(FitToWindow, DispatcherPriority.Loaded);
    }

    public void CloseViewer()
    {
        _generation++;
        PreviewImage.Source = null;
        _bitmap?.Dispose();
        _bitmap = null;
        CloseRequested?.Invoke();
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => CloseViewer();

    private void OnFitToWindow(object? sender, RoutedEventArgs e) => FitToWindow();

    private void OnActualSize(object? sender, RoutedEventArgs e)
    {
        _fitMode = false;
        SetScale(1);
    }

    private void OnZoomIn(object? sender, RoutedEventArgs e) => AdjustZoom(1.2);

    private void OnZoomOut(object? sender, RoutedEventArgs e) => AdjustZoom(1 / 1.2);

    private void AdjustZoom(double factor)
    {
        _fitMode = false;
        SetScale(_scale * factor);
    }

    private void FitToWindow()
    {
        if (_bitmap is null)
        {
            return;
        }

        var width = Math.Max(1, ImageScroll.Viewport.Width > 1
            ? ImageScroll.Viewport.Width
            : ImageScroll.Bounds.Width);
        var height = Math.Max(1, ImageScroll.Viewport.Height > 1
            ? ImageScroll.Viewport.Height
            : ImageScroll.Bounds.Height);
        var fit = Math.Min(
            width / Math.Max(1, _bitmap.PixelSize.Width),
            height / Math.Max(1, _bitmap.PixelSize.Height));
        _fitMode = true;
        SetScale(Math.Clamp(fit, MinScale, 1));
        ImageScroll.Offset = new Vector(
            Math.Max(0, (ImageScroll.Extent.Width - ImageScroll.Viewport.Width) / 2),
            Math.Max(0, (ImageScroll.Extent.Height - ImageScroll.Viewport.Height) / 2));
    }

    private void SetScale(double scale)
    {
        var previous = _scale;
        _scale = Math.Clamp(scale, MinScale, MaxScale);
        if (ZoomHost.LayoutTransform is ScaleTransform transform)
        {
            transform.ScaleX = _scale;
            transform.ScaleY = _scale;
        }

        ZoomText.Text = $"{_scale * 100:0} %";
        if (previous > 0 && Math.Abs(previous - _scale) > 0.0001)
        {
            var ratio = _scale / previous;
            ImageScroll.Offset = new Vector(
                ImageScroll.Offset.X * ratio,
                ImageScroll.Offset.Y * ratio);
        }
    }

    private void OnImagePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_bitmap is null)
        {
            return;
        }

        var point = e.GetCurrentPoint(PreviewImage);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        _dragging = true;
        _dragStart = e.GetPosition(this);
        _dragOffset = ImageScroll.Offset;
        e.Pointer.Capture(PreviewImage);
        e.Handled = true;
    }

    private void OnImagePointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        var delta = e.GetPosition(this) - _dragStart;
        ImageScroll.Offset = new Vector(
            Math.Max(0, _dragOffset.X - delta.X),
            Math.Max(0, _dragOffset.Y - delta.Y));
        e.Handled = true;
    }

    private void OnImagePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnImagePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _dragging = false;

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024 * 1024)
        {
            return $"{bytes / 1024d:0.#} KB";
        }

        return $"{bytes / (1024d * 1024d):0.#} MB";
    }
}
