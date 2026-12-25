using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Inferno.Client.Controls;

/// <summary>Where a dialog sits in the window.</summary>
public enum DialogPlacement
{
    /// <summary>In the middle: questions, forms, settings.</summary>
    Center,

    /// <summary>Near the top, like a command palette: search.</summary>
    Top,

    /// <summary>Over the whole window on a dark backdrop, without a card: pictures.</summary>
    Lightbox
}

/// <summary>How a dialog shows and what dismisses it.</summary>
/// <param name="Width">The width of the card; a smaller window makes it narrower.</param>
/// <param name="Height">A fixed height for large dialogs; without one the card fits its content.</param>
/// <param name="Title">The name screen readers announce.</param>
/// <param name="Placement">Where the card sits.</param>
/// <param name="CloseOnScrimClick">A click beside the card closes it (search, pictures), with <paramref name="DismissResult"/>.</param>
/// <param name="CloseOnEscape">Esc closes it with <paramref name="DismissResult"/>.</param>
/// <param name="DismissResult">The result when Esc or a click beside the card closes it.</param>
public sealed record DialogOptions(
    double Width = 460,
    double? Height = null,
    string? Title = null,
    DialogPlacement Placement = DialogPlacement.Center,
    bool CloseOnScrimClick = false,
    bool CloseOnEscape = true,
    object? DismissResult = null);

/// <summary>
/// Shows dialogs inside a window instead of in windows of their own: what
/// lies behind dims and blurs, the dialog sits on top as a card with a clear
/// frame and shadow, opens and closes with a short animation, keeps the
/// keyboard to itself and gives the focus back when it closes. Dialogs can
/// lie on top of each other; only the topmost takes input.
/// </summary>
/// <remarks>
/// A window puts one layer above its content (last child of its root
/// panel). Views in a dialog close it with <see cref="Close"/>.
/// </remarks>
public sealed class DialogLayer : Panel
{
    private readonly List<DialogFrame> _frames = [];

    public DialogLayer()
    {
        IsVisible = false;
        ZIndex = 1000;
    }

    /// <summary>Raised when the first dialog opens or the last one closes.</summary>
    public event EventHandler? HasOpenDialogChanged;

    public bool HasOpenDialog => _frames.Count > 0;

    /// <summary>Shows <paramref name="content"/> as a dialog and waits until it is closed.</summary>
    /// <returns>What <see cref="Close"/> passed, or <see cref="DialogOptions.DismissResult"/>.</returns>
    public Task<object?> ShowAsync(Control content, DialogOptions options)
    {
        Dispatcher.UIThread.VerifyAccess();
        var previousFocus = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        var frame = new DialogFrame(this, content, options, previousFocus);

        foreach (var below in _frames)
        {
            below.IsHitTestVisible = false;
        }

        _frames.Add(frame);
        Children.Add(frame);
        if (_frames.Count == 1)
        {
            IsVisible = true;
            HasOpenDialogChanged?.Invoke(this, EventArgs.Empty);
        }

        frame.Open();
        return frame.Result;
    }

    /// <summary>Closes the dialog that holds <paramref name="content"/>.</summary>
    public static void Close(Visual content, object? result = null) =>
        content.FindAncestorOfType<DialogFrame>(includeSelf: true)?.Close(result);

    /// <summary>The layer of the window that <paramref name="visual"/> belongs to, if it has one.</summary>
    public static DialogLayer? Find(Visual visual)
    {
        var root = TopLevel.GetTopLevel(visual) ?? visual;
        return root.GetVisualDescendants().OfType<DialogLayer>().FirstOrDefault();
    }

    internal void Remove(DialogFrame frame)
    {
        _frames.Remove(frame);
        Children.Remove(frame);
        if (_frames.Count > 0)
        {
            _frames[^1].IsHitTestVisible = true;
            return;
        }

        IsVisible = false;
        HasOpenDialogChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>One open dialog: the dimmed backdrop and the card on it.</summary>
    internal sealed class DialogFrame : Grid
    {
        private const double EdgeMargin = 24;
        private const double TopMargin = 72;

        private readonly DialogLayer _layer;
        private readonly DialogOptions _options;
        private readonly IInputElement? _previousFocus;
        private readonly Border _scrim;
        private readonly Border _card;
        private readonly TaskCompletionSource<object?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _closing;

        public DialogFrame(DialogLayer layer, Control content, DialogOptions options, IInputElement? previousFocus)
        {
            _layer = layer;
            _options = options;
            _previousFocus = previousFocus;

            // Look and motion (fading in, a slight rise) come from the styles
            // dialogScrim, dialogCard and dialogLightbox in Components.axaml.
            var lightbox = options.Placement == DialogPlacement.Lightbox;
            _scrim = new Border { Opacity = 0 };
            _scrim.Classes.Add("dialogScrim");
            if (lightbox)
            {
                _scrim.Classes.Add("lightbox");
            }

            _scrim.PointerPressed += OnScrimPressed;

            _card = new Border
            {
                Child = content,
                Opacity = 0,
                RenderTransform = TransformOperations.Parse("scale(0.96) translateY(8px)"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = options.Placement == DialogPlacement.Top ? VerticalAlignment.Top : VerticalAlignment.Center,
                Margin = options.Placement == DialogPlacement.Top ? new Thickness(EdgeMargin, TopMargin, EdgeMargin, EdgeMargin) : new Thickness(EdgeMargin)
            };
            if (lightbox)
            {
                _card.Classes.Add("dialogLightbox");
                _card.HorizontalAlignment = HorizontalAlignment.Stretch;
                _card.VerticalAlignment = VerticalAlignment.Stretch;
                _card.Margin = default;
            }
            else
            {
                _card.Classes.Add("dialogCard");
                _card.Width = options.Width;
                if (options.Height is { } height)
                {
                    _card.Height = height;
                }
            }

            KeyboardNavigation.SetTabNavigation(_card, KeyboardNavigationMode.Cycle);
            if (options.Title is { } title)
            {
                AutomationProperties.SetName(_card, title);
            }

            Children.Add(_scrim);
            Children.Add(_card);
            KeyDown += OnKeyDown;
            _layer.PropertyChanged += OnLayerPropertyChanged;
            FitToLayer();
        }

        public Task<object?> Result => _result.Task;

        public void Open()
        {
            // One frame later, so the transitions see a change from the start values.
            Dispatcher.UIThread.Post(() =>
            {
                _scrim.Opacity = 1;
                _card.Opacity = 1;
                _card.RenderTransform = TransformOperations.Parse("scale(1) translateY(0px)");
                FocusFirst();
            }, DispatcherPriority.Loaded);
        }

        public void Close(object? result)
        {
            if (_closing)
            {
                return;
            }

            _closing = true;
            IsHitTestVisible = false;
            _scrim.Opacity = 0;
            _card.Opacity = 0;
            _card.RenderTransform = TransformOperations.Parse("scale(0.98) translateY(4px)");
            var duration = this.TryFindResource("MotionFast", out var value) && value is TimeSpan span ? span : TimeSpan.Zero;
            DispatcherTimer.RunOnce(
                () =>
                {
                    _layer.PropertyChanged -= OnLayerPropertyChanged;
                    _layer.Remove(this);
                    if (_previousFocus is Visual previous && TopLevel.GetTopLevel(previous) is not null)
                    {
                        _previousFocus.Focus();
                    }

                    _result.TrySetResult(result);
                },
                duration + TimeSpan.FromMilliseconds(20));
        }

        private void OnKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Handled)
            {
                return;
            }

            // Only Esc: marking other keys as handled would also stop the
            // text input that follows them. The window behind keeps its
            // shortcuts to itself while a dialog is open (HasOpenDialog).
            if (e.Key == Key.Escape && _options.CloseOnEscape)
            {
                Close(_options.DismissResult);
                e.Handled = true;
            }
        }

        private void OnScrimPressed(object? sender, PointerPressedEventArgs e)
        {
            e.Handled = true;
            if (_options.CloseOnScrimClick)
            {
                Close(_options.DismissResult);
            }
        }

        private void OnLayerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == BoundsProperty)
            {
                FitToLayer();
            }
        }

        // A small window makes a dialog smaller; its content scrolls.
        private void FitToLayer()
        {
            var bounds = _layer.Bounds;
            if (bounds.Width <= 0 || bounds.Height <= 0 || _options.Placement == DialogPlacement.Lightbox)
            {
                return;
            }

            var top = _options.Placement == DialogPlacement.Top ? TopMargin : EdgeMargin;
            _card.MaxWidth = Math.Max(240, bounds.Width - (2 * EdgeMargin));
            _card.MaxHeight = Math.Max(200, bounds.Height - top - EdgeMargin);
        }

        private void FocusFirst()
        {
            // The marked element, else the first field or button: text that
            // can be selected is focusable too, but nothing to start with.
            var target = _card.GetVisualDescendants()
                .OfType<InputElement>()
                .Where(element => element.Focusable && element.IsEffectivelyVisible && element.IsEffectivelyEnabled)
                .Where(element => element is not SelectableTextBlock and not ScrollViewer)
                .OrderByDescending(element => GetFocusOnOpen(element))
                .FirstOrDefault();
            if (target is not null)
            {
                target.Focus();
            }
            else
            {
                _card.Focusable = true;
                _card.Focus();
            }
        }

    }

    /// <summary>The element that gets the focus when its dialog opens (otherwise the first one that can).</summary>
    public static readonly AttachedProperty<bool> FocusOnOpenProperty =
        AvaloniaProperty.RegisterAttached<DialogLayer, InputElement, bool>("FocusOnOpen");

    public static bool GetFocusOnOpen(InputElement element) => element.GetValue(FocusOnOpenProperty);

    public static void SetFocusOnOpen(InputElement element, bool value) => element.SetValue(FocusOnOpenProperty, value);
}
