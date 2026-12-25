using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Client.ViewModels;

namespace Inferno.Client.Views;

public partial class ShellWindow : Window
{
    private readonly SettingsStore _settings;
    private readonly DialogService _dialogs = null!;
    private bool _pttDown;
    private bool _forceClose;
    private TrayIcon? _trayIcon;
    private NativeMenuItem? _muteItem;
    private NativeMenuItem? _leaveItem;
    private Button? _suppressEmojiClick;
    private DispatcherTimer? _emojiHoldTimer;
    private Button? _emojiHoldButton;
    private FlyoutBase? _activeReactionFlyout;
    private readonly List<QuickReplyToastWindow> _quickReplyToasts = [];

    public ShellWindow()
    {
        InitializeComponent();
        _settings = null!;

        // A choice is made with one click; the menu need not stay open.
        // Closed after the click has run its command.
        DisappearingChoicesList.AddHandler(
            Button.ClickEvent,
            (_, _) => Dispatcher.UIThread.Post(() => DisappearingButton.Flyout?.Hide(), DispatcherPriority.Background));
    }

    public ShellWindow(ShellViewModel viewModel, SettingsStore settings, DialogService dialogs) : this()
    {
        ViewModel = viewModel;
        _settings = settings;
        _dialogs = dialogs;
        DataContext = viewModel;
        dialogs.Owner = this;

        viewModel.ScrollToLatestRequested += ScrollToLatest;
        ChatScroll.ScrollChanged += (_, _) => UpdateJumpToLatest();
        viewModel.FollowLatestRequested += FollowLatest;
        viewModel.ScrollToMessageRequested += ScrollToMessage;
        viewModel.ComposerFocusRequested += FocusComposer;
        viewModel.NotificationActivated += OnNotificationActivated;
        viewModel.QuickReplyNotificationRequested += ShowQuickReplyToast;
        viewModel.SetWindowActive(IsActive);
        Opened += (_, _) => viewModel.SetWindowActive(true);
        Activated += (_, _) => viewModel.SetWindowActive(true);
        Deactivated += (_, _) =>
        {
            viewModel.SetWindowActive(false);
            ReleasePushToTalk();
        };
        Closed += (_, _) =>
        {
            ReleasePushToTalk();
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            viewModel.NotificationActivated -= OnNotificationActivated;
            viewModel.QuickReplyNotificationRequested -= ShowQuickReplyToast;
            CloseQuickReplyToasts();
            _trayIcon?.Dispose();
            _trayIcon = null;
            if (Application.Current is { } application)
            {
                TrayIcon.SetIcons(application, new TrayIcons());
            }

            viewModel.Dispose();
        };

        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnPreviewKeyUp, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnWindowPointerPressed, RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        CreateTrayIcon(viewModel);
        Closing += OnClosing;
        Deactivated += (_, _) => ViewModel?.CloseEmojiPicker();
    }

    public ShellViewModel ViewModel { get; private set; } = null!;

    private void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel is null || !ViewModel.IsEmojiPickerOpen)
        {
            return;
        }

        var source = e.Source as Visual;
        if (IsInside(source, EmojiPickerPanel) || IsInside(source, EmojiToggleButton))
        {
            return;
        }

        ViewModel.CloseEmojiPicker();
    }

    private static bool IsInside(Visual? source, Visual target)
    {
        for (var current = source; current is not null; current = current.GetVisualParent())
        {
            if (ReferenceEquals(current, target))
            {
                return true;
            }
        }

        return false;
    }

    private void OnReactionFlyoutClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Flyout: { } flyout })
        {
            _activeReactionFlyout = flyout;
        }
    }

    private void OnReactionOptionClicked(object? sender, RoutedEventArgs e)
    {
        // Let the bound command finish first. Closing the flyout synchronously
        // here detaches the option button before Avalonia invokes its command.
        var flyout = _activeReactionFlyout;
        _activeReactionFlyout = null;
        if (flyout is not null)
        {
            Dispatcher.UIThread.Post(flyout.Hide, DispatcherPriority.Background);
        }
    }

    private void CreateTrayIcon(ShellViewModel viewModel)
    {
        try
        {
            _trayIcon = new TrayIcon
            {
                Icon = new WindowIcon(AssetLoader.Open(
                    new Uri("avares://Inferno.Client/Assets/inferno.ico"))),
                ToolTipText = "Inferno",
                IsVisible = true
            };

            var show = new NativeMenuItem(AppLocalization.Translate("Inferno anzeigen"));
            show.Click += (_, _) => RestoreFromTray();
            _muteItem = new NativeMenuItem(AppLocalization.Translate("Mikrofon stummschalten"))
            {
                Command = viewModel.ToggleMuteCommand
            };
            _leaveItem = new NativeMenuItem(AppLocalization.Translate("Voice verlassen"))
            {
                Command = viewModel.DisconnectVoiceCommand
            };
            var exit = new NativeMenuItem(AppLocalization.Translate("Beenden"));
            exit.Click += (_, _) =>
            {
                _forceClose = true;
                _trayIcon?.Dispose();
                Close();
            };

            var menu = new NativeMenu();
            menu.Items.Add(show);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(_muteItem);
            menu.Items.Add(_leaveItem);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(exit);
            _trayIcon.Menu = menu;
            _trayIcon.Clicked += (_, _) => RestoreFromTray();
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
            UpdateTrayState();
            TrayIcon.SetIcons(Application.Current!, new TrayIcons { _trayIcon });
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not create the tray icon; background mode stays unavailable.");
            _trayIcon = null;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.IsVoiceConnected)
            or nameof(ShellViewModel.IsVoiceReconnecting)
            or nameof(ShellViewModel.IsMuted)
            or nameof(ShellViewModel.ActiveVoiceRoomName)
            or nameof(ShellViewModel.WindowTitle))
        {
            UpdateTrayState();
        }
    }

    private void UpdateTrayState()
    {
        if (_trayIcon is null)
        {
            return;
        }

        _trayIcon.ToolTipText = ViewModel.IsVoiceReconnecting
            ? AppLocalization.Format("{0} · Voice wird wiederhergestellt", ViewModel.WindowTitle)
            : ViewModel.IsVoiceConnected
                ? AppLocalization.Format(
                    "{0} · Voice in {1}", ViewModel.WindowTitle, ViewModel.ActiveVoiceRoomName)
                : ViewModel.WindowTitle;
        if (_muteItem is not null)
        {
            _muteItem.Header = AppLocalization.Translate(
                ViewModel.IsMuted ? "Mikrofon aktivieren" : "Mikrofon stummschalten");
        }

        if (_leaveItem is not null)
        {
            _leaveItem.IsEnabled = ViewModel.IsVoiceConnected || ViewModel.IsVoiceReconnecting;
        }
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        // Only the user's close button hides the window to the tray during
        // voice. A close from code (sign-out, kick, expired session) has to
        // close: hiding it kept the previous account's chat window alive in
        // the background, reachable from its tray icon, and the process never
        // exited.
        if (_forceClose || _trayIcon is null || e.IsProgrammatic)
        {
            return;
        }

        if (!ViewModel.IsVoiceConnected &&
            !ViewModel.IsVoiceConnecting &&
            !ViewModel.IsVoiceReconnecting)
        {
            return;
        }

        e.Cancel = true;
        Hide();
    }

    private void ScrollToLatest()
    {
        Dispatcher.UIThread.Post(
            () => ChatScroll.ScrollToEnd(),
            DispatcherPriority.Background);
    }

    /// <summary>
    /// Asked right after a message was added, before it is laid out: the
    /// scroll position is still the one from before it arrived.
    /// </summary>
    private void FollowLatest()
    {
        if (ChatScroll.Offset.Y + ChatScroll.Viewport.Height >= ChatScroll.Extent.Height - FollowLatestSlack)
        {
            // Nobody is reading further up: the oldest messages may go.
            ViewModel?.TrimShownHistory();
            ScrollToLatest();
        }
    }

    /// <summary>How far from the end (in pixels) the list still counts as "at the end".</summary>
    private const double FollowLatestSlack = 96;

    /// <summary>
    /// Offers the way back down once the newest message is more than half
    /// a screen away (and at least a few lines).
    /// </summary>
    private void UpdateJumpToLatest()
    {
        var distance = ChatScroll.Extent.Height - (ChatScroll.Offset.Y + ChatScroll.Viewport.Height);
        JumpToLatestButton.IsVisible = distance > Math.Max(160, ChatScroll.Viewport.Height / 2);
    }

    private void OnJumpToLatestClicked(object? sender, RoutedEventArgs e)
    {
        // After a jump to a search hit the newest messages are not loaded yet.
        if (ViewModel?.HasNewerMessages == true && ViewModel.JumpToLatestCommand.CanExecute(null))
        {
            ViewModel.JumpToLatestCommand.Execute(null);
            return;
        }

        ChatScroll.ScrollToEnd();
    }

    private void ScrollToMessage(MessageViewModel target)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var control = ChatScroll
                .GetVisualDescendants()
                .OfType<Control>()
                .FirstOrDefault(item => ReferenceEquals(item.DataContext, target) && item.Bounds.Height > 0);
            control?.BringIntoView();
        }, DispatcherPriority.Background);
    }

    private void OnNotificationActivated() => NotificationsButton.Flyout?.Hide();

    private void OnQuickSwitcherClicked(object? sender, RoutedEventArgs e) => OpenQuickSwitcher();

    /// <summary>Ctrl+K: jump to a room or whisper by typing part of its name.</summary>
    private void OpenQuickSwitcher()
    {
        if (ViewModel is null || DialogLayer.HasOpenDialog)
        {
            return;
        }

        _ = _dialogs.ShowQuickSwitcherAsync(ViewModel.Rooms, ViewModel.Whispers);
    }

    private void ShowQuickReplyToast(NotificationItemViewModel notification)
    {
        var displaySeconds = _settings.Current.NotificationDisplaySeconds;
        if (displaySeconds <= 0)
        {
            return;
        }

        while (_quickReplyToasts.Count >= 3)
        {
            // Close() raises Closed synchronously, and its handler already
            // removes the toast. RemoveAt(0) afterwards dropped the next toast
            // from the list without closing it, leaving it on screen for good.
            var oldest = _quickReplyToasts[0];
            oldest.Close();
            _quickReplyToasts.Remove(oldest);
        }

        var toast = new QuickReplyToastWindow();
        toast.Setup(
            notification,
            text => ViewModel.SendQuickReplyAsync(notification, text),
            displaySeconds);
        toast.Closed += (_, _) =>
        {
            _quickReplyToasts.Remove(toast);
            RepositionQuickReplyToasts();
        };
        _quickReplyToasts.Add(toast);
        toast.Show();
        Dispatcher.UIThread.Post(RepositionQuickReplyToasts, DispatcherPriority.Background);
        DispatcherTimer.RunOnce(RepositionQuickReplyToasts, TimeSpan.FromMilliseconds(120));
    }

    private void RepositionQuickReplyToasts()
    {
        var toasts = _quickReplyToasts.ToArray();
        for (int index = toasts.Length - 1, stack = 0; index >= 0; index--, stack++)
        {
            toasts[index].PositionOnScreen(stack);
        }
    }

    private void CloseQuickReplyToasts()
    {
        foreach (var toast in _quickReplyToasts.ToArray())
        {
            toast.Close();
        }

        _quickReplyToasts.Clear();
    }

    private void FocusComposer()
    {
        Dispatcher.UIThread.Post(() =>
        {
            ComposerBox.Focus();
            ComposerBox.CaretIndex = ComposerBox.Text?.Length ?? 0;
        }, DispatcherPriority.Background);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetFiles()?.Any() == true)
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        var paths = e.DataTransfer.TryGetFiles()?
            .Select(file => file.TryGetLocalPath())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Cast<string>()
            .ToArray() ?? [];
        if (paths.Length == 0)
        {
            return;
        }

        e.Handled = true;
        _ = ViewModel.AttachDroppedFilesAsync(paths);
    }

    private async Task PasteAttachmentFromClipboardAsync()
    {
        if (Clipboard is not { } clipboard)
        {
            return;
        }

        string? temporary = null;
        string? folder = null;
        try
        {
            var dataTransfer = await clipboard.TryGetDataAsync();
            if (dataTransfer is null)
            {
                return;
            }

            using (dataTransfer)
            {
                var files = await dataTransfer.TryGetFilesAsync();
                var path = files?
                    .Select(item => item.TryGetLocalPath())
                    .FirstOrDefault(localPath => !string.IsNullOrWhiteSpace(localPath));
                if (path is not null)
                {
                    var paths = files!
                        .Select(item => item.TryGetLocalPath())
                        .Where(localPath => !string.IsNullOrWhiteSpace(localPath))
                        .Cast<string>()
                        .ToArray();
                    await ViewModel.AttachDroppedFilesAsync(paths);
                    return;
                }

                var bitmap = await dataTransfer.TryGetBitmapAsync();
                if (bitmap is null)
                {
                    return;
                }

                try
                {
                    // The file name travels with the attachment and is what the
                    // others see: "Bild 2026-12-15 12.49.png", in a folder of
                    // its own so that two pastes never meet.
                    folder = Path.Combine(Path.GetTempPath(), $"inferno-paste-{Guid.NewGuid():N}");
                    if (OperatingSystem.IsWindows())
                    {
                        Directory.CreateDirectory(folder);
                    }
                    else
                    {
                        Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    }

                    temporary = Path.Combine(folder, PastedImageName(DateTime.Now));

                    // Readable by this user only: with the default mode a
                    // pasted screenshot, also one meant for an encrypted
                    // conversation, was readable by every local account
                    // while it was uploaded.
                    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                    if (!OperatingSystem.IsWindows())
                    {
                        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    }

                    await using var stream = new FileStream(temporary, options);
                    bitmap.Save(stream, PngBitmapEncoderOptions.Default);
                }
                finally
                {
                    bitmap.Dispose();
                }

                await ViewModel.AttachDroppedFileAsync(temporary);
            }
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Pasting an attachment from the clipboard failed.");
        }
        finally
        {
            if (folder is not null)
            {
                try
                {
                    Directory.Delete(folder, recursive: true);
                }
                catch
                {
                }
            }
        }
    }

    /// <summary>The name a pasted image is sent under, in the language of the app.</summary>
    internal static string PastedImageName(DateTime now) =>
        $"{AppLocalization.Translate("Bild")} {now.ToString("yyyy-MM-dd HH.mm.ss", System.Globalization.CultureInfo.InvariantCulture)}.png";

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        // An open dialog has the keyboard: no shortcuts and no push-to-talk
        // behind it (the settings capture a new push-to-talk key there).
        if (DialogLayer.HasOpenDialog)
        {
            return;
        }

        var settings = _settings.Current;
        if (ViewModel.IsVoiceConnected &&
            string.Equals(settings.VoiceMode, AppSettings.VoiceModePtt, StringComparison.Ordinal) &&
            string.Equals(e.Key.ToString(), settings.PushToTalkKey, StringComparison.Ordinal))
        {
            if (!_pttDown)
            {
                _pttDown = true;
                ViewModel.SetPushToTalkHeld(true);
            }

            e.Handled = true;
            return;
        }

        if (e.Key == Key.F1 && e.KeyModifiers == KeyModifiers.None)
        {
            _ = _dialogs.ShowShortcutsAsync();
            e.Handled = true;
            return;
        }

        // Ctrl on Windows and Linux, ⌘ on a Mac.
        var command = this.GetPlatformSettings()?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
        if (e.KeyModifiers.HasFlag(command) &&
            e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            if (e.Key == Key.Down && ViewModel.SelectNextRoomCommand.CanExecute(null))
            {
                ViewModel.SelectNextRoomCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Up && ViewModel.SelectPreviousRoomCommand.CanExecute(null))
            {
                ViewModel.SelectPreviousRoomCommand.Execute(null);
                e.Handled = true;
                return;
            }
        }

        // Not with Alt: AltGr is Ctrl+Alt on Windows, and on layouts where
        // "[" or "@" are typed with it (AltGr+F, AltGr+V) typing the
        // character opened the search or uploaded the clipboard.
        if (e.KeyModifiers.HasFlag(command) && !e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            if (e.Key == Key.F && ViewModel.OpenSearchCommand.CanExecute(null))
            {
                ViewModel.OpenSearchCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.K && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                OpenQuickSwitcher();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.OemComma && ViewModel.OpenSettingsCommand.CanExecute(null))
            {
                ViewModel.OpenSettingsCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                switch (e.Key)
                {
                    case Key.M when ViewModel.ToggleMuteCommand.CanExecute(null):
                        ViewModel.ToggleMuteCommand.Execute(null);
                        e.Handled = true;
                        return;
                    case Key.D when ViewModel.ToggleDeafenCommand.CanExecute(null):
                        ViewModel.ToggleDeafenCommand.Execute(null);
                        e.Handled = true;
                        return;
                    case Key.J when ViewModel.ToggleVoiceCommand.CanExecute(null):
                        ViewModel.ToggleVoiceCommand.Execute(null);
                        e.Handled = true;
                        return;
                    case Key.S when ViewModel.ToggleScreenShareCommand.CanExecute(null):
                        ViewModel.ToggleScreenShareCommand.Execute(null);
                        e.Handled = true;
                        return;
                    case Key.U when ViewModel.SelectNextUnreadRoomCommand.CanExecute(null):
                        ViewModel.SelectNextUnreadRoomCommand.Execute(null);
                        e.Handled = true;
                        return;
                    case Key.R when ViewModel.MarkAllReadCommand.CanExecute(null):
                        ViewModel.MarkAllReadCommand.Execute(null);
                        e.Handled = true;
                        return;
                }
            }
        }

        if (e.Key == Key.Escape)
        {
            if (ViewModel.IsEmojiPickerOpen)
            {
                ViewModel.CloseEmojiPicker();
                e.Handled = true;
                return;
            }

            if (ViewModel.IsReplying && ViewModel.CancelReplyCommand.CanExecute(null))
            {
                ViewModel.CancelReplyCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (ViewModel.IsEditing && ViewModel.CancelEditCommand.CanExecute(null))
            {
                ViewModel.CancelEditCommand.Execute(null);
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.V &&
            e.KeyModifiers.HasFlag(command) &&
            !e.KeyModifiers.HasFlag(KeyModifiers.Alt) &&
            ComposerBox.IsFocused)
        {
            _ = PasteAttachmentFromClipboardAsync();
        }

        if (e.Key == Key.F6)
        {
            var areas = new Control[] { RoomScroll, ChatScroll, MemberScroll, ComposerBox };
            var visible = areas.Where(area => area.IsEffectivelyVisible).ToArray();
            if (visible.Length == 0)
            {
                return;
            }

            var current = FocusManager?.GetFocusedElement();
            var index = Array.FindIndex(
                visible,
                area => ReferenceEquals(area, current) || area.IsKeyboardFocusWithin);
            var direction = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1;
            var next = index < 0
                ? direction > 0 ? 0 : visible.Length - 1
                : (index + direction + visible.Length) % visible.Length;
            visible[next].Focus();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift) && ComposerBox.IsFocused)
        {
            if (ViewModel.SendMessageCommand.CanExecute(null))
            {
                ViewModel.SendMessageCommand.Execute(null);
            }

            // Enter sends; while sending is not possible (e.g. reconnecting)
            // it must not turn into a line break that would end up in the
            // message once it can be sent. Shift+Enter adds a line.
            e.Handled = true;
        }
    }

    private void OnEmojiButtonLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag as string == "emoji-hooked")
        {
            return;
        }

        button.Tag = "emoji-hooked";
        button.AddHandler(InputElement.PointerPressedEvent, OnEmojiPointerPressed,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        button.AddHandler(InputElement.PointerReleasedEvent, OnEmojiPointerReleased,
            RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void OnEmojiPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _suppressEmojiClick = null;
        if (sender is not Button { DataContext: EmojiItem item } button ||
            !item.HasVariants ||
            !e.GetCurrentPoint(button).Properties.IsLeftButtonPressed)
        {
            return;
        }

        StopEmojiHold();
        _emojiHoldButton = button;
        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(450)
        };
        timer.Tick += (_, _) =>
        {
            if (!ReferenceEquals(_emojiHoldButton, button))
            {
                return;
            }

            timer.Stop();
            _suppressEmojiClick = button;
            ViewModel.EmojiVariants = item.Variants;
            ViewModel.IsEmojiVariantPickerOpen = true;
        };
        _emojiHoldTimer = timer;
        timer.Start();
    }

    private void OnEmojiPointerReleased(object? sender, PointerReleasedEventArgs e) => StopEmojiHold();

    private void StopEmojiHold()
    {
        _emojiHoldTimer?.Stop();
        _emojiHoldTimer = null;
        _emojiHoldButton = null;
    }

    private void OnEmojiPicked(object? sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, _suppressEmojiClick))
        {
            _suppressEmojiClick = null;
            e.Handled = true;
            return;
        }

        if (sender is not Button { DataContext: EmojiItem item })
        {
            return;
        }

        StopEmojiHold();
        InsertEmoji(item.Emoji);
        ViewModel.EmojiVariants = [];
        ViewModel.IsEmojiVariantPickerOpen = false;
        e.Handled = true;
    }

    private void OnEmojiVariantPicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Content: string variant })
        {
            return;
        }

        InsertEmoji(variant);
        _suppressEmojiClick = null;
        ViewModel.EmojiVariants = [];
        ViewModel.IsEmojiVariantPickerOpen = false;
        e.Handled = true;
    }

    private void InsertEmoji(string emoji)
    {
        var text = ComposerBox.Text ?? string.Empty;
        var start = Math.Clamp(ComposerBox.SelectionStart, 0, text.Length);
        var end = Math.Clamp(ComposerBox.SelectionEnd, start, text.Length);
        var updated = text[..start] + emoji + text[end..];
        if (updated.Length > ViewModel.MessageMaxLength)
        {
            return;
        }

        ComposerBox.Text = updated;
        ComposerBox.CaretIndex = start + emoji.Length;
        ComposerBox.SelectionStart = ComposerBox.CaretIndex;
        ComposerBox.SelectionEnd = ComposerBox.CaretIndex;
        ComposerBox.Focus();
    }


    private void OnPreviewKeyUp(object? sender, KeyEventArgs e)
    {
        var settings = _settings.Current;
        if (_pttDown &&
            string.Equals(e.Key.ToString(), settings.PushToTalkKey, StringComparison.Ordinal))
        {
            _pttDown = false;
            ViewModel.SetPushToTalkHeld(false);
            e.Handled = true;
        }
    }

    private void ReleasePushToTalk()
    {
        if (!_pttDown)
        {
            return;
        }

        _pttDown = false;
        ViewModel.SetPushToTalkHeld(false);
    }
}
