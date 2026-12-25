using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Inferno.Client.Localization;
using Inferno.Client.Models;

namespace Inferno.Client.Views;

/// <summary>
/// A Skype-style desktop toast. It is deliberately a separate topmost window
/// instead of an OS notification so it can host a real inline reply field on
/// every desktop platform.
/// </summary>
public partial class QuickReplyToastWindow : Window
{
    private readonly DispatcherTimer _timer;
    private Func<string, Task<string?>>? _send;
    private bool _sending;
    private bool _pointerOver;
    private DateTimeOffset _idleSince = DateTimeOffset.Now;
    private int _displaySeconds = 10;

    public QuickReplyToastWindow()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += OnTimerTick;
        Opened += OnOpened;
        Closed += OnClosed;
        PointerEntered += (_, _) => _pointerOver = true;
        PointerExited += (_, _) => _pointerOver = false;
    }

    public void Setup(
        NotificationItemViewModel notification,
        Func<string, Task<string?>> send,
        int displaySeconds = 10)
    {
        DataContext = notification;
        _send = send;
        _displaySeconds = Math.Clamp(displaySeconds, 1, 10);
        _idleSince = DateTimeOffset.Now;
        _timer.Start();
    }

    /// <summary>
    /// Called by the window manager after the window has been shown. Screen
    /// working areas are in physical pixels, while Width/Bounds use DIPs.
    /// </summary>
    public void PositionOnScreen(int stackIndex)
    {
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen is null)
        {
            return;
        }

        var scale = screen.Scaling <= 0 ? RenderScaling : screen.Scaling;
        var width = (int)Math.Ceiling(Width * scale);
        var height = (int)Math.Ceiling((Bounds.Height > 1 ? Bounds.Height : 190) * scale);
        var area = screen.WorkingArea;
        var right = Math.Max(area.X, area.Right - width - 18);
        var top = Math.Max(area.Y, area.Bottom - height - 18 - stackIndex * (height + 10));
        Position = new PixelPoint(right, top);
    }

    private void OnOpened(object? sender, EventArgs e)
    {
    }

    private void OnClosed(object? sender, EventArgs e) => _timer.Stop();

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (_sending || _pointerOver || ReplyBox.IsFocused)
        {
            _idleSince = DateTimeOffset.Now;
            return;
        }

        if (DateTimeOffset.Now - _idleSince >= TimeSpan.FromSeconds(_displaySeconds))
        {
            Close();
        }
    }

    private async void OnSendClick(object? sender, RoutedEventArgs e) => await SendAsync();

    private async void OnReplyKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            return;
        }

        e.Handled = true;
        await SendAsync();
    }

    private async Task SendAsync()
    {
        if (_sending || _send is null)
        {
            return;
        }

        var text = ReplyBox.Text?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            ShowError(AppLocalization.Translate("Bitte eine Antwort eingeben."));
            return;
        }

        _sending = true;
        SendButton.IsEnabled = false;
        ErrorText.IsVisible = false;
        try
        {
            var error = await _send(text);
            if (error is null)
            {
                Close();
                return;
            }

            ShowError(error);
        }
        finally
        {
            _sending = false;
            SendButton.IsEnabled = true;
        }
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.IsVisible = true;
    }

    private void OnOpenClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is NotificationItemViewModel { OpenCommand: { } command })
        {
            command.Execute(null);
        }

        Close();
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
