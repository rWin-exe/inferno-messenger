using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Client.ViewModels;

namespace Inferno.Client.Mobile.Views;

public partial class ShellView : UserControl
{
    private readonly ShellViewModel _viewModel;
    private readonly DialogService? _dialogs;
    private readonly ScreenShareViewerViewModel? _screenShareViewer;
    private readonly SettingsViewModel? _settingsViewModel;
    private readonly AdminViewModel? _adminViewModel;
    private readonly SearchViewModel? _searchViewModel;
    private readonly PrivateRoomViewModel? _privateRoomViewModel;
    private readonly ManageRoomViewModel? _manageRoomViewModel;
    private readonly DispatcherTimer _emojiHoldTimer;
    private TaskCompletionSource<bool>? _confirmCompletion;
    private TaskCompletionSource? _recoveryKeyCompletion;
    private Avalonia.Controls.Button? _emojiHoldButton;
    private Avalonia.Controls.Button? _suppressEmojiClick;
    private int? _swipePointerId;
    private Point _swipeStart;
    private bool _swipeTracking;
    private readonly ContentPage _conversationPage;
    private readonly TabbedPage _tabs;
    private readonly ContentPage _chatsPage;
    private readonly ContentPage _mePage;
    private object? _heldChat;
    private ContentPage? _settingsPage;
    private bool _closingSettings;
    private ContentPage? _privateRoomPage;
    private ContentPage? _manageRoomPage;
    private ContentPage? _searchPage;
    private ContentPage? _adminPage;

    private const double EdgeSwipeWidth = 36;
    private const double SwipeThreshold = 60;

    public ShellView(
        ShellViewModel viewModel,
        DialogService dialogs,
        ScreenShareViewerViewModel screenShareViewer,
        SettingsViewModel settingsViewModel,
        AdminViewModel adminViewModel,
        SearchViewModel searchViewModel,
        PrivateRoomViewModel privateRoomViewModel,
        ManageRoomViewModel manageRoomViewModel)
    {
        InitializeComponent();

        // A choice is made with one tap; the menu need not stay open.
        // Closed after the tap has run its command.
        DisappearingChoicesList.AddHandler(
            Avalonia.Controls.Button.ClickEvent,
            (_, _) => Dispatcher.UIThread.Post(() => DisappearingButton.Flyout?.Hide(), DispatcherPriority.Background));
        _viewModel = viewModel;
        _dialogs = dialogs;
        _screenShareViewer = screenShareViewer;
        _settingsViewModel = settingsViewModel;
        _settingsViewModel.PickDownloadFolderAsync = PickDownloadFolderAsync;
        _settingsViewModel.UriLauncher = uri => TopLevel.GetTopLevel(this)?.Launcher.LaunchUriAsync(uri) ?? Task.FromResult(false);
        _adminViewModel = adminViewModel;
        _searchViewModel = searchViewModel;
        _privateRoomViewModel = privateRoomViewModel;
        _manageRoomViewModel = manageRoomViewModel;
        _searchViewModel.CloseRequested += OnSearchCloseRequested;
        _searchViewModel.ResultActivated += OnSearchResultActivated;
        _privateRoomViewModel.CloseRequested += OnPrivateRoomCloseRequested;
        _manageRoomViewModel.CloseRequested += OnManageRoomCloseRequested;
        _settingsViewModel.CloseRequested += OnSettingsCloseRequested;
        _adminViewModel.CloseRequested += OnAdminCloseRequested;
        viewModel.LoadMobileSettings();
        DataContext = viewModel;
        _emojiHoldTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(440) };
        _emojiHoldTimer.Tick += OnEmojiHoldElapsed;
        _viewModel.IsMemberPanelOpen = false;
        (_tabs, _chatsPage, _mePage, _conversationPage) = BuildPages();
        viewModel.AttachChatList();

        // The app opens on the list: what arrives in the last conversation
        // counts as unread until it is opened.
        viewModel.SetConversationOnScreen(false);
        AttachedToVisualTree += OnAttached;
        SizeChanged += (_, _) => UpdateDrawerWidths();
        AddHandler(PointerPressedEvent, OnRootPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnRootPointerMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnRootPointerReleased, RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// Hooks into the view model, the dialog service and the back button.
    /// They are released on detach and taken again on every attach: Android
    /// recreates the activity (fold/unfold, split screen, a keyboard being
    /// connected) and re-attaches this same view. Hooked only in the
    /// constructor, Back no longer closed overlays, confirmations failed
    /// closed (delete, kick, ban did nothing) and previews stopped opening.
    /// </summary>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _viewModel.ScrollToLatestRequested -= ScrollToLatest;
        _viewModel.ScrollToLatestRequested += ScrollToLatest;
        _viewModel.FollowLatestRequested -= FollowLatest;
        _viewModel.FollowLatestRequested += FollowLatest;
        _viewModel.ComposerFocusRequested -= FocusComposer;
        _viewModel.ComposerFocusRequested += FocusComposer;
        _viewModel.NotificationActivated -= OnNotificationActivated;
        _viewModel.NotificationActivated += OnNotificationActivated;
        if (_dialogs is not null)
        {
            _dialogs.ConfirmHandler = ShowConfirmAsync;
            _dialogs.ShowSettingsHandler = OpenSettings;
            _dialogs.ShowScreenShareHandler = ShowScreenShare;
            _dialogs.ShowImagePreviewHandler = ShowImagePreview;
            _dialogs.ShowRecoveryKeyHandler = ShowRecoveryKeyAsync;
        }

        if (_screenShareViewer is not null)
        {
            _screenShareViewer.CloseRequested -= OnScreenShareViewerCloseRequested;
            _screenShareViewer.CloseRequested += OnScreenShareViewerCloseRequested;
        }

        MobileBackNavigation.Handler = HandleBackPressed;
    }

    public ShellView() : this(null!, null!, null!, null!, null!, null!, null!, null!)
    {
    }

    private void ShowImagePreview(string fileName, byte[] content)
    {
        var viewer = new MobileImageViewer();
        viewer.CloseRequested += () =>
        {
            ImageViewerHost.IsVisible = false;
            ImageViewerHost.Child = null;
        };
        ImageViewerHost.Child = viewer;
        ImageViewerHost.IsVisible = true;
        viewer.Load(fileName, content);
    }

    /// <summary>A whisper from the member list: its conversation opens over the list.</summary>
    private void OnMemberWhisperClicked(object? sender, RoutedEventArgs e)
    {
        _viewModel.IsMemberPanelOpen = false;
        Dispatcher.UIThread.Post(ShowConversation, DispatcherPriority.Background);
    }

    /// <summary>
    /// Closes the topmost mobile layer first. Returning false lets the host
    /// apply its platform fallback (Android: double back to minimize).
    /// </summary>
    private bool HandleBackPressed()
    {
        if (ConfirmOverlay.IsVisible)
        {
            FinishConfirm(false);
            return true;
        }

        if (RecoveryKeyHost.IsVisible)
        {
            // Back is "Later": the key is not confirmed as kept.
            FinishRecoveryKey();
            return true;
        }

        if (ImageViewerHost.IsVisible)
        {
            (ImageViewerHost.Child as MobileImageViewer)?.CloseViewer();
            return true;
        }

        if (ScreenShareHost.IsVisible)
        {
            OnCloseScreenShareViewer();
            return true;
        }

        if (MessageSheet.IsVisible)
        {
            CloseMessageSheet();
            return true;
        }

        if (_viewModel.CloseTopmostLayer())
        {
            return true;
        }

        // A page back (settings, search, a room's page, the conversation),
        // then to the first tab.
        if (Navigation.StackDepth > 1)
        {
            _ = Navigation.PopAsync();
            return true;
        }

        if (_tabs.SelectedIndex > 0)
        {
            _tabs.SelectedIndex = 0;
            return true;
        }

        return false;
    }

    /// <summary>A notification (or the tab "Mitteilungen") opened a conversation.</summary>
    private void OnNotificationActivated() =>
        Dispatcher.UIThread.Post(ShowConversation);

    private void FocusComposer()
    {
        Dispatcher.UIThread.Post(() =>
        {
            ComposerBox.Focus();
            ComposerBox.CaretIndex = ComposerBox.Text?.Length ?? 0;
        }, DispatcherPriority.Background);
    }

    private void OnPrivateRoomClicked(object? sender, RoutedEventArgs e)
    {
        if (_privateRoomViewModel is null)
        {
            return;
        }

        _privateRoomPage = ShowPage(new MobilePrivateRoomView { DataContext = _privateRoomViewModel });
    }

    private void OnJoinWithCodeClicked(object? sender, RoutedEventArgs e)
    {
        if (_privateRoomViewModel is null)
        {
            return;
        }

        var view = new MobilePrivateRoomView { DataContext = _privateRoomViewModel };
        _privateRoomPage = ShowPage(view);
        view.FocusJoinCode();
    }

    private void OnManageRoomClicked(object? sender, RoutedEventArgs e)
    {
        if (_manageRoomViewModel is null || _viewModel.SelectedRoom is not { } room)
        {
            return;
        }

        _manageRoomViewModel.Initialize(room);
        _manageRoomPage = ShowPage(new MobileManageRoomView { DataContext = _manageRoomViewModel });
    }

    private void OnPrivateRoomCloseRequested(Guid? roomId)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ClosePage(_privateRoomPage);
            if (roomId is { } id)
            {
                _ = OpenRoomAndShowAsync(id);
            }
        });
    }

    private void OnManageRoomCloseRequested(bool _)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ClosePage(_manageRoomPage);
        });
    }

    private void OnSearchClicked(object? sender, RoutedEventArgs e)
    {
        if (_searchViewModel is null)
        {
            return;
        }

        _searchViewModel.Initialize(_viewModel.SelectedRoom, _viewModel.SelectedWhisper);
        _searchPage = ShowPage(new MobileSearchView { DataContext = _searchViewModel });
    }

    private void OnSearchCloseRequested() => Dispatcher.UIThread.Post(() => ClosePage(_searchPage));

    private void OnSearchResultActivated(SearchResultViewModel result) =>
        _ = OpenSearchResultAndShowAsync(result);

    private async Task OpenSearchResultAndShowAsync(SearchResultViewModel result)
    {
        await _viewModel.OpenSearchResultFromMobileAsync(result);
        ShowConversation();
    }

    private async Task OpenRoomAndShowAsync(Guid roomId)
    {
        await _viewModel.OpenRoomFromMobileAsync(roomId);
        if (_viewModel.SelectedRoom?.Id == roomId)
        {
            ShowConversation();
        }
    }

    private Task<bool> SaveTextFileAsync(string title, string suggestedName, string content) =>
        TopLevel.GetTopLevel(this) is { } topLevel
            ? TextFiles.SaveAsync(topLevel.StorageProvider, title, suggestedName, content)
            : Task.FromResult(false);

    /// <summary>The recovery key over everything else (the settings included), until it is closed.</summary>
    private Task ShowRecoveryKeyAsync(RecoveryKeyViewModel viewModel)
    {
        FinishRecoveryKey();
        viewModel.SaveTextFileAsync = SaveTextFileAsync;
        viewModel.CloseRequested += () =>
        {
            if (ReferenceEquals(RecoveryKeyHost.Child?.DataContext, viewModel))
            {
                FinishRecoveryKey();
            }
        };
        RecoveryKeyHost.Child = new MobileRecoveryKeyView { DataContext = viewModel };
        RecoveryKeyHost.IsVisible = true;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _recoveryKeyCompletion = completion;
        return completion.Task;
    }

    private void FinishRecoveryKey()
    {
        RecoveryKeyHost.IsVisible = false;
        RecoveryKeyHost.Child = null;
        var completion = _recoveryKeyCompletion;
        _recoveryKeyCompletion = null;
        completion?.TrySetResult();
    }

    private async Task<DownloadFolderChoice?> PickDownloadFolderAsync()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            return null;
        }

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Inferno.Client.Localization.AppLocalization.Translate("Download-Ordner auswählen"),
            AllowMultiple = false
        });
        var folder = folders.FirstOrDefault();
        if (folder is null)
        {
            return null;
        }

        var localPath = folder.TryGetLocalPath();
        var location = localPath ?? folder.Path.ToString();
        MobilePlatform.KeepFolderAccess(location);
        return new DownloadFolderChoice(location, localPath ?? folder.Name);
    }

    private void OnSettingsClicked(object? sender, RoutedEventArgs e) => OpenSettings(SettingsSection.General);

    /// <summary>Opens the settings page at a part of it: a notice leads to what it is about.</summary>
    private void OpenSettings(SettingsSection section)
    {
        if (_settingsViewModel is null)
        {
            return;
        }

        if (_settingsPage is { Content: MobileSettingsView shown } && Navigation.NavigationStack.Contains(_settingsPage))
        {
            shown.ShowSection(section);
            return;
        }

        var view = new MobileSettingsView { DataContext = _settingsViewModel };
        _settingsPage = new ContentPage { Content = view };
        NavigationPage.SetHasNavigationBar(_settingsPage, false);
        _ = PushWhenReadyAsync(_settingsPage);
        _ = InitializeSettingsAsync(view, section);
    }

    /// <summary>The page is filled first; only then is there something to scroll to.</summary>
    private async Task InitializeSettingsAsync(MobileSettingsView view, SettingsSection section)
    {
        await _settingsViewModel!.InitializeAsync();
        view.ShowSection(section);
    }

    private void OnAdminClicked(object? sender, RoutedEventArgs e)
    {
        if (_adminViewModel is null)
        {
            return;
        }

        _adminPage = ShowPage(new MobileAdminView { DataContext = _adminViewModel });
        _ = _adminViewModel.InitializeAsync();
    }

    /// <summary>A push during a transition is dropped: wait for it to end.</summary>
    private async Task PushWhenReadyAsync(Page page)
    {
        for (var wait = 0; Navigation.IsNavigating && wait < 100; wait++)
        {
            await Task.Delay(20);
        }

        await Navigation.PushAsync(page);
    }

    /// <summary>
    /// The settings were left (arrow, Back key, swipe): what was changed is
    /// saved, as phones do. A refused change is said in a toast.
    /// </summary>
    private void OnSettingsLeft()
    {
        if (_closingSettings)
        {
            _closingSettings = false;
            return;
        }

        _ = SaveSettingsOnLeaveAsync();
    }

    private async Task SaveSettingsOnLeaveAsync()
    {
        if (_settingsViewModel is null)
        {
            return;
        }

        await _settingsViewModel.SaveCommand.ExecuteAsync(null);
        if (_settingsViewModel.HasError)
        {
            _viewModel.ShowMobileToast(_settingsViewModel.ErrorMessage ?? string.Empty, error: true);
            FinishSettings(saved: false);
        }
    }

    /// <summary>The settings closed themselves (saved, or a step that ends them).</summary>
    private void OnSettingsCloseRequested(bool saved)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            if (_settingsPage is { } page && Navigation.NavigationStack.Contains(page))
            {
                var stack = Navigation.NavigationStack;
                var below = stack[Math.Max(0, IndexOf(stack, page) - 1)];
                _closingSettings = true;
                await Navigation.PopToPageAsync(below);
            }

            FinishSettings(saved);
        });
    }

    private static int IndexOf(IReadOnlyList<Page> stack, Page page)
    {
        for (var index = 0; index < stack.Count; index++)
        {
            if (ReferenceEquals(stack[index], page))
            {
                return index;
            }
        }

        return -1;
    }

    private void FinishSettings(bool saved)
    {
        if (_settingsPage is { Content: MobileSettingsView view })
        {
            view.Release();
        }

        _settingsPage = null;

        // Stops the microphone test and the level timer.
        _ = _settingsViewModel?.CleanupAsync();
        if (saved)
        {
            _viewModel.ApplySavedSettings();
            _viewModel.LoadMobileSettings();
        }
    }

    private void OnAdminCloseRequested() => Dispatcher.UIThread.Post(() => ClosePage(_adminPage));

    /// <summary>A page of its own (search, a room's page, administration) over what is shown.</summary>
    private ContentPage ShowPage(Control content)
    {
        var page = new ContentPage { Content = content };
        NavigationPage.SetHasNavigationBar(page, false);
        _ = PushWhenReadyAsync(page);
        return page;
    }

    /// <summary>Takes a page off the stack: with the transition when it is on top.</summary>
    private void ClosePage(ContentPage? page)
    {
        if (page is null || !Navigation.NavigationStack.Contains(page))
        {
            return;
        }

        if (ReferenceEquals(Navigation.NavigationStack.LastOrDefault(), page))
        {
            _ = Navigation.PopAsync();
            return;
        }

        Navigation.RemovePage(page);
        OnPageGone(page);
    }

    /// <summary>What a page leaves behind when it goes (by Back, the arrow, a swipe or its own close).</summary>
    private void OnPageGone(Page page)
    {
        if (ReferenceEquals(page, _manageRoomPage))
        {
            _manageRoomPage = null;
            _viewModel.RefreshRoomMembers();
        }
        else if (ReferenceEquals(page, _privateRoomPage))
        {
            _privateRoomPage = null;
        }
        else if (ReferenceEquals(page, _searchPage))
        {
            _searchPage = null;
        }
        else if (ReferenceEquals(page, _adminPage))
        {
            _adminPage = null;
        }
    }

    private void OnEmojiToggleClicked(object? sender, RoutedEventArgs e)
    {
        // Keep the composer focused so tapping the opener does not dismiss the
        // mobile keyboard.
        Dispatcher.UIThread.Post(() => ComposerBox.Focus(), DispatcherPriority.Input);
    }

    private void OnRootPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        var source = e.Source as Visual;
        if (_viewModel.IsEmojiPickerOpen &&
            !IsInside(source, EmojiPickerPanel) &&
            !IsInside(source, EmojiToggleButton))
        {
            _viewModel.CloseEmojiPicker();
        }

        if (_viewModel.IsMemberPanelOpen &&
            !IsInside(source, MembersDrawer) &&
            !IsInside(source, MembersToggleButton))
        {
            _viewModel.IsMemberPanelOpen = false;
        }

        BeginEdgeSwipe(e);
    }

    /// <summary>
    /// A swipe from the left edge closes a page laid over everything (iOS
    /// has no Back key). The conversation itself goes back with the
    /// NavigationPage's own gesture.
    /// </summary>
    private void BeginEdgeSwipe(PointerPressedEventArgs e)
    {
        if (!HasBlockingLayer() || !MobilePlatform.EdgeSwipeClosesOverlays ||
            Bounds.Width <= EdgeSwipeWidth * 2 || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var point = e.GetPosition(this);
        if (point.X > EdgeSwipeWidth)
        {
            return;
        }

        _swipeTracking = true;
        _swipePointerId = e.Pointer.Id;
        _swipeStart = point;
    }

    private void OnRootPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_swipeTracking || _swipePointerId != e.Pointer.Id)
        {
            return;
        }

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            ResetSwipe();
            return;
        }

        var point = e.GetPosition(this);
        var dx = point.X - _swipeStart.X;
        var dy = point.Y - _swipeStart.Y;
        if (dx < SwipeThreshold || dx < Math.Abs(dy) * 1.4)
        {
            return;
        }

        HandleBackPressed();
        ResetSwipe();
        e.Handled = true;
    }

    private void OnRootPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_swipeTracking && _swipePointerId == e.Pointer.Id)
        {
            ResetSwipe();
        }
    }

    private void ResetSwipe()
    {
        _swipeTracking = false;
        _swipePointerId = null;
    }

    private bool HasBlockingLayer() =>
        ConfirmOverlay.IsVisible ||
        RecoveryKeyHost.IsVisible ||
        ImageViewerHost.IsVisible ||
        ScreenShareHost.IsVisible;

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

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e) => UpdateDrawerWidths();

    private void UpdateDrawerWidths() =>
        MembersDrawer.Width = Math.Clamp(Bounds.Width - 20, 220, 340);

    private void ScrollToLatest() =>
        Dispatcher.UIThread.Post(() => ChatScroll.ScrollToEnd(), DispatcherPriority.Background);

    /// <summary>
    /// Follows a new message only if the list was at its end (the position
    /// is still the one from before the message was laid out).
    /// </summary>
    private void FollowLatest()
    {
        if (ChatScroll.Offset.Y + ChatScroll.Viewport.Height >= ChatScroll.Extent.Height - 96)
        {
            // Nobody is reading further up: the oldest messages may go.
            _viewModel.TrimShownHistory();
            ScrollToLatest();
        }
    }

    private void ShowScreenShare(Guid channelId, Guid ownerId, string ownerName)
    {
        if (_screenShareViewer is null)
        {
            return;
        }

        ClientLog.Information("{Platform} screen share viewer opening for {ChannelId}.", MobilePlatform.Name, channelId);
        _screenShareViewer.Start(channelId, ownerId, ownerName);
        var viewer = new ScreenShareViewerView(_screenShareViewer);
        viewer.CloseRequested += OnCloseScreenShareViewer;
        ScreenShareHost.Child = viewer;
        ScreenShareHost.IsVisible = true;
    }

    private void OnScreenShareViewerCloseRequested() =>
        Dispatcher.UIThread.Post(OnCloseScreenShareViewer);

    private void OnCloseScreenShareViewer()
    {
        ScreenShareHost.IsVisible = false;
        ScreenShareHost.Child = null;
        if (_screenShareViewer is not null)
        {
            _ = _screenShareViewer.StopAsync();
        }
    }

    private Task<bool> ShowConfirmAsync(
        string title,
        string message,
        string confirmText,
        string cancelText,
        bool danger)
    {
        ConfirmTitle.Text = title;
        ConfirmMessage.Text = message;
        ConfirmAccept.Content = confirmText;
        ConfirmCancel.Content = cancelText;
        ConfirmOverlay.IsVisible = true;
        _confirmCompletion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        return _confirmCompletion.Task;
    }

    private void OnConfirmAccept(object? sender, RoutedEventArgs e) =>
        FinishConfirm(true);

    private void OnConfirmCancel(object? sender, RoutedEventArgs e) =>
        FinishConfirm(false);

    private void FinishConfirm(bool result)
    {
        ConfirmOverlay.IsVisible = false;
        var completion = _confirmCompletion;
        _confirmCompletion = null;
        completion?.TrySetResult(result);
    }

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            return;
        }

        if (_viewModel.SendMessageCommand.CanExecute(null))
        {
            _viewModel.SendMessageCommand.Execute(null);
        }

        e.Handled = true;
    }

    private async void OnAttachClicked(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
        {
            return;
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Inferno.Client.Localization.AppLocalization.Translate("Datei anhängen"),
            AllowMultiple = true
        });
        RemoveUploadCopies(olderThan: TimeSpan.FromHours(1));
        var paths = new List<string>();
        var copies = new List<string>();
        try
        {
            foreach (var file in files)
            {
                var localPath = file.TryGetLocalPath();
                if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
                {
                    // Android's Storage Access Framework exposes content:// URIs and
                    // iOS document pickers security-scoped or remote items.
                    // Materialise them under the app cache before the existing
                    // upload path (FileInfo, hash, E2EE) can handle them.
                    var uploadDirectory = Path.Combine(UploadCopyRoot, Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(uploadDirectory);
                    copies.Add(uploadDirectory);
                    localPath = Path.Combine(uploadDirectory, Path.GetFileName(file.Name));
                    await using var source = await file.OpenReadAsync();
                    await using var target = File.Create(localPath);
                    await source.CopyToAsync(target);
                }

                paths.Add(localPath);
            }

            if (paths.Count > 0)
            {
                await _viewModel.AttachDroppedFilesAsync(paths);
            }
        }
        finally
        {
            // The uploads are done (or gave up): the copies, often the
            // plaintext of a file sent end-to-end encrypted, used to stay in
            // the app's cache for good.
            foreach (var copy in copies)
            {
                TryDeleteDirectory(copy);
            }
        }
    }

    private static string UploadCopyRoot => Path.Combine(Path.GetTempPath(), "inferno-uploads");

    /// <summary>Removes copies an earlier run left behind (it ended during an upload).</summary>
    private static void RemoveUploadCopies(TimeSpan olderThan)
    {
        try
        {
            if (!Directory.Exists(UploadCopyRoot))
            {
                return;
            }

            foreach (var directory in Directory.EnumerateDirectories(UploadCopyRoot))
            {
                if (DateTime.UtcNow - Directory.GetCreationTimeUtc(directory) > olderThan)
                {
                    TryDeleteDirectory(directory);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void OnEmojiButtonLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Avalonia.Controls.Button button)
        {
            return;
        }

        button.AddHandler(PointerPressedEvent, OnEmojiPointerPressed, RoutingStrategies.Tunnel);
        button.AddHandler(PointerReleasedEvent, OnEmojiPointerReleased, RoutingStrategies.Tunnel);
    }

    private void OnEmojiPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _suppressEmojiClick = null;
        if (sender is not Avalonia.Controls.Button { DataContext: EmojiItem item } button ||
            !item.HasVariants || !e.GetCurrentPoint(button).Properties.IsLeftButtonPressed)
        {
            return;
        }

        StopEmojiHold();
        _emojiHoldButton = button;
        _emojiHoldTimer.Start();
    }

    private void OnEmojiHoldElapsed(object? sender, EventArgs e)
    {
        if (_emojiHoldButton is not { DataContext: EmojiItem item } button)
        {
            StopEmojiHold();
            return;
        }

        _emojiHoldTimer.Stop();
        _suppressEmojiClick = button;
        _viewModel.EmojiVariants = item.Variants;
        _viewModel.IsEmojiVariantPickerOpen = true;
    }

    private void OnEmojiPointerReleased(object? sender, PointerReleasedEventArgs e) =>
        StopEmojiHold();

    private void StopEmojiHold()
    {
        _emojiHoldTimer.Stop();
        _emojiHoldButton = null;
    }

    private void OnEmojiPicked(object? sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, _suppressEmojiClick))
        {
            _suppressEmojiClick = null;
            return;
        }

        if (sender is not Avalonia.Controls.Button { DataContext: EmojiItem item })
        {
            return;
        }

        InsertEmoji(item.Emoji);
        _viewModel.EmojiVariants = [];
        _viewModel.IsEmojiVariantPickerOpen = false;
    }

    private void OnEmojiVariantPicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Avalonia.Controls.Button { DataContext: string emoji })
        {
            return;
        }

        InsertEmoji(emoji);
        _suppressEmojiClick = null;
        _viewModel.EmojiVariants = [];
        _viewModel.IsEmojiVariantPickerOpen = false;
    }

    private void InsertEmoji(string emoji)
    {
        var text = ComposerBox.Text ?? string.Empty;
        var index = Math.Clamp(ComposerBox.CaretIndex, 0, text.Length);
        ComposerBox.Text = text.Insert(index, emoji);
        ComposerBox.CaretIndex = index + emoji.Length;
        ComposerBox.Focus();
    }

    /// <summary>
    /// The pages: tabs (Chats, Mitteilungen, Ich) as the root of the
    /// navigation, the conversation pushed over them. Their contents are
    /// declared in the XAML (PageParts) and moved in here.
    /// </summary>
    private (TabbedPage Tabs, ContentPage Chats, ContentPage Me, ContentPage Conversation) BuildPages()
    {
        PageParts.Children.Remove(ChatsPart);
        PageParts.Children.Remove(MePart);
        PageParts.Children.Remove(ConversationPart);

        var chats = TabPage(ChatsPart, "Chats", "IconMessageSquare");
        var notifications = TabPage(new MobileNotificationsView(), "Mitteilungen", "IconBell");
        var me = TabPage(MePart, "Ich", "IconUser");
        var tabs = new TabbedPage
        {
            TabPlacement = TabPlacement.Bottom,
            Pages = new List<Page> { chats, notifications, me },
        };
        NavigationPage.SetHasNavigationBar(tabs, false);
        tabs.SelectionChanged += (_, _) =>
        {
            if (ReferenceEquals(tabs.SelectedPage, me))
            {
                _viewModel.PrepareMobileProfile();
            }
        };

        var conversation = new ContentPage { Content = ConversationPart };
        NavigationPage.SetHasNavigationBar(conversation, false);
        Navigation.Content = tabs;
        Navigation.Pushed += (_, _) => _viewModel.SetConversationOnScreen(IsConversationOnTop);
        Navigation.Popped += OnPagePopped;
        return (tabs, chats, me, conversation);
    }

    private static ContentPage TabPage(Control content, string header, string icon) => new()
    {
        Header = AppLocalization.Translate(header),
        Icon = new PathIcon { Data = (Geometry)Avalonia.Application.Current!.FindResource(icon)! },
        Content = content,
    };

    private bool IsConversationOnTop => ReferenceEquals(Navigation.NavigationStack.LastOrDefault(), _conversationPage);

    /// <summary>The open conversation over the tabs (a room or whisper was opened).</summary>
    private void ShowConversation()
    {
        CloseMessageSheet();
        if (IsConversationOnTop)
        {
            _viewModel.SetConversationOnScreen(true);
            return;
        }

        // Pages above it (the settings) give way; otherwise it is pushed.
        _ = Navigation.NavigationStack.Contains(_conversationPage)
            ? Navigation.PopToPageAsync(_conversationPage)
            : Navigation.PushAsync(_conversationPage);
    }

    /// <summary>Back to the tabs: the arrow, Android's Back key (the swipe goes by itself).</summary>
    private void LeaveConversation()
    {
        if (IsConversationOnTop)
        {
            _ = Navigation.PopAsync();
        }
    }

    private void OnPagePopped(object? sender, NavigationEventArgs e)
    {
        if (ReferenceEquals(e.Page, _conversationPage))
        {
            CloseMessageSheet();
            _viewModel.IsMemberPanelOpen = false;
            _viewModel.CloseEmojiPicker();
        }
        else if (ReferenceEquals(e.Page, _settingsPage))
        {
            OnSettingsLeft();
        }
        else
        {
            OnPageGone(e.Page);
        }

        _viewModel.SetConversationOnScreen(IsConversationOnTop);
    }

    private void OnBackClicked(object? sender, RoutedEventArgs e) => LeaveConversation();

    /// <summary>A row of the chat list: its conversation opens over the list.</summary>
    private void OnChatPicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: { } item })
        {
            return;
        }

        // The finger was held: that opened the row's menu, not the chat.
        if (ReferenceEquals(_heldChat, item))
        {
            _heldChat = null;
            return;
        }

        _viewModel.OpenChat(item);
        ShowConversation();
    }

    /// <summary>A long press on a row: its menu (read, favorite, mute) as on a right click.</summary>
    private void OnChatHolding(object? sender, HoldingRoutedEventArgs e)
    {
        if (sender is not Control { DataContext: { } item, ContextFlyout: { } flyout } control)
        {
            return;
        }

        if (e.HoldingState == HoldingState.Canceled)
        {
            _heldChat = null;
            return;
        }

        if (e.HoldingState != HoldingState.Started)
        {
            return;
        }

        _heldChat = item;
        void Closed(object? s, EventArgs args)
        {
            flyout.Closed -= Closed;
            Dispatcher.UIThread.Post(() => _heldChat = null, DispatcherPriority.Background);
        }

        flyout.Closed += Closed;
        flyout.ShowAt(control);
        e.Handled = true;
    }

    /// <summary>"Jemandem flüstern": the people of the server, each with a whisper button.</summary>
    private void OnStartWhisperClicked(object? sender, RoutedEventArgs e) =>
        _viewModel.IsMemberPanelOpen = true;

    private void OnSecurityClicked(object? sender, RoutedEventArgs e) =>
        _viewModel.OpenSecuritySettingsCommand.Execute(null);

    /// <summary>The voice bar on the list: to the room of the call.</summary>
    private void OnVoiceBarClicked(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.OpenVoiceRoom())
        {
            ShowConversation();
        }
    }

    private static readonly string[] QuickReactionEmoji = ["👍", "🔥", "😂", "❤️", "🎉", "😮", "😢", "👀"];

    private void OnMessageContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Control { DataContext: MessageViewModel message })
        {
            OpenMessageSheet(message);
            e.Handled = true;
        }
    }

    private void OnMessageHolding(object? sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState == HoldingState.Started && sender is Control { DataContext: MessageViewModel message })
        {
            OpenMessageSheet(message);
            e.Handled = true;
        }
    }

    /// <summary>What can be done with a message: react, reply, quote, copy, edit, delete.</summary>
    private void OpenMessageSheet(MessageViewModel message)
    {
        if (!message.ShowActions && !message.CanReact)
        {
            return;
        }

        _viewModel.CloseEmojiPicker();
        QuickReactions.ItemsSource = QuickReactionEmoji;
        MessageSheetPanel.DataContext = message;
        MessageSheet.IsVisible = true;
    }

    private void CloseMessageSheet()
    {
        MessageSheet.IsVisible = false;
        MessageSheetPanel.DataContext = null;
    }

    private void OnMessageSheetScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        CloseMessageSheet();
        e.Handled = true;
    }

    private void OnQuickReactionClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Avalonia.Controls.Button { Content: string emoji } &&
            MessageSheetPanel.DataContext is MessageViewModel { AddReactionCommand: { } react } &&
            react.CanExecute(emoji))
        {
            react.Execute(emoji);
        }

        CloseMessageSheet();
    }

    /// <summary>After the button's command has run: closing at once would unbind it first.</summary>
    private void OnSheetActionClicked(object? sender, RoutedEventArgs e) =>
        Dispatcher.UIThread.Post(CloseMessageSheet, DispatcherPriority.Background);

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _viewModel.ScrollToLatestRequested -= ScrollToLatest;
        _viewModel.FollowLatestRequested -= FollowLatest;
        _viewModel.ComposerFocusRequested -= FocusComposer;
        _viewModel.NotificationActivated -= OnNotificationActivated;
        if (_dialogs is not null)
        {
            _dialogs.ConfirmHandler = null;
            _dialogs.ShowSettingsHandler = null;
            _dialogs.ShowScreenShareHandler = null;
            _dialogs.ShowImagePreviewHandler = null;
            _dialogs.ShowRecoveryKeyHandler = null;
        }

        if (_screenShareViewer is not null)
        {
            _screenShareViewer.CloseRequested -= OnScreenShareViewerCloseRequested;
            _ = _screenShareViewer.StopAsync();
        }
        MobileBackNavigation.Handler = null;
        StopEmojiHold();
        base.OnDetachedFromVisualTree(e);
    }
}
