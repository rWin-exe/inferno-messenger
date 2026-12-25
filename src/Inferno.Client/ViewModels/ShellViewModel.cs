using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Shared;
using Inferno.Shared.Crypto;
using Inferno.Shared.Contracts;

namespace Inferno.Client.ViewModels;

public partial class ShellViewModel : ViewModelBase, IDisposable
{
    private readonly AppSession _session;
    private readonly InfernoApiClient _api;
    private readonly RealtimeClient _realtime;
    private readonly SettingsStore _settingsStore;
    private readonly SessionStore _sessionStore;
    private readonly DialogService _dialogs;
    private readonly ClipboardService _clipboard;
    private readonly DesktopNotificationService _notifications;
    private readonly AttachmentDownloadService _downloads;
    private readonly E2eeService _e2ee;
    private readonly VoiceService _voice;
    private readonly GlobalPushToTalkService _globalPtt;
    private readonly ScreenCaptureService _screenCapture;
    private readonly InviteLinkRouter _inviteLinks;
    private readonly ImageThumbnailService _thumbnails;

    /// <summary>Owner and start of the share the room header shows.</summary>
    private (Guid OwnerId, DateTimeOffset StartedAt)? _shownScreenShare;
    private bool _globalHookUser;
    private readonly Dictionary<Guid, RoomItemViewModel> _roomMap = [];
    private readonly Dictionary<Guid, MemberViewModel> _memberMap = [];
    private readonly Dictionary<Guid, (Guid ChannelId, string DisplayName, DateTimeOffset ExpiresAt)> _typingUsers = [];
    private readonly Dictionary<Guid, double> _userVolumes = [];
    private readonly DispatcherTimer _timer;
    private DateTimeOffset _nextPingAt;
    private double? _voiceRttMs;
    private CancellationTokenSource? _historyCts;
    private CancellationTokenSource? _screenShareCts;
    private Guid? _screenShareChannelId;
    private MessageViewModel? _editingMessage;
    private MessageViewModel? _replyTarget;
    private readonly ReadStatePusher _readStatePusher;
    private readonly EncryptedQuoteTracker _encryptedQuotes = new();

    // Deletes that arrived before the message itself was shown (it was still
    // being decrypted); the message is dropped when it arrives.
    private readonly RecentIdSet _deletedWhileArriving = new(256);
    private readonly PendingEdits _editsWhileArriving = new(256);
    private readonly PendingSealedReactions _sealedReactionsWhileArriving = new(256);
    private readonly PendingReactions _reactionsWhileArriving = new(256);

    // Set while OpenRoom changes SelectedRoom; it already did what a room
    // change needs (see OnSelectedRoomChanged).
    private bool _openingRoom;

    // Set while the app itself changes the composer text (SetComposerText).
    private bool _composerSetByApp;
    private readonly ConversationOutbox _outbox = new();

    /// <summary>
    /// Changes whenever the message list is replaced or another conversation
    /// is shown. A page that finishes loading under a different value
    /// belongs to a list that is no longer on screen.
    /// </summary>
    private int _historyGeneration;
    private bool _initialized;
    private bool _detached;
    private bool _sessionExpiredHandled;
    private DateTimeOffset _lastTypingSent;
    private DateTimeOffset _toastHideAt;

    [ObservableProperty]
    public partial ObservableCollection<RoomItemViewModel> Rooms { get; set; } = [];

    [ObservableProperty]
    public partial ObservableCollection<MessageViewModel> Messages { get; set; } = [];

    public ObservableCollection<NotificationItemViewModel> Notifications { get; } = [];

    [ObservableProperty]
    public partial ObservableCollection<MemberViewModel> VoiceMembers { get; set; } = [];

    [ObservableProperty]
    public partial ObservableCollection<MemberViewModel> OnlineMembers { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPrivateRoomSelected))]
    [NotifyPropertyChangedFor(nameof(ShowsHistoryFromJoin))]
    [NotifyPropertyChangedFor(nameof(HistoryFromJoinText))]
    public partial RoomItemViewModel? SelectedRoom { get; set; }

    /// <summary>A private room is the selected room (false while none is).</summary>
    public bool IsPrivateRoomSelected => SelectedRoom?.IsPrivate == true;

    /// <summary>
    /// The top of the history of a private room this account joined later: the server sends
    /// nothing from before the join (it would stay encrypted for this account), and this says so.
    /// </summary>
    public bool ShowsHistoryFromJoin =>
        SelectedRoom is { JoinedAfterCreation: true } && !HasMoreMessages && !IsLoadingMessages;

    public string HistoryFromJoinText => SelectedRoom?.MemberSince is { } since
        ? AppLocalization.Format(
            "Verlauf ab deinem Beitritt am {0}. Ältere Nachrichten bleiben verschlüsselt.",
            since.ToLocalTime().ToString("d", System.Globalization.CultureInfo.CurrentCulture))
        : string.Empty;

    [ObservableProperty]
    public partial string MessageInput { get; set; } = string.Empty;
    public IReadOnlyList<EmojiCategory> EmojiCategories => EmojiCatalog.All;

    [ObservableProperty]
    public partial bool IsEmojiPickerOpen { get; set; }

    [ObservableProperty]
    public partial EmojiCategory? SelectedEmojiCategory { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<string> EmojiVariants { get; set; } = [];

    [ObservableProperty]
    public partial bool IsEmojiVariantPickerOpen { get; set; }

    [ObservableProperty]
    public partial bool IsSending { get; set; }

    [ObservableProperty]
    public partial ObservableCollection<AttachmentViewModel> PendingAttachments { get; set; } = [];

    [ObservableProperty]
    public partial bool IsUploadingAttachment { get; set; }

    partial void OnUploadLabelChanged(string value) => OnPropertyChanged(nameof(UploadStatusText));

    [ObservableProperty]
    public partial double UploadProgress { get; set; }

    [ObservableProperty]
    public partial string UploadLabel { get; set; } = string.Empty;

    public string UploadStatusText => AppLocalization.Format(
        "Datei wird hochgeladen · {0}", UploadLabel);

    [ObservableProperty]
    public partial bool IsScreenSharing { get; set; }

    [ObservableProperty]
    public partial bool IsScreenShareActive { get; set; }

    [ObservableProperty]
    public partial bool IsScreenShareOwnedByMe { get; set; }

    [ObservableProperty]
    public partial string ScreenShareOwnerName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ScreenShareButtonText { get; set; } = AppLocalization.Translate("Bildschirm teilen");

    public bool CanViewScreenShare => IsScreenShareActive && !IsScreenShareOwnedByMe;
    public bool CanStopScreenShare => IsScreenSharing;
    public string ScreenShareStatusText => IsScreenShareActive
        ? IsScreenShareOwnedByMe
            ? ScreenSharePauseNote ?? AppLocalization.Translate("Du teilst deinen Bildschirm")
            : AppLocalization.Format("{0} teilt den Bildschirm", ScreenShareOwnerName)
        : AppLocalization.Translate("Bildschirm teilen");

    /// <summary>
    /// Why the own share shows its last picture for now (a shared window is
    /// hidden, for example); null while it is captured.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScreenShareStatusText))]
    public partial string? ScreenSharePauseNote { get; set; }

    [ObservableProperty]
    public partial bool IsMemberPanelOpen { get; set; } = true;

    [ObservableProperty]
    public partial bool IsConnected { get; set; }

    /// <summary>The connection is re-establishing itself; a manual retry would do nothing.</summary>
    [ObservableProperty]
    public partial bool IsReconnecting { get; set; }

    public bool CanRetryConnection => !IsConnected && !IsReconnecting;

    [ObservableProperty]
    public partial string? ConnectionBanner { get; set; }

    [ObservableProperty]
    public partial string WindowTitle { get; set; } = "Inferno";

    [ObservableProperty]
    public partial string ServerName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ServerSubtitle { get; set; } = string.Empty;

    /// <summary>
    /// Built from the limits the connected server published, so the tooltip
    /// stays correct when an operator changes the attachment size cap.
    /// </summary>
    public string AttachButtonToolTip => AppLocalization.Format(
        "Dateien anhängen (max. {0} pro Datei)",
        $"{_session.Limits.MaxAttachmentBytes / (1024d * 1024d):0.#} MB");

    public int MessageMaxLength => _session.Limits.MessageMaxLength;

    [ObservableProperty]
    public partial string UserDisplayName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string UserName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string UserStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string UserAccent { get; set; } = "#F2A65A";

    [ObservableProperty]
    public partial bool IsAdmin { get; set; }

    /// <summary>
    /// Set at sign-in and when the role changes: an administrator sees the
    /// server's state from now on, anybody else forgets it.
    /// </summary>
    partial void OnIsAdminChanged(bool value)
    {
        if (value)
        {
            ServerHealth.Watch();
        }
        else
        {
            ServerHealth.Clear();
        }
    }

    [ObservableProperty]
    public partial string TypingText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsHistoryFromJoin))]
    public partial bool IsLoadingMessages { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsHistoryFromJoin))]
    public partial bool HasMoreMessages { get; set; }

    [ObservableProperty]
    public partial bool IsEditing { get; set; }

    [ObservableProperty]
    public partial string EditingPreview { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsReplying { get; set; }

    [ObservableProperty]
    public partial string ReplyAuthor { get; set; } = string.Empty;

    public string ReplyHeader => string.IsNullOrWhiteSpace(ReplyAuthor)
        ? string.Empty
        : AppLocalization.Format("Antwort an {0}", ReplyAuthor);

    partial void OnReplyAuthorChanged(string value) => OnPropertyChanged(nameof(ReplyHeader));

    [ObservableProperty]
    public partial string ReplyPreview { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? ToastMessage { get; set; }

    [ObservableProperty]
    public partial bool ToastVisible { get; set; }

    [ObservableProperty]
    public partial bool IsToastError { get; set; }

    [ObservableProperty]
    public partial string RoomTitle { get; set; } = AppLocalization.Translate("Kein Raum");

    [ObservableProperty]
    public partial string RoomTopic { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int OnlineCount { get; set; }

    [ObservableProperty]
    public partial string OnlineCountLabel { get; set; } = "0 online";

    [ObservableProperty]
    public partial string VoiceSectionTitle { get; set; } = AppLocalization.Translate("IM VOICE");

    [ObservableProperty]
    public partial bool HasVoiceMembers { get; set; }

    [ObservableProperty]
    public partial bool HasOnlineMembers { get; set; }

    [ObservableProperty]
    public partial double InputLevel { get; set; }

    [ObservableProperty]
    public partial string InputModeLabel { get; set; } = AppLocalization.Translate("Voice-Aktivierung");

    [ObservableProperty]
    public partial string PttHint { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsInSelectedVoiceRoom { get; set; }

    [ObservableProperty]
    public partial bool IsVoiceConnected { get; set; }

    [ObservableProperty]
    public partial bool IsVoiceConnecting { get; set; }

    [ObservableProperty]
    public partial bool IsMuted { get; set; }

    [ObservableProperty]
    public partial bool IsDeafened { get; set; }

    [ObservableProperty]
    public partial bool IsPttHeld { get; set; }

    [ObservableProperty]
    public partial string VoiceButtonText { get; set; } = AppLocalization.Translate("Voice beitreten");

    [ObservableProperty]
    public partial string ActiveVoiceRoomName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string VoiceDuration { get; set; } = "00:00";

    [ObservableProperty]
    public partial string VoiceStatusText { get; set; } = AppLocalization.Translate("Bereit");

    [ObservableProperty]
    public partial bool IsChatEmpty { get; set; }

    [ObservableProperty]
    public partial string VoiceMetricsText { get; set; } = AppLocalization.Translate("Netzwerk wird gemessen …");

    [ObservableProperty]
    public partial string VoiceRttText { get; set; } = "—";

    [ObservableProperty]
    public partial string VoiceLossText { get; set; } = "0,0 %";

    [ObservableProperty]
    public partial string VoiceJitterText { get; set; } = "0 ms";

    [ObservableProperty]
    public partial string VoicePacketsText { get; set; } = "0 / 0";

    private Guid? _activeVoiceChannelId;
    private DateTimeOffset? _voiceConnectedAt;

    public ShellViewModel(
        AppSession session,
        InfernoApiClient api,
        RealtimeClient realtime,
        VoiceService voice,
        AudioDeviceService audioDevices,
        GlobalPushToTalkService globalPtt,
        SettingsStore settingsStore,
        SessionStore sessionStore,
        DialogService dialogs,
        ClipboardService clipboard,
        DesktopNotificationService notifications,
        AttachmentDownloadService downloads,
        E2eeService e2ee,
        ScreenCaptureService screenCapture,
        InviteLinkRouter inviteLinks,
        ServerHealthViewModel serverHealth,
        ImageThumbnailService thumbnails)
    {
        _session = session;
        _thumbnails = thumbnails;
        ServerHealth = serverHealth;
        _inviteLinks = inviteLinks;
        _api = api;
        _realtime = realtime;
        _settingsStore = settingsStore;
        _notifications = notifications;
        _notifications.ActionActivated += OnNotificationActionActivated;
        _downloads = downloads;
        _e2ee = e2ee;
        _e2ee.DeviceKeyChangesPending += OnDeviceKeyChangesPending;
        _e2ee.ContactVerificationChanged += OnContactVerificationChanged;
        _e2ee.IdentitiesAcceptedFromVault += OnIdentitiesAcceptedFromVault;
        _e2ee.RecoveryKeyNeedsKeeping += OnRecoveryKeyNeedsKeeping;
        foreach (var (userId, volume) in settingsStore.Current.UserVolumes)
        {
            if (Guid.TryParse(userId, out var id))
            {
                _userVolumes[id] = volume;
            }
        }
        _sessionStore = sessionStore;
        _dialogs = dialogs;
        _clipboard = clipboard;
        _voice = voice;
        _globalPtt = globalPtt;
        _screenCapture = screenCapture;
        AudioDevices = audioDevices;

        Notifications.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasNotifications));
            OnPropertyChanged(nameof(NotificationCount));
        };

        PendingAttachments.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasPendingAttachment));
            NotifySendState();
        };

        // The history the views show follows the messages from here on.
        _timeline.Messages = Messages;

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, OnTimerTick);
        _readStatePusher = new ReadStatePusher(
            () => IsConnected,
            SendReadStateAsync,
            sendMany: SendReadStatesAsync,
            isRateLimited: exception => exception is ApiException { Code: "rate_limited" });

        _realtime.MessageReceived += OnMessageReceived;
        _realtime.MessageEdited += OnMessageEdited;
        _realtime.MessageDeleted += OnMessageDeleted;
        _realtime.PresenceSnapshotReceived += OnPresenceSnapshot;
        _realtime.PresenceChanged += OnPresenceChanged;
        _realtime.PresenceRemoved += OnPresenceRemoved;
        _realtime.TypingReceived += OnTypingReceived;
        _realtime.ChannelCreated += OnChannelCreated;
        _realtime.ChannelUpdated += OnChannelUpdated;
        _realtime.ChannelDeleted += OnChannelDeleted;
        _realtime.ChannelAccessChanged += OnChannelAccessChanged;
        _realtime.ScreenShareStarted += OnScreenShareStarted;
        _realtime.ScreenShareStopped += OnScreenShareStopped;
        _realtime.StateChanged += OnRealtimeStateChanged;
        _realtime.ConnectionError += OnRealtimeConnectionError;
        _realtime.WhisperStarted += OnWhisperStarted;
        _realtime.WhisperReceived += OnWhisperReceived;
        _realtime.WhisperDeleted += OnWhisperDeleted;
        _realtime.WhisperEdited += OnWhisperEdited;
        _realtime.WhisperTypingReceived += OnWhisperTyping;
        _realtime.ReactionUpdated += OnReactionUpdated;
        _realtime.EncryptedReactionUpdated += OnEncryptedReactionUpdated;
        _realtime.DisappearingTimerChanged += OnDisappearingTimerChanged;
        _realtime.ReadStateChanged += OnReadStateChanged;
        _realtime.ModerationNoticeReceived += OnModerationNotice;
        _realtime.SecurityNoticeReceived += OnSecurityNotice;
        _realtime.SecurityNoticeHandled += OnSecurityNoticeHandled;
        _realtime.VaultRecordChanged += OnVaultRecordChanged;
        _realtime.ForceLogout += OnForceLogout;
        _realtime.Reconnected += OnRealtimeReconnected;
        _session.Expired += OnSessionExpired;
        _voice.StateChanged += OnVoiceStateChanged;
        _voice.ConnectionLost += OnVoiceConnectionLost;
        _voice.AudioDeviceChanged += OnAudioDeviceChanged;
        _e2ee.AccountIdentityChanged += OnAccountIdentityChanged;
        _e2ee.DevicePairingChanged += OnDevicePairingChanged;
        _e2ee.KeyStoreProblemChanged += OnAccountIdentityChanged;
        _e2ee.RoomMembersNotAdmitted += OnRoomMembersNotAdmitted;
        _e2ee.RoomMembersWithoutDevice += OnRoomMembersWithoutDevice;
        _e2ee.SelfNotAdmittedInRoom += OnSelfNotAdmittedInRoom;
        _realtime.VoiceSessionReplaced += OnVoiceSessionReplaced;
        _globalPtt.PushToTalkChanged += OnGlobalPushToTalkChanged;
        _screenCapture.Ended += OnScreenCaptureEnded;
        _screenCapture.Paused += OnScreenCapturePaused;

        SelectedEmojiCategory = EmojiCategories.FirstOrDefault();
    }

    partial void OnSelectedEmojiCategoryChanged(EmojiCategory? value)
    {
        EmojiVariants = [];
        IsEmojiVariantPickerOpen = false;
    }

    public VoiceService Voice => _voice;
    public AudioDeviceService AudioDevices { get; }

    /// <summary>
    /// What goes wrong on the server; loaded while the user is an
    /// administrator, so that a failing job shows next to the crown.
    /// </summary>
    public ServerHealthViewModel ServerHealth { get; }

    public event Action? SignedOut;
    public event Action? ScrollToLatestRequested;

    /// <summary>
    /// A message arrived in the conversation on screen. The view follows it
    /// only if the list was at its end: someone reading older messages is not
    /// pulled away from them by every new one.
    /// </summary>
    public event Action? FollowLatestRequested;
    public event Action<MessageViewModel>? ScrollToMessageRequested;
    public event Action? ComposerFocusRequested;

    public bool CanSendMessage =>
        !IsSending &&
        IsConnected &&
        (SelectedRoom is not null || IsWhisperActive) &&
        (!string.IsNullOrWhiteSpace(MessageInput) || HasPendingAttachment);

    public bool HasPendingAttachment => PendingAttachments.Count > 0;
    public bool HasNotifications => Notifications.Count > 0;
    public int NotificationCount => Notifications.Count;

    public bool HasConnectionBanner => !string.IsNullOrWhiteSpace(ConnectionBanner);
    public bool HasTimestampedMessages => Messages.Count > 0;
    public string SendButtonText => AppLocalization.Translate(IsEditing ? "Speichern" : "Senden");
    public string VoiceSubtitle => AppLocalization.Translate(
        IsVoiceReconnecting
            ? "Voice wird wiederhergestellt …"
            : IsInSelectedVoiceRoom ? "Du bist im Voice" : "Schnell beitreten");

    public async Task InitializeAsync()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;

        var user = _session.User;
        if (user is not null)
        {
            UserDisplayName = user.DisplayName;
            UserName = user.Username;
            UserStatus = string.IsNullOrWhiteSpace(user.Status) ? "Online" : user.Status;
            UserAccent = user.Accent;
            IsAdmin = InfernoRoles.IsAdmin(user.Role);
            CanModerate = InfernoRoles.CanModerate(user.Role);
        }

        ServerName = _session.ServerInfo?.Name ?? "Inferno";
        OnPropertyChanged(nameof(AttachButtonToolTip));
        OnPropertyChanged(nameof(MessageMaxLength));
        UpdateMemberLabels();
        UpdateInputModeLabels();

        // Drives toasts, typing indicators, voice statistics and ping. It used
        // to start only after every load below had succeeded, so one failed
        // request at sign-in froze all of them for the whole session.
        _timer.Start();

        // The window is up: invitation links come here from now on, also one
        // the app was started with while the stored session signed in.
        _inviteLinks.Attach(this);

        try
        {
            if (_settingsStore.TakeUnreadableCopy() is { } unreadableSettings)
            {
                ShowToast(LoginViewModel.UnreadableSettingsMessage(unreadableSettings), error: true);
            }

            await _e2ee.InitializeAsync();
            if (_e2ee.KeyStoreProblem == KeyStoreProblem.None &&
                !_e2ee.LastRegistrationSucceeded &&
                !string.IsNullOrWhiteSpace(_e2ee.LastError))
            {
                ShowToast(AppLocalization.Format("Dieses Gerät konnte nicht für die Verschlüsselung angemeldet werden: {0}", _e2ee.LastError), error: true);
            }

            UpdateAccountIdentityBanner();
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "E2EE could not be initialized at sign-in.");
            ShowToast(ErrorMessages.For(exception), error: true);
        }

        try
        {
            // Connect before loading: the server only delivers to connected
            // clients, and only reconnects trigger a resync. Messages posted
            // while the lists loaded used to be missing until the user
            // switched rooms. Events for rooms not loaded yet are covered by
            // the unread counts and history the loads below fetch.
            await _realtime.ConnectAsync();
        }
        catch (Exception exception)
        {
            IsConnected = false;
            ConnectionBanner = ErrorMessages.For(exception);
            ShowToast(ErrorMessages.For(exception), error: true);
        }

        // What happened to the account while this device was away; live
        // ones arrive from now on.
        await LoadSecurityNoticesAsync();

        try
        {
            await LoadRoomsAsync();
            if (Rooms.Count > 0)
            {
                OpenRoom(Rooms[0]);
            }

            await Task.WhenAll(LoadWhispersAsync(), LoadContactsAsync());
        }
        catch (Exception exception)
        {
            ConnectionBanner = ErrorMessages.For(exception);
            ShowToast(ErrorMessages.For(exception), error: true);
        }

        await PromptForNewPasswordAsync();
    }

    /// <summary>
    /// After an administrator reset the user signed in with a temporary
    /// password that the administrator knows; ask for a new one right away.
    /// </summary>
    private async Task PromptForNewPasswordAsync()
    {
        if (_session.User?.MustChangePassword != true)
        {
            return;
        }

        var openSettings = await _dialogs.ConfirmAsync(
            AppLocalization.Translate("Neues Passwort festlegen"),
            AppLocalization.Translate("Du hast dich mit einem temporären Passwort angemeldet. Lege jetzt unter Einstellungen → Sicherheit ein eigenes Passwort fest."),
            AppLocalization.Translate("Einstellungen öffnen"));
        if (openSettings)
        {
            await OpenSettingsCoreAsync(SettingsSection.Password);
        }
    }

    public void Dispose()
    {
        if (_detached)
        {
            return;
        }

        _detached = true;
        _inviteLinks.Detach(this);
        ServerHealth.Clear();
        _timer.Stop();
        CancelVoiceReconnectState();
        _voiceSessionDesired = false;
        _voiceDesiredChannelId = null;
        SaveDraftSnapshot();

        var settings = _settingsStore.Current;
        settings.UserVolumes = _userVolumes.ToDictionary(
            pair => pair.Key.ToString(),
            pair => pair.Value);
        _settingsStore.Save(settings);

        _notifications.ActionActivated -= OnNotificationActionActivated;
        _e2ee.DeviceKeyChangesPending -= OnDeviceKeyChangesPending;
        _e2ee.ContactVerificationChanged -= OnContactVerificationChanged;
        _e2ee.IdentitiesAcceptedFromVault -= OnIdentitiesAcceptedFromVault;
        _e2ee.RecoveryKeyNeedsKeeping -= OnRecoveryKeyNeedsKeeping;
        _realtime.MessageReceived -= OnMessageReceived;
        _realtime.MessageEdited -= OnMessageEdited;
        _realtime.MessageDeleted -= OnMessageDeleted;
        _realtime.PresenceSnapshotReceived -= OnPresenceSnapshot;
        _realtime.PresenceChanged -= OnPresenceChanged;
        _realtime.PresenceRemoved -= OnPresenceRemoved;
        _realtime.TypingReceived -= OnTypingReceived;
        _realtime.ChannelCreated -= OnChannelCreated;
        _realtime.ChannelUpdated -= OnChannelUpdated;
        _realtime.ChannelDeleted -= OnChannelDeleted;
        _realtime.ChannelAccessChanged -= OnChannelAccessChanged;
        _realtime.ScreenShareStarted -= OnScreenShareStarted;
        _realtime.ScreenShareStopped -= OnScreenShareStopped;
        _realtime.StateChanged -= OnRealtimeStateChanged;
        _realtime.ConnectionError -= OnRealtimeConnectionError;
        _realtime.WhisperStarted -= OnWhisperStarted;
        _realtime.WhisperReceived -= OnWhisperReceived;
        _realtime.WhisperDeleted -= OnWhisperDeleted;
        _realtime.WhisperEdited -= OnWhisperEdited;
        _realtime.WhisperTypingReceived -= OnWhisperTyping;
        _realtime.ReactionUpdated -= OnReactionUpdated;
        _realtime.EncryptedReactionUpdated -= OnEncryptedReactionUpdated;
        _realtime.DisappearingTimerChanged -= OnDisappearingTimerChanged;
        _realtime.ReadStateChanged -= OnReadStateChanged;
        _realtime.ModerationNoticeReceived -= OnModerationNotice;
        _realtime.SecurityNoticeReceived -= OnSecurityNotice;
        _realtime.SecurityNoticeHandled -= OnSecurityNoticeHandled;
        _realtime.VaultRecordChanged -= OnVaultRecordChanged;
        _realtime.ForceLogout -= OnForceLogout;
        _realtime.Reconnected -= OnRealtimeReconnected;
        _session.Expired -= OnSessionExpired;
        _voice.StateChanged -= OnVoiceStateChanged;
        _voice.ConnectionLost -= OnVoiceConnectionLost;
        _voice.AudioDeviceChanged -= OnAudioDeviceChanged;
        _e2ee.AccountIdentityChanged -= OnAccountIdentityChanged;
        _e2ee.DevicePairingChanged -= OnDevicePairingChanged;
        _e2ee.KeyStoreProblemChanged -= OnAccountIdentityChanged;
        _e2ee.RoomMembersNotAdmitted -= OnRoomMembersNotAdmitted;
        _e2ee.RoomMembersWithoutDevice -= OnRoomMembersWithoutDevice;
        _e2ee.SelfNotAdmittedInRoom -= OnSelfNotAdmittedInRoom;
        _realtime.VoiceSessionReplaced -= OnVoiceSessionReplaced;
        _globalPtt.PushToTalkChanged -= OnGlobalPushToTalkChanged;
        _globalPtt.Stop();
        _screenCapture.Ended -= OnScreenCaptureEnded;
        _screenCapture.Paused -= OnScreenCapturePaused;
        if (IsScreenSharing)
        {
            _ = StopScreenShareAsync(stopServer: true, showToast: false);
        }

        // VoiceService is an app-wide singleton that the next shell (after a
        // sign-out and sign-in in the same process) reuses. Disposing it here
        // made every later voice join fail with ObjectDisposedException.
        _ = StopVoiceForShutdownAsync();
        _ = _realtime.DisconnectAsync();
    }

    private async Task StopVoiceForShutdownAsync()
    {
        try
        {
            await Voice.StopMicTestAsync();
            await Voice.StopAsync();
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not stop voice while closing the shell.");
        }
    }

    [RelayCommand]
    private void ToggleEmojiPicker()
    {
        IsEmojiPickerOpen = !IsEmojiPickerOpen;
        if (!IsEmojiPickerOpen)
        {
            CloseEmojiPicker();
        }
    }

    public void CloseEmojiPicker()
    {
        IsEmojiPickerOpen = false;
        EmojiVariants = [];
        IsEmojiVariantPickerOpen = false;
    }

    [RelayCommand(CanExecute = nameof(CanSendMessage))]
    private async Task SendMessageAsync()
    {
        if (!IsConnected || (SelectedRoom is null && !IsWhisperActive))
        {
            return;
        }

        if (IsEditing)
        {
            await SaveEditAsync();
            return;
        }

        var text = MessageInput.Trim();
        var attachments = PendingAttachments.ToArray();
        if (text.Length == 0 && attachments.Length == 0)
        {
            return;
        }

        if (text.Length > _session.Limits.MessageMaxLength)
        {
            ShowToast(
                AppLocalization.Format(
                    "Die Nachricht darf höchstens {0} Zeichen enthalten.",
                    _session.Limits.MessageMaxLength),
                error: true);
            return;
        }

        if (IsWhisperActive)
        {
            await SendWhisperAsync(text);
            return;
        }

        var room = SelectedRoom!;
        var replyTo = _replyTarget;
        var fileInfos = attachments
            .Select(attachment => _e2ee.GetAttachment(attachment.Id)?.Info)
            .Where(info => info is not null)
            .Cast<E2eeFileInfo>()
            .ToArray();
        // Private rooms are always end-to-end encrypted; public rooms never
        // are (everyone on the server is a member, and the server names
        // them: a lock there would promise more than it keeps).
        var encryptMessage = room.IsPrivate;
        if (BlocksPlaintextQuote($"room:{room.Id:D}", text, encryptMessage))
        {
            return;
        }

        if (!encryptMessage && fileInfos.Length > 0)
        {
            ShowToast("Mindestens ein Anhang wurde für eine verschlüsselte Unterhaltung hochgeladen. Entferne ihn und hänge ihn erneut an.", error: true);
            return;
        }

        var nonce = ClientNonce.Create();
        string? encryptedContent = null;
        if (encryptMessage)
        {
            if (fileInfos.Length != attachments.Length)
            {
                ShowToast("Mindestens ein Anhang wurde unverschlüsselt hochgeladen. Entferne ihn und hänge ihn erneut an.", error: true);
                return;
            }

            try
            {
                encryptedContent = await _e2ee.EncryptRoomMessageAsync(
                    room.Id,
                    text,
                    nonce,
                    fileInfos.Length == 0 ? null : fileInfos);
            }
            catch (Exception exception)
            {
                ShowToast(ErrorMessages.For(exception), error: true);
                return;
            }
        }

        var pending = CreatePendingRoomMessage(
            room.Id,
            text,
            nonce,
            attachments,
            encryptedContent is not null,
            replyTo);
        ShowOutgoingMessage($"room:{room.Id:D}", pending, attachments);
        IsSending = true;
        NotifySendState();

        try
        {
            await _realtime.SendMessageAsync(
                room.Id,
                encryptedContent is null ? text : string.Empty,
                nonce,
                attachments.Select(attachment => attachment.Id).ToArray(),
                encryptedContent,
                replyTo?.Id);
        }
        catch (Exception exception)
        {
            // Also when another conversation is shown by now: the outbox
            // keeps the message, and it comes back with its Retry action.
            MarkSendFailed(pending, exception);
        }
        finally
        {
            IsSending = false;
            NotifySendState();
        }
    }

    /// <summary>
    /// Shows a message that is being sent. Encrypting awaits the server for
    /// device keys; when the user opened another conversation meanwhile, the
    /// message used to land in that list, and that conversation's composer,
    /// draft, reply and attachments were wiped. Now the message waits in the
    /// outbox of its own conversation (it is shown there on return), and only
    /// that conversation's draft is cleared, because its text was sent.
    /// </summary>
    private void ShowOutgoingMessage(
        string conversationKey,
        MessageViewModel pending,
        IReadOnlyList<AttachmentViewModel> attachments)
    {
        _outbox.Add(conversationKey, pending);
        _encryptedQuotes.Forget(conversationKey);
        foreach (var attachment in attachments)
        {
            PendingAttachments.Remove(attachment);
        }

        if (!string.Equals(CurrentDraftKey, conversationKey, StringComparison.Ordinal))
        {
            _settingsStore.Current.Drafts.Remove(SettingsKey(conversationKey));
            return;
        }

        Messages.Add(pending);
        UpdateDayDividers();
        IsChatEmpty = false;
        SetComposerText(string.Empty);
        CancelReply();
        CloseEmojiPicker();
        ScrollToLatestRequested?.Invoke();
        if (HasNewerMessages)
        {
            // Sent from an older part of the conversation: show it where it
            // goes, after the newest messages (the outbox keeps it).
            _ = JumpToLatestAsync();
        }
    }

    private MessageViewModel CreatePendingRoomMessage(
        Guid channelId,
        string text,
        string nonce,
        IReadOnlyList<AttachmentViewModel> attachments,
        bool encrypted,
        MessageViewModel? replyTo)
    {
        var user = _session.User;
        var dto = new MessageDto(
            Guid.NewGuid(),
            channelId,
            user?.Id ?? Guid.Empty,
            user?.DisplayName ?? AppLocalization.Translate("Ich"),
            user?.Accent ?? "#F2A65A",
            user?.Role ?? InfernoRoles.Member,
            text,
            DateTimeOffset.UtcNow,
            null,
            nonce,
            attachments.Count == 0 ? null : attachments.Select(attachment => attachment.ToDto()).ToArray(),
            ReplyToMessageId: replyTo?.Id);
        var viewModel = new MessageViewModel(
            dto,
            user?.Id ?? Guid.Empty,
            CanModerate,
            nonce,
            DownloadAttachmentAsync,
            encrypted,
            PreviewAttachmentAsync)
        {
            IsPending = true,
            RetryCommand = null
        };
        AttachMessageCommands(viewModel);
        viewModel.SetReplyPreview(replyTo);
        viewModel.RetryCommand = new AsyncRelayCommand(() => RetryRoomMessageAsync(viewModel));
        viewModel.DiscardCommand = new RelayCommand(() => DiscardFailedMessage($"room:{channelId:D}", viewModel));
        return viewModel;
    }

    /// <summary>
    /// Drops a message that could not be sent, together with its uploads.
    /// Before, a failed message could only be retried; it stayed in the list
    /// (and in the outbox across conversation switches) until it went out.
    /// </summary>
    private void DiscardFailedMessage(string conversation, MessageViewModel message)
    {
        if (!message.IsFailed)
        {
            return;
        }

        _outbox.Remove(conversation, message);
        if (Messages.Remove(message))
        {
            UpdateDayDividers();
            IsChatEmpty = Messages.Count == 0;
        }

        // Unsent uploads only; one the server did store with the message
        // after all (a lost answer) is no longer pending and stays.
        foreach (var attachment in message.Attachments)
        {
            DiscardOnServer(attachment.Id);
        }
    }

    private async Task RetryRoomMessageAsync(MessageViewModel message)
    {
        if (message.IsPending)
        {
            return;
        }

        message.IsFailed = false;
        message.IsPending = true;
        // The envelope is bound to the nonce the server will store.
        var nonce = message.ClientNonce ?? ClientNonce.Create();
        try
        {
            string? encryptedContent = null;
            var fileInfos = message.Attachments
                .Select(attachment => _e2ee.GetAttachment(attachment.Id)?.Info)
                .Where(info => info is not null)
                .Cast<E2eeFileInfo>()
                .ToArray();
            if (message.IsEncrypted)
            {
                encryptedContent = await _e2ee.EncryptRoomMessageAsync(
                    message.ChannelId,
                    message.Content,
                    nonce,
                    fileInfos.Length == 0 ? null : fileInfos);
            }

            await _realtime.SendMessageAsync(
                message.ChannelId,
                encryptedContent is null ? message.Content : string.Empty,
                nonce,
                message.Attachments.Select(attachment => attachment.Id).ToArray(),
                encryptedContent,
                message.ReplyToMessageId);
        }
        catch (Exception exception)
        {
            MarkSendFailed(message, exception);
        }
    }

    /// <summary>
    /// The failed state adds Retry and Discard to the message. When it is the
    /// newest one and the list was at its end, the list follows, so the
    /// actions are not cut off at the bottom edge.
    /// </summary>
    private void MarkSendFailed(MessageViewModel message, Exception exception)
    {
        message.IsPending = false;
        message.IsFailed = true;
        if (Messages.Count > 0 && ReferenceEquals(Messages[^1], message))
        {
            FollowLatestRequested?.Invoke();
        }

        ShowToast(ErrorMessages.For(exception), error: true);
    }

    [RelayCommand]
    private async Task ToggleScreenShareAsync()
    {
        if (SelectedRoom is null || IsWhisperActive)
        {
            return;
        }

        if (IsScreenSharing)
        {
            await StopScreenShareAsync(stopServer: true, showToast: true);
            return;
        }

        var room = SelectedRoom;
        // The images are sealed with the key of the call: sharing is part
        // of the voice of this room.
        if (!IsVoiceConnected || _activeVoiceChannelId != room.Id)
        {
            ShowToast(ErrorMessages.ScreenShareNeedsVoiceText, error: true);
            return;
        }

        try
        {
            var options = await _dialogs.ShowScreenShareSetupAsync();
            if (options is null)
            {
                return;
            }

            var info = await _api.StartScreenShareAsync(room.Id);
            _screenShareChannelId = room.Id;
            ApplyScreenShare(info);
            _screenShareCts = new CancellationTokenSource();
            await _screenCapture.StartAsync(
                options,
                async (frame, token) =>
                {
                    // Without the key of the call (being handed out, a
                    // new member joining) this image is skipped: nothing
                    // goes out unencrypted.
                    if (_voice.SealScreenFrame(frame) is { } sealedFrame)
                    {
                        await _api.UploadScreenShareFrameAsync(room.Id, sealedFrame, token);
                    }
                },
                _screenShareCts.Token);
            IsScreenSharing = true;
            ScreenShareButtonText = AppLocalization.Translate("Freigabe beenden");
            OnPropertyChanged(nameof(ScreenShareStatusText));
            ShowToast("Bildschirmfreigabe gestartet.");
        }
        catch (Exception exception)
        {
            _screenShareCts?.Cancel();
            _screenShareCts?.Dispose();
            _screenShareCts = null;
            _screenShareChannelId = null;
            try
            {
                await _api.StopScreenShareAsync(room.Id);
            }
            catch
            {
            }
            await _screenCapture.StopAsync();
            ApplyScreenShare(null);
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    [RelayCommand]
    private void ViewScreenShare()
    {
        if (_screenShareChannelId is not { } channelId || !IsScreenShareActive ||
            _shownScreenShare is not { } shown)
        {
            return;
        }

        if (!IsVoiceConnected || _activeVoiceChannelId != channelId)
        {
            ShowToast(ErrorMessages.ScreenShareNeedsVoiceText, error: true);
            return;
        }

        try
        {
            _dialogs.ShowScreenShare(channelId, shown.OwnerId, ScreenShareOwnerName);
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    private async Task StopScreenShareAsync(
        bool stopServer,
        bool showToast,
        bool stopCapture = true)
    {
        var channelId = _screenShareChannelId;
        IsScreenSharing = false;
        ScreenSharePauseNote = null;
        _screenShareCts?.Cancel();
        _screenShareCts?.Dispose();
        _screenShareCts = null;
        _screenShareChannelId = null;
        if (stopCapture)
        {
            await _screenCapture.StopAsync();
        }

        if (stopServer && channelId is { } id)
        {
            try
            {
                await _api.StopScreenShareAsync(id);
            }
            catch (Exception)
            {
            }
        }

        ApplyScreenShare(null);
        if (showToast)
        {
            ShowToast("Bildschirmfreigabe beendet.");
        }
    }

    private void ApplyScreenShare(ScreenShareInfoDto? info)
    {
        _shownScreenShare = info is null ? null : (info.OwnerId, info.StartedAt);
        IsScreenShareActive = info is not null;
        IsScreenShareOwnedByMe = info?.OwnerId == _session.User?.Id;
        ScreenShareOwnerName = info?.OwnerName ?? string.Empty;
        ScreenShareButtonText = AppLocalization.Translate(
            IsScreenSharing ? "Freigabe beenden" : "Bildschirm teilen");
        OnPropertyChanged(nameof(CanViewScreenShare));
        OnPropertyChanged(nameof(CanStopScreenShare));
        OnPropertyChanged(nameof(ScreenShareStatusText));
    }

    private void OnScreenCapturePaused(string? reason) =>
        Dispatcher.UIThread.Post(() => ScreenSharePauseNote = IsScreenSharing ? reason : null);

    private async void OnScreenCaptureEnded(string reason)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (!IsScreenSharing)
            {
                return;
            }
            // Stop the capture too: after an upload error FFmpeg is still
            // running, and the next share attempt failed with "already running".
            await StopScreenShareAsync(stopServer: true, showToast: false);
            ShowToast(reason, error: true);
        });
    }

    private void OnScreenShareStarted(ScreenShareInfoDto info)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (SelectedRoom?.Id != info.ChannelId || IsWhisperActive)
            {
                return;
            }

            _screenShareChannelId = info.ChannelId;
            ApplyScreenShare(info);
        });
    }

    private void OnScreenShareStopped(ScreenShareInfoDto info)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (SelectedRoom?.Id != info.ChannelId)
            {
                return;
            }

            // The server announces a share that ended for lack of frames a
            // moment later; by then the room may show a newer one.
            if (_shownScreenShare is { } shown && shown != (info.OwnerId, info.StartedAt))
            {
                return;
            }

            if (IsScreenSharing)
            {
                _ = StopScreenShareAsync(stopServer: false, showToast: false);
            }
            else
            {
                ApplyScreenShare(null);
            }
        });
    }

    private async Task RefreshScreenShareAsync(Guid? channelId)
    {
        if (channelId is null || IsWhisperActive)
        {
            return;
        }

        try
        {
            var info = await _api.GetScreenShareInfoAsync(channelId.Value);
            if (SelectedRoom?.Id != channelId.Value)
            {
                return;
            }

            if (info is null && IsScreenSharing)
            {
                _screenShareChannelId = channelId;
            }
            else
            {
                _screenShareChannelId = info?.ChannelId;
            }

            ApplyScreenShare(info);
        }
        catch (Exception)
        {
        }
    }

    [RelayCommand]
    private async Task AttachFileAsync()
    {
        if (IsEditing || IsUploadingAttachment || IsSending)
        {
            return;
        }

        try
        {
            var paths = await _dialogs.PickFilesAsync();
            if (paths.Count > 0)
            {
                await AttachDroppedFilesAsync(paths);
            }
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    public Task AttachDroppedFileAsync(string path) => AttachDroppedFilesAsync([path]);

    public async Task AttachDroppedFilesAsync(IEnumerable<string> paths)
    {
        if (IsEditing || IsUploadingAttachment || IsSending)
        {
            return;
        }

        // The files belong to the conversation they were dropped into.
        var conversation = CurrentDraftKey;
        foreach (var path in paths)
        {
            if (!string.Equals(conversation, CurrentDraftKey, StringComparison.Ordinal))
            {
                return;
            }

            var maxAttachments = _session.Limits.MaxAttachmentsPerMessage;
            if (PendingAttachments.Count >= maxAttachments)
            {
                ShowToast(AppLocalization.Format("Es sind höchstens {0} Anhänge pro Nachricht möglich.", maxAttachments), error: true);
                return;
            }

            try
            {
                await AttachPathCoreAsync(path);
            }
            catch (Exception exception)
            {
                ShowToast(ErrorMessages.For(exception), error: true);
            }
        }
    }

    private async Task AttachPathCoreAsync(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            ShowToast("Die Datei ist nicht mehr verfügbar.", error: true);
            return;
        }

        // An encrypted file is uploaded a little larger (a tag per block),
        // and the server's limit counts what is uploaded.
        var encrypts = (IsWhisperActive && SelectedWhisper is not null) || (!IsWhisperActive && SelectedRoom is { IsPrivate: true });
        var uploadLength = encrypts ? E2eeFileCrypto.EncryptedLength(info.Length) : info.Length;
        var maxAttachmentBytes = _session.Limits.MaxAttachmentBytes;
        if (uploadLength > maxAttachmentBytes)
        {
            ShowToast(
                AppLocalization.Format(
                    "Dateien dürfen höchstens {0} groß sein.",
                    $"{maxAttachmentBytes / (1024d * 1024d):0.#} MB"),
                error: true);
            return;
        }

        var conversation = CurrentDraftKey;
        IsUploadingAttachment = true;
        UploadProgress = 0;
        UploadLabel = info.Name;
        ShowToast("Datei wird hochgeladen …");
        var progress = new Progress<double>(value => UploadProgress = value);

        string? temporary = null;
        try
        {
            var encryptForWhisper = IsWhisperActive && SelectedWhisper is not null;
            var encryptForRoom = !IsWhisperActive && SelectedRoom is { IsPrivate: true };
            var conversationId = encryptForWhisper
                ? SelectedWhisper!.Id
                : encryptForRoom ? SelectedRoom!.Id : Guid.Empty;
            AttachmentDto dto;
            if (encryptForWhisper || encryptForRoom)
            {
                temporary = Path.Combine(
                    Path.GetTempPath(),
                    $"inferno-e2ee-{Guid.NewGuid():N}.bin");
                var encryptedPath = temporary;
                // Encrypted block by block from file to file, off the UI
                // thread: it takes as long as the file is large (about a
                // second per 100 MB), and nothing is held in memory.
                var encryptedInfo = await Task.Run(() => _e2ee.EncryptAttachmentAsync(path, encryptedPath, conversationId));
                dto = await _api.UploadAttachmentAsync(
                    temporary,
                    E2eeService.NeutralUploadName,
                    "application/octet-stream",
                    progress);
                var fileInfo = _e2ee.WithAttachmentId(encryptedInfo, dto.Id);
                _e2ee.RegisterAttachment(conversationId, fileInfo);
                // Show the real name locally; the server only has the neutral one.
                dto = dto with { FileName = fileInfo.FileName };
            }
            else
            {
                dto = await _api.UploadAttachmentAsync(path, progress: progress);
            }

            // The user opened another conversation while the file was on its
            // way. Adding it now would attach it to the next message there;
            // an encrypted file is bound to the conversation it was meant
            // for and could not even be opened. The upload stays unused and
            // the server removes it.
            if (!string.Equals(conversation, CurrentDraftKey, StringComparison.Ordinal))
            {
                DiscardOnServer(dto.Id);
                ShowToast("Der Anhang wurde verworfen, weil die Unterhaltung gewechselt wurde.", error: true);
                return;
            }

            var viewModel = new AttachmentViewModel(
                dto,
                DownloadAttachmentAsync,
                PreviewAttachmentAsync);
            viewModel.RemoveCommand = new RelayCommand(() => RemovePendingAttachment(viewModel));
            PendingAttachments.Add(viewModel);
            ShowToast("Datei hinzugefügt.");
        }
        finally
        {
            if (temporary is not null)
            {
                try
                {
                    File.Delete(temporary);
                }
                catch
                {
                }
            }

            IsUploadingAttachment = false;
            UploadProgress = 0;
            UploadLabel = string.Empty;
        }
    }

    [RelayCommand]
    private void RemovePendingAttachment(AttachmentViewModel attachment)
    {
        if (PendingAttachments.Remove(attachment))
        {
            DiscardOnServer(attachment.Id);
        }
    }

    /// <summary>
    /// Drops the files waiting in the composer, also on the server: unsent
    /// uploads stay there for a day and count against the member's budget.
    /// </summary>
    private void DiscardPendingAttachments()
    {
        var discarded = PendingAttachments.ToArray();
        PendingAttachments.Clear();
        foreach (var attachment in discarded)
        {
            DiscardOnServer(attachment.Id);
        }
    }

    private void DiscardOnServer(Guid attachmentId) =>
        _ = DiscardOnServerAsync(attachmentId);

    private async Task DiscardOnServerAsync(Guid attachmentId)
    {
        try
        {
            await _api.DiscardAttachmentAsync(attachmentId);
        }
        catch (Exception exception)
        {
            // Best effort: the server removes unsent uploads after a day.
            ClientLog.Debug("Could not discard upload {AttachmentId}: {Message}", attachmentId, exception.Message);
        }
    }

    private async Task DownloadAttachmentAsync(AttachmentDto attachment)
    {
        string? temporary = null;
        string? decrypted = null;
        try
        {
            var registration = _e2ee.GetAttachment(attachment.Id);
            var name = registration?.Info.FileName ?? attachment.FileName;
            temporary = Path.Combine(
                Path.GetTempPath(),
                $"inferno-download-{Guid.NewGuid():N}.bin");
            await _api.DownloadAttachmentAsync(attachment.Id, temporary, attachment.Sha256);

            var saved = temporary;
            if (registration is not null)
            {
                // Block by block into a file of its own, off the UI thread,
                // as when sending.
                var downloaded = temporary;
                decrypted = Path.Combine(Path.GetTempPath(), $"inferno-download-{Guid.NewGuid():N}.plain");
                var target = decrypted;
                if (!await Task.Run(() => E2eeService.DecryptAttachmentAsync(downloaded, target, registration)))
                {
                    decrypted = null;
                    throw new E2eeException("Die verschlüsselte Datei konnte nicht verifiziert werden.");
                }

                saved = decrypted;
            }

            var result = await _downloads.SaveAsync(
                saved,
                name,
                _settingsStore.Current.DownloadDirectory,
                attachment.ContentType);
            ShowToast(AppLocalization.Format("Gespeichert: {0}", result.Location));
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
        finally
        {
            foreach (var leftover in new[] { temporary, decrypted })
            {
                if (leftover is not null)
                {
                    try
                    {
                        File.Delete(leftover);
                    }
                    catch
                    {
                    }
                }
            }
        }
    }

    private async Task PreviewAttachmentAsync(AttachmentDto attachment)
    {
        byte[]? plaintext = null;
        try
        {
            (var fileName, plaintext) = await LoadAttachmentAsync(attachment);
            await _dialogs.ShowImagePreviewAsync(fileName, plaintext);
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
        finally
        {
            if (plaintext is not null)
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    /// <summary>
    /// The content of an attachment and its name, in memory: downloaded to a
    /// temporary file that is deleted again, and decrypted when it is
    /// end-to-end encrypted (the name then comes from the sender). The caller
    /// wipes the bytes once done.
    /// </summary>
    private async Task<(string FileName, byte[] Content)> LoadAttachmentAsync(AttachmentDto attachment)
    {
        var temporary = Path.Combine(Path.GetTempPath(), $"inferno-preview-{Guid.NewGuid():N}.bin");
        try
        {
            await _api.DownloadAttachmentAsync(attachment.Id, temporary, attachment.Sha256);
            var registration = _e2ee.GetAttachment(attachment.Id);
            if (registration is null)
            {
                return (attachment.FileName, await File.ReadAllBytesAsync(temporary));
            }

            var plaintext = await Task.Run(() => E2eeService.DecryptAttachmentToMemoryAsync(temporary, registration))
                            ?? throw new E2eeException("Die verschlüsselte Datei konnte nicht verifiziert werden.");
            return (registration.Info.FileName, plaintext);
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch
            {
            }
        }
    }

    [RelayCommand]
    private void CancelEdit()
    {
        _editingMessage = null;
        IsEditing = false;
        EditingPreview = string.Empty;
        // Back to what the user had typed before editing (the draft is kept
        // while editing); clearing the box deleted that draft.
        SetComposerText(GetDraft(CurrentDraftKey));
        NotifySendState();
    }

    [RelayCommand]
    private async Task LoadOlderAsync()
    {
        if (IsWhisperActive)
        {
            await LoadOlderWhispersAsync();
            return;
        }

        if (SelectedRoom is null || !HasMoreMessages || IsLoadingMessages || OldestStoredMessage() is not { } oldest)
        {
            return;
        }

        var generation = _historyGeneration;
        IsLoadingMessages = true;
        try
        {
            var page = await _api.GetMessagesAsync(
                SelectedRoom.Id,
                oldest.SentAt,
                _session.Limits.MessagePageSize,
                beforeId: oldest.Id);
            var shown = Messages.Select(message => message.Id).ToHashSet();
            var older = new List<MessageViewModel>(page.Messages.Count);
            await _e2ee.PrepareSenderKeysAsync(page.Messages);
            foreach (var dto in page.Messages)
            {
                if (_deletedWhileArriving.Consume(dto.Id) || shown.Contains(dto.Id))
                {
                    continue;
                }

                older.Add(await CreateMessageViewModelAsync(dto));
            }

            // The user may have switched conversations (or the list was
            // reloaded) meanwhile; the page belongs to the old list.
            if (generation != _historyGeneration)
            {
                return;
            }

            HasMoreMessages = page.HasMore;
            for (var index = older.Count - 1; index >= 0; index--)
            {
                Messages.Insert(0, older[index]);
            }

            ResolveReplyPreviews(Messages);
            UpdateDayDividers();
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
        finally
        {
            if (generation == _historyGeneration)
            {
                IsLoadingMessages = false;
            }
        }
    }

    /// <summary>
    /// Most messages the list keeps while it follows new ones at its end.
    /// Every message is a set of controls of its own (the list is not
    /// virtualized), and a room left open for a long, busy evening grew
    /// without bound. Past it, the oldest go down to
    /// <see cref="TrimmedShownMessages"/>; "Ältere Nachrichten laden" brings
    /// them back.
    /// </summary>
    internal const int MaxShownMessages = 400;

    internal const int TrimmedShownMessages = 300;

    /// <summary>
    /// Called by the view when it follows a new message at the end of the
    /// list (nobody is reading further up), before it scrolls there.
    /// </summary>
    public void TrimShownHistory()
    {
        // Not while a page is on its way (it would land next to a gap) or
        // an older part of the conversation is shown.
        if (IsLoadingMessages || HasNewerMessages)
        {
            return;
        }

        var stored = Messages.Count(message => !message.IsPending && !message.IsFailed);
        if (stored <= MaxShownMessages)
        {
            return;
        }

        var remove = stored - TrimmedShownMessages;
        var index = 0;
        while (remove > 0 && index < Messages.Count)
        {
            if (Messages[index].IsPending || Messages[index].IsFailed)
            {
                index++;
                continue;
            }

            Messages.RemoveAt(index);
            remove--;
        }

        HasMoreMessages = true;
        UpdateDayDividers();
    }

    /// <summary>
    /// The oldest message of the list the server has stored, the cursor for
    /// the next older page. Unsent messages carry a local time and id.
    /// </summary>
    private MessageViewModel? OldestStoredMessage() =>
        Messages.FirstOrDefault(message => !message.IsPending && !message.IsFailed);

    [RelayCommand]
    private void ToggleMembers() => IsMemberPanelOpen = !IsMemberPanelOpen;

    [RelayCommand]
    private async Task RetryConnectionAsync()
    {
        if (IsConnected)
        {
            return;
        }

        ConnectionBanner = AppLocalization.Translate("Verbinde …");
        try
        {
            await _realtime.ConnectAsync();
            if (!_realtime.IsConnected)
            {
                // The client was already reconnecting on its own and returned
                // at once. Claiming "connected" here enabled sending while
                // every send failed; its state events tell the outcome.
                IsReconnecting = true;
                ConnectionBanner = AppLocalization.Translate("Verbindung wird wiederhergestellt …");
                return;
            }

            await LoadRoomsAsync();
            IsConnected = true;
            ConnectionBanner = null;
            await _readStatePusher.FlushAsync();

            // A manual reconnect starts a new connection, so the automatic
            // Reconnected resync does not run; catch up here, step by step
            // like it does. Whispers and contacts were left out (whispers
            // started meanwhile were missing until the next restart), and a
            // voice session waiting to reconnect stayed in "reconnecting"
            // for good.
            await TryResyncStepAsync(() => Task.WhenAll(LoadWhispersAsync(), LoadContactsAsync()));
            await TryResyncStepAsync(async () =>
            {
                if (SelectedWhisper is { } whisper)
                {
                    await LoadWhisperAsync(whisper);
                }
                else if (SelectedRoom is { } room)
                {
                    await LoadRoomAsync(room);
                }
            });
            await TryResyncStepAsync(ResumeVoiceAfterReconnectAsync);
        }
        catch (Exception exception)
        {
            ConnectionBanner = ErrorMessages.For(exception);
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    private async Task ResumeVoiceAfterReconnectAsync()
    {
        if (_voiceSuspendTask is { } suspendTask)
        {
            await suspendTask;
        }

        if (_voiceReconnectPending)
        {
            await RunVoiceReconnectLoopAsync();
        }
    }

    [RelayCommand]
    private async Task OpenManageRoomAsync()
    {
        if (SelectedRoom is null || !SelectedRoom.IsPrivate || !SelectedRoom.CanManage)
        {
            return;
        }

        try
        {
            await _dialogs.ShowManageRoomAsync(SelectedRoom);
            var selectedId = SelectedRoom.Id;
            await LoadRoomsAsync();
            if (!_roomMap.ContainsKey(selectedId))
            {
                OpenRoom(Rooms.FirstOrDefault() ?? _roomMap.Values.First());
            }
            else
            {
                RefreshRoomMembers();
            }
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    [RelayCommand]
    private async Task OpenPrivateRoomAsync()
    {
        try
        {
            var roomId = await _dialogs.ShowPrivateRoomAsync();
            await LoadRoomsAsync();

            if (roomId is { } id && _roomMap.TryGetValue(id, out var room))
            {
                OpenRoom(room);
            }
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    [RelayCommand]
    private async Task OpenSearchAsync()
    {
        try
        {
            var result = await _dialogs.ShowSearchAsync(
                IsWhisperActive ? null : SelectedRoom,
                IsWhisperActive ? SelectedWhisper : null);
            if (result is not null)
            {
                await OpenSearchResultAsync(result);
            }
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    [RelayCommand]
    private Task OpenSettingsAsync() => OpenSettingsCoreAsync(SettingsSection.General);

    /// <summary>
    /// Makes saved settings take effect in the running shell: the voice
    /// engine, the push-to-talk hook, the own name and the labels. The
    /// mobile shell calls this too; it used to skip all of it, so switching
    /// to push-to-talk during a call left the user silent without a key
    /// that could be pressed, and a renamed account was renamed back by the
    /// next save of the profile panel.
    /// </summary>
    public void ApplySavedSettings()
    {
        var settings = _settingsStore.Current;
        _voice.ApplyLiveSettings(settings);
        if (_globalPtt.IsRunning)
        {
            _globalPtt.Stop();
            _globalHookUser = false;
        }

        UpdateGlobalPushToTalk();
        var user = _session.User;
        if (user is not null)
        {
            UserDisplayName = user.DisplayName;
            UserStatus = string.IsNullOrWhiteSpace(user.Status) ? "Online" : user.Status;
            UserAccent = user.Accent;
        }

        UpdateInputModeLabels();
        if (SelectedWhisper is not null)
        {
            _ = UpdateWhisperSafetyNumberAsync(SelectedWhisper);
        }
    }

    private async Task OpenSettingsCoreAsync(SettingsSection section)
    {
        try
        {
            var saved = await _dialogs.ShowSettingsAsync(section);
            if (!saved)
            {
                return;
            }

            ApplySavedSettings();
            ShowToast("Einstellungen gespeichert.");
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    [RelayCommand]
    private async Task OpenAdminAsync()
    {
        if (!CanModerate)
        {
            return;
        }

        try
        {
            await _dialogs.ShowAdminAsync();
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    [RelayCommand]
    private async Task LogoutAsync()
    {
        await SignOutAsync(revokeServerSession: true);
    }

    [RelayCommand]
    private void OpenCurrentRoomFromVoice()
    {
        var room = _activeVoiceChannelId is { } channelId
            ? _roomMap.GetValueOrDefault(channelId)
            : null;
        if (room is not null)
        {
            SelectedRoom = room;
        }
    }

    [RelayCommand]
    private void MarkAllRead()
    {
        // Each conversation up to the newest message this client knows of
        // (null: up to now). A push that waits for the connection then does
        // not cover messages that arrived after the click. One batch instead
        // of a push per conversation: past thirty, single pushes ran into the
        // server's read limit.
        var pushes = new List<ReadStatePush>(Rooms.Count + Whispers.Count);
        foreach (var room in Rooms)
        {
            var key = $"room:{room.Id:D}";
            MarkConversationReadLocally(key, room.NewestMessageAt);
            pushes.Add(new ReadStatePush(key, room.NewestMessageAt));
        }

        foreach (var whisper in Whispers)
        {
            var key = $"whisper:{whisper.Id:D}";
            MarkConversationReadLocally(key, whisper.NewestMessageAt);
            pushes.Add(new ReadStatePush(key, whisper.NewestMessageAt));
        }

        _ = _readStatePusher.RequestManyAsync(pushes);

        RefreshWhisperUnreadTotal();
        SaveDraftSnapshot();
    }

    [RelayCommand]
    private void SelectNextRoom() => SelectAdjacentRoom(1);

    [RelayCommand]
    private void SelectPreviousRoom() => SelectAdjacentRoom(-1);

    [RelayCommand]
    private void SelectNextUnreadRoom()
    {
        if (Rooms.Count == 0)
        {
            return;
        }

        var start = SelectedRoom is null ? 0 : Rooms.IndexOf(SelectedRoom);
        for (var offset = 1; offset <= Rooms.Count; offset++)
        {
            var room = Rooms[(start + offset) % Rooms.Count];
            if (room.UnreadCount > 0)
            {
                OpenRoom(room);
                return;
            }
        }
    }

    private void SelectAdjacentRoom(int direction)
    {
        if (Rooms.Count == 0)
        {
            return;
        }

        var current = SelectedRoom is null ? -1 : Rooms.IndexOf(SelectedRoom);
        if (current < 0)
        {
            current = 0;
        }

        var next = (current + direction + Rooms.Count) % Rooms.Count;
        OpenRoom(Rooms[next]);
    }

    private async Task LoadRoomsAsync()
    {
        var channels = await _api.GetChannelsAsync();
        var seen = new HashSet<Guid>();

        foreach (var listed in channels.OrderBy(channel => channel.Position).ThenBy(channel => channel.Name))
        {
            var channel = StaysPrivate(listed, _e2ee.RemembersPrivateRoom(listed.Id));
            if (!ReferenceEquals(channel, listed))
            {
                ClientLog.Warning("The server lists the private room {ChannelId} as public; it stays private on this device.", listed.Id);
            }

            seen.Add(channel.Id);
            RememberTimer(channel.Id, channel.Timer);
            if (_roomMap.TryGetValue(channel.Id, out var existing))
            {
                existing.Apply(channel);
                ConfigureRoomCommands(existing);
            }
            else
            {
                var room = new RoomItemViewModel(channel, new RelayCommand(() => { }));
                ConfigureRoomCommands(room);
                _roomMap[channel.Id] = room;
                Rooms.Add(room);
            }
        }

        foreach (var removed in _roomMap.Keys.Where(id => !seen.Contains(id)).ToArray())
        {
            var room = _roomMap[removed];
            _roomMap.Remove(removed);
            Rooms.Remove(room);
        }

        // The server count can lag behind a read push that is still on its
        // way; what is on screen in the active window is read.
        if (ConversationSeen && !IsWhisperActive && SelectedRoom is { } shown && shown.UnreadCount != 0)
        {
            shown.UnreadCount = 0;
        }

        SortRooms();
        UpdateRoomVoiceCounts();
        RefreshMemberVoiceRooms();
        UpdateMemberLabels();
        _ = ShowLastRoomMessagesAsync(channels);

        if (SelectedRoom is not null && !_roomMap.ContainsKey(SelectedRoom.Id))
        {
            SelectedRoom = Rooms.FirstOrDefault();
        }

        OpenPendingNotificationTarget();
    }

    /// <summary>
    /// A room this device knows as private (it accepted a signed member list
    /// for it) stays private here, whatever the server says now. A server
    /// that declared it public would otherwise get the next messages, the
    /// call and the shared screen in plain text. Treated as private, the
    /// room's missing member list stops encryption with a reason instead.
    /// </summary>
    /// <param name="rememberedPrivate">This device accepted a signed member list for the room.</param>
    internal static ChannelDto StaysPrivate(ChannelDto channel, bool rememberedPrivate) =>
        channel.IsPrivate || !rememberedPrivate ? channel : channel with { IsPrivate = true };

    private void ConfigureRoomCommands(RoomItemViewModel room)
    {
        room.SelectCommand = new RelayCommand(() => OpenRoom(room));
        room.ToggleVoiceCommand = new AsyncRelayCommand(() => ToggleRoomVoiceAsync(room));
        room.ManageCommand = new AsyncRelayCommand(() => ManageRoomAsync(room));
        room.ToggleMuteCommand = new RelayCommand(() => ToggleRoomMute(room));
        room.ToggleFavoriteCommand = new RelayCommand(() => ToggleRoomFavorite(room));
        room.MarkReadCommand = new RelayCommand(() => MarkRoomRead(room));
        room.MarkAllReadCommand = new RelayCommand(MarkAllRead);
        room.IsMuted = IsRoomMuted(room.Id);
        room.IsFavorite = IsRoomFavorite(room.Id);
        room.CanManage = room.IsPrivate && room.OwnerId == _session.User?.Id;
    }

    private void MarkRoomRead(RoomItemViewModel room) =>
        MarkConversationRead($"room:{room.Id:D}", room.NewestMessageAt);

    private bool IsRoomMuted(Guid roomId) =>
        _settingsStore.Current.MutedRoomIds.Contains(roomId.ToString("D"));

    private bool IsRoomFavorite(Guid roomId) =>
        _settingsStore.Current.FavoriteRoomIds.Contains(roomId.ToString("D"));

    private void ToggleRoomMute(RoomItemViewModel room)
    {
        var settings = _settingsStore.Current;
        var id = room.Id.ToString("D");
        if (settings.MutedRoomIds.Contains(id))
        {
            settings.MutedRoomIds.Remove(id);
        }
        else
        {
            settings.MutedRoomIds.Add(id);
        }

        room.IsMuted = settings.MutedRoomIds.Contains(id);
        _settingsStore.Save(settings);
    }

    private void ToggleRoomFavorite(RoomItemViewModel room)
    {
        var settings = _settingsStore.Current;
        var id = room.Id.ToString("D");
        if (settings.FavoriteRoomIds.Contains(id))
        {
            settings.FavoriteRoomIds.Remove(id);
        }
        else
        {
            settings.FavoriteRoomIds.Add(id);
        }

        room.IsFavorite = settings.FavoriteRoomIds.Contains(id);
        SortRooms();
        _settingsStore.Save(settings);
    }

    private void SortRooms()
    {
        var sorted = Rooms
            .OrderByDescending(room => room.IsFavorite)
            .ThenBy(room => room.Position)
            .ThenBy(room => room.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        Rooms.Clear();
        foreach (var room in sorted)
        {
            Rooms.Add(room);
        }
    }

    private DateTimeOffset? GetLastRead(string key) =>
        _settingsStore.Current.LastReadAt.TryGetValue(SettingsKey(key), out var timestamp)
            ? timestamp
            : null;

    /// <summary>The settings key of a conversation's draft or read time for this account.</summary>
    private string SettingsKey(string conversation) =>
        _session.User is { } user ? ConversationKeys.Scoped(user.Id, conversation) : conversation;

    private static DateTimeOffset? LatestRead(DateTimeOffset? first, DateTimeOffset? second) =>
        first is null ? second : second is null ? first : first > second ? first : second;

    /// <summary>
    /// Marks a conversation as read here and on the server.
    /// </summary>
    /// <param name="readUpTo">
    /// The read watermark: send time (server clock) of the newest message the
    /// user has seen, or null for "up to now".
    /// </param>
    private void MarkConversationRead(string key, DateTimeOffset? readUpTo)
    {
        MarkConversationReadLocally(key, readUpTo);
        _ = _readStatePusher.RequestAsync(key, readUpTo);
    }

    private void MarkConversationReadLocally(string key, DateTimeOffset? readUpTo)
    {
        var timestamp = readUpTo ?? DateTimeOffset.UtcNow;
        var settings = _settingsStore.Current;
        var settingsKey = SettingsKey(key);
        if (!settings.LastReadAt.TryGetValue(settingsKey, out var existing) || existing < timestamp)
        {
            settings.LastReadAt[settingsKey] = timestamp;
        }

        if (key.StartsWith("room:", StringComparison.Ordinal) &&
            Guid.TryParse(key[5..], out var roomId) &&
            _roomMap.TryGetValue(roomId, out var room))
        {
            room.MarkRead(timestamp);
        }
        else if (key.StartsWith("whisper:", StringComparison.Ordinal) &&
                 Guid.TryParse(key[8..], out var whisperId) &&
                 _whisperMap.TryGetValue(whisperId, out var whisper))
        {
            whisper.MarkRead(timestamp);
        }
    }

    /// <summary>
    /// Send time of the newest confirmed message of the conversation on
    /// screen: what the user has actually seen. Pending and failed messages
    /// carry the client's clock and are left out.
    /// </summary>
    private DateTimeOffset? NewestShownSentAt(string key)
    {
        var whisper = key.StartsWith("whisper:", StringComparison.Ordinal);
        if (!Guid.TryParse(key.AsSpan(whisper ? 8 : 5), out var id))
        {
            return null;
        }

        DateTimeOffset? newest = null;
        foreach (var message in Messages)
        {
            var belongs = whisper
                ? message.WhisperConversationId == id
                : !message.IsWhisper && message.ChannelId == id;
            if (belongs && !message.IsPending && !message.IsFailed &&
                (newest is null || message.SentAt > newest))
            {
                newest = message.SentAt;
            }
        }

        return newest;
    }

    /// <summary>
    /// Marks the conversation on screen as read, but only while the window is
    /// active. Otherwise it is remembered and marked on activation: a message
    /// that arrives in a minimised window has not been seen, and marking it
    /// read on the server cleared the unread state on every other device.
    /// </summary>
    private void MarkShownConversationRead(string key)
    {
        if (ConversationSeen)
        {
            MarkConversationRead(key, NewestShownSentAt(key));
            return;
        }

        _readWhenActive = key;
    }

    private Task SendReadStateAsync(string key, DateTimeOffset? readUpTo)
    {
        if (!TryParseConversationKey(key, out var targetId, out var whisper))
        {
            return Task.CompletedTask;
        }

        return readUpTo is { } watermark
            ? _realtime.MarkReadUpToAsync(targetId, whisper, watermark)
            : _realtime.MarkReadManyAsync([new ReadMarkDto(targetId, whisper, null)]);
    }

    private async Task SendReadStatesAsync(IReadOnlyList<ReadStatePush> pushes)
    {
        var marks = new List<ReadMarkDto>(pushes.Count);
        foreach (var push in pushes)
        {
            if (TryParseConversationKey(push.Key, out var targetId, out var whisper))
            {
                marks.Add(new ReadMarkDto(targetId, whisper, push.ReadUpTo));
            }
        }

        if (marks.Count > 0)
        {
            await _realtime.MarkReadManyAsync(marks);
        }
    }

    private static bool TryParseConversationKey(string key, out Guid targetId, out bool whisper)
    {
        whisper = key.StartsWith("whisper:", StringComparison.Ordinal);
        targetId = Guid.Empty;
        return (whisper || key.StartsWith("room:", StringComparison.Ordinal)) &&
               Guid.TryParse(key.AsSpan(whisper ? 8 : 5), out targetId);
    }

    private void OnReadStateChanged(ReadStateDto update)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var key = SettingsKey(update.IsWhisper
                ? $"whisper:{update.TargetId:D}"
                : $"room:{update.TargetId:D}");
            var settings = _settingsStore.Current;
            if (!settings.LastReadAt.TryGetValue(key, out var existing) || existing < update.LastReadAt)
            {
                settings.LastReadAt[key] = update.LastReadAt;
            }

            if (update.IsWhisper)
            {
                if (_whisperMap.TryGetValue(update.TargetId, out var whisper))
                {
                    whisper.ApplyReadState(update.LastReadAt);
                    RefreshWhisperUnreadTotal();
                }
            }
            else if (_roomMap.TryGetValue(update.TargetId, out var room))
            {
                room.ApplyReadState(update.LastReadAt);
            }
        });
    }

    private static void ApplyUnreadDivider(
        IReadOnlyList<MessageViewModel> messages,
        DateTimeOffset? lastRead)
    {
        if (lastRead is null)
        {
            return;
        }

        foreach (var message in messages)
        {
            if (message.IsOwn || message.SentAt <= lastRead)
            {
                continue;
            }

            message.ShowUnreadDivider = true;
            return;
        }
    }

    /// <summary>
    /// Keys that came in (accepted devices, the account's keys taken with
    /// the recovery key) can decrypt messages that showed as unreadable;
    /// reload the open conversation so they appear without switching away.
    /// </summary>
    private void ReloadOpenConversation() => Dispatcher.UIThread.Post(() =>
    {
        if (_detached)
        {
            return;
        }

        if (IsWhisperActive && SelectedWhisper is { } whisper)
        {
            _ = LoadWhisperAsync(whisper);
        }
        else if (SelectedRoom is { } room)
        {
            _ = LoadRoomAsync(room);
        }
    });

    private async Task LoadRoomAsync(RoomItemViewModel room)
    {
        _historyCts?.Cancel();
        _historyCts?.Dispose();
        var cts = new CancellationTokenSource();
        _historyCts = cts;

        var readKey = $"room:{room.Id:D}";
        bool BelongsHere(MessageViewModel existing) => !existing.IsWhisper && existing.ChannelId == room.Id;
        bool StillShown() => !IsWhisperActive && SelectedRoom?.Id == room.Id;
        var shownBeforeLoad = Messages.Where(BelongsHere).Select(message => message.Id).ToHashSet();
        var lastRead = LatestRead(room.LastReadAt, GetLastRead(readKey));
        if (ConversationSeen)
        {
            room.MarkRead();
        }

        // Not only after a failed load: while the page is on its way (a slow
        // or stalled connection can take half a minute), the list must not
        // keep showing the conversation the user came from under this one's
        // header, where the next message goes.
        ShowOnlyLocalMessagesIfForeign(BelongsHere, readKey, StillShown);
        IsLoadingMessages = true;
        IsChatEmpty = false;
        if (room.IsPrivate)
        {
            // Beside the page, not after it; they take their places wherever it is.
            _ = LoadTimerLinesAsync(room.Id, isWhisper: false);
        }

        try
        {
            var page = await _api.GetMessagesAsync(room.Id, limit: _session.Limits.MessagePageSize, cancellationToken: cts.Token);
            if (cts.IsCancellationRequested || !StillShown())
            {
                return;
            }

            var loaded = new List<MessageViewModel>(page.Messages.Count);
            await _e2ee.PrepareSenderKeysAsync(page.Messages);
            foreach (var message in page.Messages)
            {
                // Deleted while the page was on its way: its snapshot is
                // older than the deletion.
                if (_deletedWhileArriving.Consume(message.Id))
                {
                    continue;
                }

                loaded.Add(await CreateMessageViewModelAsync(message));
            }

            // A whisper opened meanwhile has its own load, which does not
            // cancel this one; this page must not replace its list.
            if (cts.IsCancellationRequested || !StillShown())
            {
                return;
            }

            ReplaceHistory(loaded, BelongsHere, shownBeforeLoad, readKey);

            HasMoreMessages = page.HasMore;
            HasNewerMessages = false;
            ResolveReplyPreviews(Messages);
            ApplyUnreadDivider(Messages, lastRead);
            MarkShownConversationRead(readKey);
            UpdateDayDividers();
            IsChatEmpty = Messages.Count == 0;
            _ = RefreshRoomMemberBannerAsync(room);

            // Unsent messages stay in the list, but the room list shows what
            // the room really holds.
            var lastLoaded = HistoryMerge.NewestConfirmed(Messages);
            if (lastLoaded is not null)
            {
                room.UpdatePreview(lastLoaded.Id, PreviewAuthor(lastLoaded.AuthorId, lastLoaded.AuthorName), lastLoaded.Content, lastLoaded.SentAt, lastLoaded.ExpiresAt);
            }
            else
            {
                room.ClearPreview();
            }

            ScrollToLatestRequested?.Invoke();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Superseded by another load. A timeout is cancelled as well, but
            // not by us: it is an error like any other and is reported below.
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
            ShowOnlyLocalMessagesIfForeign(BelongsHere, readKey, StillShown);
        }
        finally
        {
            if (!cts.IsCancellationRequested)
            {
                IsLoadingMessages = false;
            }
        }
    }

    /// <summary>
    /// After a failed load the list may still show the conversation the user
    /// came from, under the header of the new one, where the next message
    /// would be sent. Show this conversation's unsent messages instead.
    /// </summary>
    private void ShowOnlyLocalMessagesIfForeign(
        Func<MessageViewModel, bool> belongsHere,
        string conversation,
        Func<bool> stillShown)
    {
        if (!stillShown() || Messages.All(belongsHere))
        {
            return;
        }

        // Nothing was loaded, so nothing shown here can be stale: keep it all.
        ReplaceHistory([], belongsHere, new HashSet<Guid>(), conversation);
        HasMoreMessages = false;
        HasNewerMessages = false;
        UpdateDayDividers();
        IsChatEmpty = Messages.Count == 0;
    }

    /// <summary>
    /// Shows a freshly loaded history page without losing what exists only
    /// locally: messages still pending or failed (with their Retry action)
    /// unless the page already contains them, and live messages of the same
    /// conversation that arrived while the page was being loaded/decrypted.
    /// Previously a reconnect cleared both, together with the text the user
    /// had typed for a failed send.
    /// </summary>
    /// <summary>
    /// An honest server stores each (author, client nonce) once per
    /// conversation; resending the same nonce returns the existing message.
    /// A second encrypted message with the same pair is a replayed envelope,
    /// since the nonce is signed into it and cannot be changed by the server.
    /// </summary>
    private static void MarkIfReplayed(MessageViewModel candidate, IEnumerable<MessageViewModel> existing)
    {
        if (!candidate.IsEncrypted || string.IsNullOrEmpty(candidate.ClientNonce))
        {
            return;
        }

        var duplicate = existing.Any(other =>
            other.Id != candidate.Id &&
            other.IsEncrypted &&
            !other.IsPending &&
            !other.IsFailed &&
            other.AuthorId == candidate.AuthorId &&
            string.Equals(other.ClientNonce, candidate.ClientNonce, StringComparison.Ordinal));
        if (duplicate)
        {
            candidate.Content = AppLocalization.Translate(E2eeService.ReplayedMessageText);
        }
    }

    private void ReplaceHistory(
        List<MessageViewModel> loaded,
        Func<MessageViewModel, bool> belongsHere,
        IReadOnlySet<Guid> shownBeforeLoad,
        string conversation)
    {
        foreach (var message in loaded)
        {
            _outbox.Confirm(conversation, message.ClientNonce);
        }

        var merged = HistoryMerge.Merge(
            loaded,
            Messages.Where(belongsHere).ToArray(),
            shownBeforeLoad,
            _outbox.For(conversation));

        _historyGeneration++;
        Messages.Clear();
        foreach (var message in merged)
        {
            if (!message.IsPending && !message.IsFailed)
            {
                MarkIfReplayed(message, Messages);
            }

            Messages.Add(message);
        }
    }

    private async Task<MessageViewModel> CreateMessageViewModelAsync(MessageDto message)
    {
        // A room that is not in the list (yet) is treated as private: strictly.
        var isPrivate = Rooms.FirstOrDefault(room => room.Id == message.ChannelId)?.IsPrivate ?? true;
        var isEncrypted = MessageEncryption.IsClaimed(message.EncryptedContent);
        if (!isEncrypted && isPrivate)
        {
            // Private rooms are encrypted without exception: readable text
            // there can only have come from the server.
            message = message with
            {
                Content = AppLocalization.Translate(E2eeService.ForgedPlaintextText),
                Attachments = []
            };
        }

        if (isEncrypted)
        {
            // Public rooms are never encrypted; an envelope there is not opened.
            var payload = isPrivate
                ? await _e2ee.TryDecryptRoomMessageAsync(
                    message.ChannelId,
                    message.AuthorId,
                    message.EncryptedContent!,
                    message.ClientNonce,
                    message.SentAt,
                    message.Attachments)
                : null;

            // The same envelope under another id: the server hands out an
            // old message (perhaps a deleted one) as a new one.
            var replayed = payload is not null &&
                           _e2ee.IsReplayedEnvelope($"room:{message.ChannelId:D}", message.AuthorId, payload, message.Id);
            var note = replayed ? string.Empty : E2eeService.IntegrityNote(payload, message.Attachments, message.SentAt);
            message = message with
            {
                Content = replayed
                    ? AppLocalization.Translate(E2eeService.ReplayedMessageText)
                    : payload?.Text ?? AppLocalization.Translate("Nachricht kann nicht entschlüsselt werden."),
                Attachments = replayed ? [] : E2eeService.AttachmentsOf(payload, message.Attachments)
            };
            var decrypted = CreateMessageViewModel(message, isEncrypted);
            decrypted.IntegrityNote = note;
            if (!replayed)
            {
                decrypted.SignedPayload = payload;
                await ApplySealedReactionsAsync(decrypted, message.EncryptedReactions);
            }

            return ApplyPendingEdit(decrypted);
        }

        return ApplyPendingEdit(CreateMessageViewModel(message, isEncrypted));
    }

    /// <summary>
    /// An edit or a reaction that arrived before the message did (while it
    /// was being decrypted or its history page was loading) is applied now.
    /// </summary>
    private MessageViewModel ApplyPendingEdit(MessageViewModel message)
    {
        if (_editsWhileArriving.TryGet(message.Id, message.EditedAt, out var content, out var editedAt))
        {
            message.MarkEdited(content, editedAt);
        }

        if (_editsWhileArriving.TryGetEncrypted(message.Id, out var encryptedEdit))
        {
            message.MarkEncryptedEdit(encryptedEdit);
        }

        if (_reactionsWhileArriving.TryTake(message.Id, message.IsWhisper, out var reactions))
        {
            ApplyReactionUpdate(message, reactions);
        }

        return message;
    }

    private MessageViewModel CreateMessageViewModel(MessageDto message, bool isEncrypted = false)
    {
        var viewModel = new MessageViewModel(
            message,
            _session.User?.Id ?? Guid.Empty,
            CanModerate,
            message.ClientNonce,
            DownloadAttachmentAsync,
            isEncrypted,
            PreviewAttachmentAsync);
        AttachMessageCommands(viewModel);
        viewModel.ApplyReactions(message.Reactions, emoji => ToggleReactionAsync(viewModel, emoji));
        return viewModel;
    }

    private void AttachMessageCommands(MessageViewModel viewModel)
    {
        viewModel.IsUnprotected = !viewModel.IsEncrypted &&
                                  (viewModel.IsWhisper ||
                                   (_roomMap.TryGetValue(viewModel.ChannelId, out var itsRoom) && itsRoom.IsPrivate));
        viewModel.EditCommand = new RelayCommand(() => BeginEdit(viewModel));
        viewModel.DeleteCommand = new AsyncRelayCommand(() => DeleteMessageAsync(viewModel));
        viewModel.CopyCommand = new AsyncRelayCommand(async () =>
        {
            if (!viewModel.CanCopy)
            {
                return;
            }

            if (await _clipboard.SetTextAsync(viewModel.Content))
            {
                ShowToast("Nachricht kopiert.");
            }
        });
        viewModel.QuoteCommand = new RelayCommand(() => QuoteMessage(viewModel));
        viewModel.ReplyCommand = new RelayCommand(() => BeginReply(viewModel));
        viewModel.JumpToReplyCommand = new RelayCommand(() => JumpToReply(viewModel));
        viewModel.AddReactionCommand = new AsyncRelayCommand<string>(
            async emoji =>
            {
                if (!string.IsNullOrWhiteSpace(emoji))
                {
                    await ToggleReactionAsync(viewModel, emoji);
                }
            });
        foreach (var attachment in viewModel.Attachments)
        {
            RequestThumbnail(attachment);
        }
    }

    /// <summary>
    /// Shows an image attachment as itself in the history, loaded by the app
    /// (<see cref="ImageThumbnailService"/>). On a metered connection it is
    /// left alone, so that a list loaded later on Wi-Fi still loads it.
    /// </summary>
    private void RequestThumbnail(AttachmentViewModel attachment)
    {
        if (attachment.ThumbnailRequested || !attachment.CanHaveThumbnail)
        {
            return;
        }

        if (_thumbnails.Cached(attachment.Id) is { } cached)
        {
            attachment.ThumbnailRequested = true;
            attachment.Thumbnail = cached;
            return;
        }

        if (!_thumbnails.MayLoad)
        {
            return;
        }

        attachment.ThumbnailRequested = true;
        _ = ShowThumbnailAsync(attachment);
    }

    private async Task ShowThumbnailAsync(AttachmentViewModel attachment)
    {
        try
        {
            var dto = attachment.ToDto();
            var bitmap = await _thumbnails.GetAsync(dto.Id, async () => (await LoadAttachmentAsync(dto)).Content);
            if (bitmap is not null)
            {
                Dispatcher.UIThread.Post(() => attachment.Thumbnail = bitmap);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The attachment keeps its buttons; opening it says what is wrong.
            ClientLog.Warning(exception, "Could not load the picture of attachment {AttachmentId}.", attachment.Id);
        }
    }

    /// <summary>
    /// Adds a live message at its place by send time. Messages that need
    /// keys fetched before they can be decrypted finish later than plain ones
    /// sent after them; appended in arrival order, they appeared above
    /// newer messages.
    /// </summary>
    private void InsertChronologically(MessageViewModel message)
    {
        var index = Messages.Count;
        while (index > 0 && !Messages[index - 1].IsPending && !Messages[index - 1].IsFailed &&
               Messages[index - 1].SentAt > message.SentAt)
        {
            index--;
        }

        Messages.Insert(index, message);
    }

    private void QuoteMessage(MessageViewModel message)
    {
        if (!message.CanQuote)
        {
            return;
        }

        var content = string.IsNullOrWhiteSpace(message.Content)
            ? AppLocalization.Translate("Datei geteilt")
            : message.Content;
        if (content.Length > 240)
        {
            content = content[..240] + "…";
        }

        var quoted = content.Replace("\r\n", "\n").Replace('\n', ' ');
        var line = $"> {message.AuthorName}: {quoted}";

        // The quote carries the decrypted text. Sent in a conversation that
        // this client does not encrypt, it reached the server in clear.
        if (message.IsEncrypted && CurrentDraftKey is { } draftKey)
        {
            if (!OutgoingIsEncrypted)
            {
                ShowToast(
                    "Verschlüsselte Nachrichten kannst du nicht in einem öffentlichen Raum zitieren: Dort ginge der Text offen hinaus.",
                    error: true);
                return;
            }

            _encryptedQuotes.Remember(draftKey, line);
        }

        SetComposerText($"{line}\n\n{MessageInput}");
        ComposerFocusRequested?.Invoke();
        NotifySendState();
    }

    /// <summary>Whether a message sent in the conversation on screen is end-to-end encrypted.</summary>
    private bool OutgoingIsEncrypted => IsWhisperActive || SelectedRoom is { IsPrivate: true };

    /// <summary>The open conversation is end-to-end encrypted: a whisper or a private room.</summary>
    public bool IsConversationEncrypted => OutgoingIsEncrypted;

    /// <summary>The open conversation is a public room: every member and the server can read it.</summary>
    public bool IsConversationOpen => !IsWhisperActive && SelectedRoom is { IsPrivate: false };

    private void NotifyConversationProtection()
    {
        OnPropertyChanged(nameof(IsConversationEncrypted));
        OnPropertyChanged(nameof(IsConversationOpen));
        OnPropertyChanged(nameof(ShowEncryptedLabel));
        ShowConversationTimer();
    }

    /// <summary>
    /// Refuses to send a text unencrypted while it still contains a quote of
    /// an encrypted message.
    /// </summary>
    private bool BlocksPlaintextQuote(string conversationKey, string text, bool encrypted)
    {
        if (encrypted || !_encryptedQuotes.Contains(conversationKey, text))
        {
            return false;
        }

        ShowToast(
            "Die Nachricht zitiert eine verschlüsselte Nachricht. In einem öffentlichen Raum ginge sie offen hinaus; entferne das Zitat.",
            error: true);
        return true;
    }

    private async void JumpToReply(MessageViewModel message)
    {
        if (message.ReplyToMessageId is not { } targetId)
        {
            return;
        }

        var target = Messages.FirstOrDefault(item => item.Id == targetId);
        if (target is null)
        {
            ShowToast("Die zitierte Nachricht ist nicht mehr im geladenen Verlauf.", error: true);
            return;
        }

        target.IsHighlighted = true;
        ScrollToMessageRequested?.Invoke(target);
        await Task.Delay(TimeSpan.FromSeconds(4));
        target.IsHighlighted = false;
    }

    private void BeginReply(MessageViewModel message)
    {
        if (message.IsPending || message.IsFailed)
        {
            return;
        }

        _replyTarget = message;
        IsReplying = true;
        ReplyAuthor = message.AuthorName;
        ReplyPreview = !string.IsNullOrWhiteSpace(message.Content)
            ? message.Content.Length > 160 ? message.Content[..160] + "…" : message.Content
            : message.HasAttachments
                ? AppLocalization.Translate("Datei geteilt")
                : AppLocalization.Translate("Nachricht");
        ComposerFocusRequested?.Invoke();
        NotifySendState();
    }

    /// <summary>
    /// Drops an edit or reply in progress. Both point at a message of the
    /// conversation that is shown, so they end when it changes.
    /// </summary>
    private void ResetComposerTargets()
    {
        _editingMessage = null;
        IsEditing = false;
        EditingPreview = string.Empty;
        CancelReply();
    }

    [RelayCommand]
    private void CancelReply()
    {
        _replyTarget = null;
        IsReplying = false;
        ReplyAuthor = string.Empty;
        ReplyPreview = string.Empty;
        NotifySendState();
    }

    private static void ResolveReplyPreviews(IReadOnlyList<MessageViewModel> messages)
    {
        var byId = new Dictionary<Guid, MessageViewModel>();
        foreach (var item in messages)
        {
            byId.TryAdd(item.Id, item);
        }

        foreach (var message in messages.Where(message => message.ReplyToMessageId is not null))
        {
            if (byId.TryGetValue(message.ReplyToMessageId!.Value, out var target))
            {
                message.SetReplyPreview(target);
            }
        }
    }

    private async Task ToggleReactionAsync(MessageViewModel message, string emoji)
    {
        if (!IsConnected || !message.CanReact)
        {
            return;
        }

        try
        {
            if (!message.IsEncrypted)
            {
                await _realtime.ToggleReactionAsync(message.Id, message.IsWhisper, emoji);
                return;
            }

            // In an encrypted conversation the emoji is sealed like a
            // message; the same emoji again takes the reaction back.
            string? envelope = null;
            if (message.OwnSealedReaction(_session.User?.Id ?? Guid.Empty) != emoji)
            {
                if (string.IsNullOrEmpty(message.ClientNonce))
                {
                    throw new E2eeException(AppLocalization.Translate("Auf diese Nachricht lässt sich nicht reagieren."));
                }

                if (message.WhisperConversationId is { } conversationId)
                {
                    var peer = _whisperMap.GetValueOrDefault(conversationId)?.OtherUserId
                               ?? throw new E2eeException(AppLocalization.Translate("Auf diese Nachricht lässt sich nicht reagieren."));
                    envelope = await _e2ee.EncryptWhisperReactionAsync(conversationId, peer, message.ClientNonce, emoji);
                }
                else
                {
                    envelope = await _e2ee.EncryptRoomReactionAsync(message.ChannelId, message.ClientNonce, emoji);
                }
            }

            await _realtime.SetEncryptedReactionAsync(message.Id, message.IsWhisper, envelope);
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    private void OnEncryptedReactionUpdated(EncryptedReactionUpdateDto update) =>
        Dispatcher.UIThread.Post(async () =>
        {
            var message = Messages.FirstOrDefault(item => item.Id == update.MessageId && item.IsWhisper == update.IsWhisper);
            if (message is null)
            {
                // Still being opened, or on a page that is still loading.
                _sealedReactionsWhileArriving.Remember(update);
                return;
            }

            try
            {
                await ApplySealedReactionAsync(message, update.UserId, update.EncryptedContent, update.UpdatedAt);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                ClientLog.Warning(exception, "Could not apply a reaction to message {MessageId}.", update.MessageId);
            }
        });

    /// <summary>
    /// Opens the reactions to an encrypted message, the stored ones and those
    /// that arrived before it, and counts them on this device.
    /// </summary>
    private async Task ApplySealedReactionsAsync(MessageViewModel message, IReadOnlyList<EncryptedReactionDto>? stored)
    {
        foreach (var reaction in stored ?? [])
        {
            await ApplySealedReactionAsync(message, reaction.UserId, reaction.EncryptedContent, reaction.UpdatedAt);
        }

        if (_sealedReactionsWhileArriving.TryTake(message.Id, out var early))
        {
            foreach (var update in early)
            {
                await ApplySealedReactionAsync(message, update.UserId, update.EncryptedContent, update.UpdatedAt);
            }
        }
    }

    /// <summary>
    /// One member's reaction envelope (or its removal): opened, checked to
    /// belong to exactly this message, and counted. One that cannot be
    /// opened counts as nothing; in a whisper only the two participants count.
    /// </summary>
    private async Task ApplySealedReactionAsync(MessageViewModel message, Guid userId, string? envelope, DateTimeOffset storedAt)
    {
        var me = _session.User?.Id ?? Guid.Empty;
        if (message.WhisperConversationId is { } whisperId &&
            !ConversationGuards.IsWhisperParticipant(userId, me, _whisperMap.GetValueOrDefault(whisperId)?.OtherUserId))
        {
            return;
        }

        E2eeReactionPayload? reaction = null;
        if (envelope is not null)
        {
            reaction = message.WhisperConversationId is { } conversationId
                ? await _e2ee.TryDecryptWhisperReactionAsync(conversationId, userId, envelope, storedAt, message.ClientNonce)
                : await _e2ee.TryDecryptRoomReactionAsync(message.ChannelId, userId, envelope, storedAt, message.ClientNonce);
            if (reaction is null)
            {
                return;
            }
        }

        message.ApplySealedReaction(userId, reaction, me, emoji => ToggleReactionAsync(message, emoji));
    }

    private void OnReactionUpdated(ReactionUpdateDto update)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var message = Messages.FirstOrDefault(item => item.Id == update.MessageId);
            if (message is null)
            {
                // Still being decrypted, or on a page that is still loading.
                _reactionsWhileArriving.Remember(update);
                return;
            }

            ApplyReactionUpdate(message, update);
        });
    }

    private void ApplyReactionUpdate(MessageViewModel message, ReactionUpdateDto update)
    {
        // The flags in the update are the reacting member's; applied as they
        // were, everyone's own reaction showed as theirs.
        var mine = message.Reactions.FirstOrDefault(reaction => reaction.ReactedByMe)?.Emoji;
        message.ApplyReactions(
            update.ForViewer(_session.User?.Id, mine),
            emoji => ToggleReactionAsync(message, emoji));
    }

    private static void RefreshReplyPreviews(
        IReadOnlyList<MessageViewModel> messages,
        Guid targetId,
        MessageViewModel? target)
    {
        foreach (var message in messages.Where(message => message.ReplyToMessageId == targetId))
        {
            message.SetReplyPreview(target);
        }
    }

    private void BeginEdit(MessageViewModel message)
    {
        if (!message.CanEdit)
        {
            return;
        }

        _editingMessage = message;
        IsEditing = true;
        EditingPreview = message.Content.Length > 80
            ? message.Content[..80] + "…"
            : message.Content;
        SetComposerText(message.Content);
        ComposerFocusRequested?.Invoke();
        NotifySendState();
    }

    private async Task SaveEditAsync()
    {
        if (_editingMessage is not { } editing)
        {
            return;
        }

        var text = MessageInput.Trim();
        if (text.Length == 0)
        {
            return;
        }

        IsSending = true;
        NotifySendState();
        try
        {
            if (!editing.IsEncrypted)
            {
                await _realtime.EditMessageAsync(editing.Id, text);
            }
            else if (editing.SignedPayload is not { IsMessage: true } shown)
            {
                throw new E2eeException(AppLocalization.Translate("Diese Nachricht lässt sich nicht bearbeiten."));
            }
            else if (editing.WhisperConversationId is { } conversationId)
            {
                var peer = _whisperMap.GetValueOrDefault(conversationId)?.OtherUserId
                           ?? throw new E2eeException(AppLocalization.Translate("Diese Nachricht lässt sich nicht bearbeiten."));
                var envelope = await _e2ee.EncryptWhisperEditAsync(conversationId, peer, shown, text);
                await _realtime.EditWhisperAsync(editing.Id, envelope);
            }
            else
            {
                var envelope = await _e2ee.EncryptRoomEditAsync(editing.ChannelId, shown, text);
                await _realtime.EditEncryptedMessageAsync(editing.Id, envelope);
            }

            _editingMessage = null;
            IsEditing = false;
            EditingPreview = string.Empty;
            SetComposerText(GetDraft(CurrentDraftKey));
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
        finally
        {
            IsSending = false;
            NotifySendState();
        }
    }

    private async Task DeleteMessageAsync(MessageViewModel message)
    {
        if (!message.CanDelete)
        {
            return;
        }

        var confirmed = await _dialogs.ConfirmAsync(
            AppLocalization.Translate("Nachricht löschen"),
            AppLocalization.Translate("Diese Nachricht wird für alle Mitglieder entfernt."),
            AppLocalization.Translate("Löschen"),
            danger: true);
        if (!confirmed)
        {
            return;
        }

        try
        {
            if (message.IsWhisper)
            {
                await _realtime.DeleteWhisperAsync(message.Id);
            }
            else
            {
                await _realtime.DeleteMessageAsync(message.Id);
            }
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    /// <summary>
    /// An edit of an encrypted message in a private room: the new envelope is
    /// opened like a new message and applied only as a newer revision of
    /// exactly this message (same author, nonce and signed send time).
    /// Runs on the UI thread.
    /// </summary>
    private async Task ApplyEncryptedRoomEditAsync(MessageDto message)
    {
        try
        {
            // Public rooms are never encrypted; an envelope there is not opened.
            if (!(Rooms.FirstOrDefault(room => room.Id == message.ChannelId)?.IsPrivate ?? true))
            {
                return;
            }

            var edit = await _e2ee.TryDecryptRoomMessageAsync(
                message.ChannelId,
                message.AuthorId,
                message.EncryptedContent!,
                message.ClientNonce,
                message.SentAt,
                message.Attachments);
            if (edit is not { IsMessage: true, Revision: > 0 })
            {
                ClientLog.Warning("The edit of message {MessageId} could not be opened or is no edit; ignored.", message.Id);
                return;
            }

            var existing = IsWhisperActive ? null : Messages.FirstOrDefault(item => item.Id == message.Id);
            if (existing is null)
            {
                _editsWhileArriving.RememberEncrypted(message.Id, edit);
            }
            else if (existing.MarkEncryptedEdit(edit))
            {
                RefreshReplyPreviews(Messages, existing.Id, existing);
            }
            else
            {
                return;
            }

            if (_roomMap.TryGetValue(message.ChannelId, out var room) && room.LastMessageId == message.Id)
            {
                room.UpdatePreview(message.Id, PreviewAuthor(message.AuthorId, message.AuthorName), edit.Text, message.SentAt, message.ExpiresAt);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ClientLog.Warning(exception, "Could not apply the edit of message {MessageId}.", message.Id);
        }
    }

    private void OnMessageReceived(MessageDto message)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            var viewModel = await CreateMessageViewModelAsync(message);
            if (_deletedWhileArriving.Consume(message.Id))
            {
                // Deleted while its decryption was still waiting for keys.
                return;
            }

            viewModel.SetReplyPreview(
                Messages.FirstOrDefault(existing => existing.Id == viewModel.ReplyToMessageId));
            // Decryption can take a round trip, so a later plain message may
            // have been handled first: the preview shows the newest one.
            if (_roomMap.TryGetValue(message.ChannelId, out var room) &&
                (room.NewestMessageAt is null || message.SentAt >= room.NewestMessageAt))
            {
                room.UpdatePreview(message.Id, PreviewAuthor(message.AuthorId, message.AuthorName), viewModel.Content, message.SentAt, viewModel.ExpiresAt);
            }

            _outbox.Confirm($"room:{message.ChannelId:D}", message.ClientNonce);

            if (!IsWhisperActive && SelectedRoom?.Id == message.ChannelId)
            {
                var pending = message.ClientNonce is null
                    ? null
                    : Messages.FirstOrDefault(existing =>
                        existing.ClientNonce == message.ClientNonce && (existing.IsPending || existing.IsFailed));
                if (pending is not null)
                {
                    var index = Messages.IndexOf(pending);
                    if (index >= 0)
                    {
                        Messages[index] = viewModel;
                    }
                }
                else if (HasNewerMessages)
                {
                    // An older part of the room is shown; the message comes
                    // with the newer pages, not after a gap.
                    if (message.AuthorId != _session.User?.Id)
                    {
                        SelectedRoom.CountUnread(message.SentAt);
                    }

                    MaybeNotifyRoomMessage(message, room, viewModel);
                    return;
                }
                else if (!Messages.Any(existing => existing.Id == message.Id))
                {
                    MarkIfReplayed(viewModel, Messages);
                    InsertChronologically(viewModel);
                }
                else
                {
                    return;
                }

                UpdateDayDividers();
                IsChatEmpty = false;
                if (ConversationSeen)
                {
                    var key = $"room:{message.ChannelId:D}";
                    MarkConversationRead(key, NewestShownSentAt(key));
                }
                else if (message.AuthorId != _session.User?.Id)
                {
                    SelectedRoom.CountUnread(message.SentAt);
                    MarkFirstUnseen(viewModel);
                    _readWhenActive = $"room:{message.ChannelId:D}";
                }

                FollowLatestRequested?.Invoke();
            }
            else if (message.AuthorId != _session.User?.Id && room is not null)
            {
                room.CountUnread(message.SentAt);
            }

            MaybeNotifyRoomMessage(message, room, viewModel);
        });
    }

    private void OnMessageEdited(MessageDto message)
    {
        // An encrypted message is edited with a new envelope: it is opened
        // and checked like a new message. Plaintext from the server never
        // replaces the decrypted text.
        if (MessageEncryption.IsClaimed(message.EncryptedContent))
        {
            Dispatcher.UIThread.Post(async () => await ApplyEncryptedRoomEditAsync(message));
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            var existing = IsWhisperActive ? null : Messages.FirstOrDefault(item => item.Id == message.Id);
            if (existing is not null)
            {
                if (!existing.MarkEdited(message.Content, message.EditedAt))
                {
                    return;
                }

                RefreshReplyPreviews(Messages, existing.Id, existing);
            }
            else
            {
                _editsWhileArriving.Remember(message.Id, message.Content, message.EditedAt);
            }

            if (_roomMap.TryGetValue(message.ChannelId, out var room) &&
                room.LastMessageId == message.Id)
            {
                room.UpdatePreview(message.Id, PreviewAuthor(message.AuthorId, message.AuthorName), message.Content, message.SentAt, message.ExpiresAt);
            }
        });
    }

    private void OnMessageDeleted(Guid channelId, Guid messageId)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            var existing = IsWhisperActive ? null : Messages.FirstOrDefault(item => item.Id == messageId);
            if (existing is not null)
            {
                Messages.Remove(existing);
                UpdateDayDividers();
                IsChatEmpty = Messages.Count == 0;
            }
            else
            {
                _deletedWhileArriving.Remember(messageId);
            }
            RefreshReplyPreviews(Messages, messageId, null);

            if (!_roomMap.TryGetValue(channelId, out var room) ||
                room.LastMessageId != messageId)
            {
                return;
            }

            // Only when the room itself is on screen: while a whisper is
            // open, the list holds the whisper's messages, and the room's
            // preview showed the last whisper text (decrypted, too).
            if (!IsWhisperActive && SelectedRoom?.Id == channelId)
            {
                var last = HistoryMerge.NewestConfirmed(Messages);
                if (last is not null)
                {
                    room.UpdatePreview(last.Id, PreviewAuthor(last.AuthorId, last.AuthorName), last.Content, last.SentAt);
                }
                else
                {
                    room.ClearPreview();
                }

                return;
            }

            await RefreshRoomPreviewAsync(room);
        });
    }

    /// <summary>
    /// The newest message of each room as its preview in the list, as the server lists it with
    /// the rooms; in a private room decrypted here, with the keys for all of them fetched in one
    /// request. Checked like any message (<see cref="CreateMessageViewModelAsync"/>): readable
    /// text the server put into a private room is not shown as if a member wrote it.
    /// </summary>
    private async Task ShowLastRoomMessagesAsync(IReadOnlyList<ChannelDto> channels)
    {
        var newest = channels.Select(channel => channel.LastMessage).OfType<MessageDto>().ToArray();
        if (newest.Length == 0)
        {
            return;
        }

        try
        {
            var sealedOnes = newest.Where(message => MessageEncryption.IsClaimed(message.EncryptedContent)).ToArray();
            if (sealedOnes.Length > 0)
            {
                await _e2ee.PrepareSenderKeysAsync(sealedOnes);
            }

            foreach (var message in newest)
            {
                if (!_roomMap.TryGetValue(message.ChannelId, out var room) ||
                    (room.NewestMessageAt is { } shown && shown > message.SentAt))
                {
                    continue;
                }

                var shownMessage = await CreateMessageViewModelAsync(message);
                room.UpdatePreview(
                    message.Id,
                    PreviewAuthor(message.AuthorId, message.AuthorName),
                    shownMessage.Content,
                    message.SentAt,
                    message.ExpiresAt);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ClientLog.Warning(exception, "Could not show the newest room messages.");
        }
    }

    private async Task RefreshRoomPreviewAsync(RoomItemViewModel room)
    {
        try
        {
            var page = await _api.GetMessagesAsync(room.Id, limit: 1);
            var last = page.Messages.LastOrDefault();
            if (last is null)
            {
                room.ClearPreview();
            }
            else
            {
                // Decrypted and checked like any message: in a private room the
                // server only holds the envelope.
                var shown = await CreateMessageViewModelAsync(last);
                room.UpdatePreview(
                    last.Id,
                    PreviewAuthor(last.AuthorId, last.AuthorName),
                    shown.Content,
                    last.SentAt,
                    last.ExpiresAt);
            }
        }
        catch (Exception)
        {
        }
    }

    private void OnPresenceSnapshot(PresenceSnapshotDto snapshot)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _memberMap.Clear();
            foreach (var user in snapshot.Users)
            {
                var member = CreateMemberViewModel(user.Id);
                member.Apply(user, RoomNames());
                _memberMap[user.Id] = member;
            }

            var self = snapshot.Users.FirstOrDefault(user => user.Id == _session.User?.Id);
            if (IsVoiceConnected && self?.VoiceChannelId != _activeVoiceChannelId)
            {
                _ = HandleVoiceLossAsync(AppLocalization.Translate("Die Voice-Session wurde vom Server beendet."));
            }

            ApplyPresenceToConversations();
            RefreshMemberCollections();
            UpdateMemberLabels();
            UpdateRoomVoiceCounts();
        });
    }

    private void OnPresenceChanged(PresenceUserDto user)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_memberMap.TryGetValue(user.Id, out var member))
            {
                member = CreateMemberViewModel(user.Id);
                _memberMap[user.Id] = member;
            }

            member.Apply(user, RoomNames());
            member.IsContact = _contactMap.ContainsKey(user.Id);
            if (user.Id == _session.User?.Id && IsVoiceConnected)
            {
                if (user.VoiceChannelId != _activeVoiceChannelId)
                {
                    _ = HandleVoiceLossAsync(AppLocalization.Translate("Die Voice-Session wurde vom Server beendet."));
                }
                else if (user.SelfMuted != IsMuted || user.SelfDeafened != IsDeafened ||
                         user.VoiceKeyMissing != _reportedKeyMissing)
                {
                    // The server shows another state than this device is in
                    // (a state push failed or was refused). What the
                    // microphone does decides. Taking the server's word only
                    // changed the buttons: "muted" on screen while the
                    // microphone kept sending.
                    _ = ReportVoiceStateAgainAsync();
                }
            }

            UpdateWhisperPresence(user, user.Id);
            RefreshMemberCollections();
            UpdateMemberLabels();
            UpdateRoomVoiceCounts();
        });
    }

    private void OnPresenceRemoved(Guid userId)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_memberMap.Remove(userId))
            {
                Voice.RemoveSender(userId);
                UpdateWhisperPresence(null, userId);
                RefreshMemberCollections();
                UpdateMemberLabels();
                UpdateRoomVoiceCounts();
            }
        });
    }

    private void OnTypingReceived(TypingDto typing)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (typing.UserId == _session.User?.Id)
            {
                return;
            }

            // Public-room typing goes to every client; remember the room so
            // the indicator only shows in the room being typed in.
            _typingUsers[typing.UserId] = (typing.ChannelId, typing.DisplayName, DateTimeOffset.UtcNow.AddSeconds(4));
            UpdateTypingText();
        });
    }

    private void OnChannelCreated(ChannelDto channel)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            await LoadRoomsAsync();
            ShowToast(AppLocalization.Format("Raum „{0}“ wurde erstellt.", channel.Name));
        });
    }

    private void OnChannelUpdated(ChannelDto channel)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            await LoadRoomsAsync();
            if (!IsWhisperActive && SelectedRoom?.Id == channel.Id)
            {
                RefreshSelectedRoomHeader();
            }
        });
    }

    private void OnChannelAccessChanged(Guid channelId)
    {
        _e2ee.ForgetSendKeys(channelId);
        Dispatcher.UIThread.Post(async () =>
        {
            var selectedId = SelectedRoom?.Id;
            var hadRoom = _roomMap.ContainsKey(channelId);
            await LoadRoomsAsync();
            if (selectedId == channelId && _roomMap.TryGetValue(channelId, out var room))
            {
                OpenRoom(room);
            }
            else if (SelectedRoom is not null && !_roomMap.ContainsKey(SelectedRoom.Id))
            {
                OpenRoom(Rooms.FirstOrDefault() ?? _roomMap.Values.First());
            }

            if (!hadRoom && _roomMap.TryGetValue(channelId, out var addedRoom))
            {
                ShowToast(AppLocalization.Format("Du bist jetzt Mitglied von „{0}“.", addedRoom.Name));
            }
        });
    }

    private void OnChannelDeleted(Guid channelId)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            if (_activeVoiceChannelId == channelId)
            {
                await LeaveVoiceInternalAsync(notifyServer: false, showToastMessage: false);
            }

            await LoadRoomsAsync();
            if (!IsWhisperActive && (SelectedRoom?.Id == channelId || SelectedRoom is null))
            {
                SelectedRoom = Rooms.FirstOrDefault();
            }
            else if (IsWhisperActive && SelectedRoom is null)
            {
                SelectedRoom = Rooms.FirstOrDefault();
            }

            ShowToast("Der Raum wurde gelöscht.");
        });
    }

    private void OnRealtimeStateChanged(RealtimeState state)
    {
        Dispatcher.UIThread.Post(() =>
        {
            switch (state)
            {
                case RealtimeState.Connected:
                    IsConnected = true;
                    IsReconnecting = false;
                    ConnectionBanner = null;
                    _ = _readStatePusher.FlushAsync();
                    break;
                case RealtimeState.Connecting:
                case RealtimeState.Reconnecting:
                    IsConnected = false;
                    IsReconnecting = true;
                    ConnectionBanner = AppLocalization.Translate("Verbindung wird wiederhergestellt …");
                    break;
                case RealtimeState.Disconnected:
                    IsConnected = false;
                    IsReconnecting = false;
                    ConnectionBanner = AppLocalization.Translate("Verbindung getrennt.");
                    break;
            }

            if ((state is RealtimeState.Reconnecting or RealtimeState.Disconnected) &&
                _voiceSessionDesired &&
                IsVoiceConnected &&
                !_voiceReconnectPending)
            {
                _ = HandleVoiceLossAsync(AppLocalization.Translate("Die Netzwerkverbindung wurde unterbrochen."));
            }

            NotifySendState();
        });
    }

    private void OnRealtimeReconnected()
    {
        // Whatever changed while this device was away is asked anew.
        _e2ee.ForgetSendKeys();
        _ = ProcessDevicePairingSafelyAsync();
        _ = _e2ee.SyncVaultRecordsAsync();
        Dispatcher.UIThread.Post(async () =>
        {
            var selectedRoomId = SelectedRoom?.Id;
            var selectedWhisperId = SelectedWhisper?.Id;
            var whisperOpen = IsWhisperActive;

            // Each step on its own: one failed request (an HTTP hiccup right
            // after the socket came back) used to skip the rest, including
            // the voice reconnect, which then hung in "reconnecting".
            await LoadSecurityNoticesAsync();
            await TryResyncStepAsync(LoadRoomsAsync);
            await TryResyncStepAsync(() => Task.WhenAll(LoadWhispersAsync(), LoadContactsAsync()));
            await TryResyncStepAsync(async () =>
            {
                // Only the conversation still on screen; a user who opened
                // another one meanwhile is not pulled back.
                if (whisperOpen != IsWhisperActive ||
                    SelectedWhisper?.Id != selectedWhisperId ||
                    (!whisperOpen && SelectedRoom?.Id != selectedRoomId))
                {
                    return;
                }

                if (selectedWhisperId is { } whisperId &&
                    _whisperMap.TryGetValue(whisperId, out var whisper))
                {
                    // Setting the same instance raises no change, so messages
                    // sent while disconnected would never show up.
                    if (ReferenceEquals(SelectedWhisper, whisper))
                    {
                        await LoadWhisperAsync(whisper);
                    }
                    else
                    {
                        SelectedWhisper = whisper;
                    }
                }
                else if (selectedRoomId is { } roomId && _roomMap.TryGetValue(roomId, out var room))
                {
                    if (SelectedRoom?.Id != room.Id)
                    {
                        SelectedRoom = room;
                    }
                    else
                    {
                        await LoadRoomAsync(room);
                    }
                }
                else if (SelectedRoom is null)
                {
                    SelectedRoom = Rooms.FirstOrDefault();
                }
            });

            ShowToast("Wieder verbunden.");
            await TryResyncStepAsync(ResumeVoiceAfterReconnectAsync);
        });
    }

    private async Task TryResyncStepAsync(Func<Task> step)
    {
        try
        {
            await step();
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "A resync step after reconnecting failed.");
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    private void OnRealtimeConnectionError(string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ConnectionBanner = message;
            ShowToast(message, error: true);
        });
    }

    private void OnForceLogout(string reason)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            var message = reason switch
            {
                "banned" => "Dein Konto wurde gesperrt.",
                var value when value.StartsWith("kicked", StringComparison.Ordinal) =>
                    value.Length > 7
                        ? AppLocalization.Format("Du wurdest gekickt: {0}", value[7..].Trim())
                        : AppLocalization.Translate("Du wurdest vom Server gekickt."),
                _ => AppLocalization.Translate("Du wurdest vom Server getrennt.")
            };

            ShowToast(message, error: true);
            await SignOutAsync(revokeServerSession: false);
        });
    }

    private void OnSessionExpired()
    {
        Dispatcher.UIThread.Post(async () =>
        {
            if (_sessionExpiredHandled)
            {
                return;
            }

            _sessionExpiredHandled = true;
            // Run out, ended by a password change elsewhere, or this device
            // was removed from the account's list: signed out either way.
            ShowToast("Dieses Gerät ist nicht mehr angemeldet. Melde dich erneut an.", error: true);
            await SignOutAsync(revokeServerSession: false);
        });
    }

    private bool _signingOut;

    private async Task SignOutAsync(bool revokeServerSession)
    {
        // Set at once, not at the end: a ban sends ForceLogout and the next
        // token refresh reports the session as expired, and both used to run
        // the whole sign-out. The second one, finishing later, could clear
        // the session of a user who had signed in again meanwhile.
        if (_detached || _signingOut)
        {
            return;
        }

        _signingOut = true;

        // While the session is still valid: a running screen share is ended
        // on the server too. Dispose() would try it after the token is gone,
        // and the room kept seeing an "active" share.
        if (IsScreenSharing)
        {
            try
            {
                await StopScreenShareAsync(stopServer: revokeServerSession, showToast: false)
                    .WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
            }
        }

        CancelVoiceReconnectState();
        _voiceSessionDesired = false;
        _voiceDesiredChannelId = null;
        IsVoiceReconnecting = false;
        IsVoiceConnecting = false;

        try
        {
            await Voice.StopAsync();
        }
        catch (Exception)
        {
        }

        try
        {
            await _realtime.DisconnectAsync();
        }
        catch (Exception)
        {
        }

        if (revokeServerSession)
        {
            try
            {
                await _api.LogoutAsync();
            }
            catch (Exception)
            {
            }
        }

        _sessionStore.Clear();
        _session.Clear();
        Dispose();
        SignedOut?.Invoke();
    }

    private void OnGlobalPushToTalkChanged(bool held)
    {
        _globalPttHeld = held;
        if (!IsVoiceConnected)
        {
            return;
        }

        // On the hook's thread, at once: the gate must not wait for the UI.
        var effective = held || _windowPttHeld;
        _voice.SetPushToTalk(effective);
        Dispatcher.UIThread.Post(() =>
        {
            IsPttHeld = effective;
            VoiceStatusText = VoiceStatusLabel(IsDeafened, IsMuted, effective);
        });
    }

    private void UpdateGlobalPushToTalk()
    {
        var isPtt = string.Equals(
            _settingsStore.Current.VoiceMode,
            AppSettings.VoiceModePtt,
            StringComparison.Ordinal);

        if (IsVoiceConnected && isPtt)
        {
            if (_globalPtt.IsRunning)
            {
                return;
            }

            _globalHookUser = _globalPtt.TryStart(_settingsStore.Current.PushToTalkKey);
        }
        else
        {
            // Always, not only when the hook is running: on Android a start
            // that is still waiting for the accessibility service would
            // otherwise arm it once the user enables the service, outside
            // any call, and Volume-Down would stop changing the volume.
            _globalPtt.Stop();
            _globalHookUser = false;
        }
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        UpdateTypingText();
        SweepExpired(DateTimeOffset.UtcNow);

        if (ToastVisible && DateTimeOffset.UtcNow >= _toastHideAt)
        {
            ToastVisible = false;
        }

        if (IsConnected && DateTimeOffset.UtcNow >= _nextPingAt)
        {
            _nextPingAt = DateTimeOffset.UtcNow.AddSeconds(5);
            _ = MeasurePingAsync();
        }

        if (IsVoiceConnected)
        {
            UpdateVoiceTimer();
        }
        else
        {
            UpdateSpeakingStates(new Dictionary<Guid, float>());
        }

        var unread = Rooms.Sum(room => room.UnreadCount) + WhisperUnreadTotal;
        WindowTitle = unread > 0 ? $"Inferno ({UnreadCounts.Format(unread)})" : "Inferno";
    }

    private async Task MeasurePingAsync()
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var result = await _realtime.PingAsync();
            _voiceRttMs = result is null
                ? null
                : Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
        catch (Exception)
        {
            _voiceRttMs = null;
        }

        UpdateVoiceMetrics();
    }

    private void UpdateVoiceMetrics()
    {
        if (!IsVoiceConnected)
        {
            return;
        }

        var metrics = _voice.GetMetrics();
        VoiceRttText = _voiceRttMs is { } rtt ? $"{rtt:0} ms" : "—";
        VoiceLossText = $"{metrics.LossPercent:0.0} %";
        VoiceJitterText = $"{metrics.JitterMs:0} ms";
        VoicePacketsText = $"{metrics.PacketsReceived} / {metrics.PacketsSent}";
        VoiceMetricsText = _voiceRttMs is { } latency
            ? AppLocalization.Format("{0:0} ms · {1:0.0} % Verlust", latency, metrics.LossPercent)
            : AppLocalization.Format("{0:0.0} % Verlust", metrics.LossPercent);
    }

    private void ApplyUserVolumes()
    {
        foreach (var (userId, volume) in _userVolumes)
        {
            _voice.SetUserVolume(userId, volume);
        }
    }

    private void UpdateTypingText()
    {
        if (IsWhisperActive)
        {
            UpdateWhisperTypingText();
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var expired = _typingUsers
            .Where(pair => pair.Value.ExpiresAt <= now)
            .Select(pair => pair.Key)
            .ToArray();
        foreach (var userId in expired)
        {
            _typingUsers.Remove(userId);
        }

        var selectedRoomId = SelectedRoom?.Id;
        var names = _typingUsers.Values
            .Where(value => value.ChannelId == selectedRoomId)
            .Select(value => value.DisplayName)
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        TypingText = names.Length switch
        {
            0 => string.Empty,
            1 => AppLocalization.Format("{0} tippt …", names[0]),
            2 => AppLocalization.Format("{0} und {1} tippen …", names[0], names[1]),
            _ => AppLocalization.Format("{0} Personen tippen …", names.Length)
        };
    }

    private void ShowToast(string message, bool error = false)
    {
        ToastMessage = AppLocalization.Translate(message);
        IsToastError = error;
        ToastVisible = true;
        _toastHideAt = DateTimeOffset.UtcNow.AddSeconds(4);
    }

    private void NotifySendState()
    {
        OnPropertyChanged(nameof(CanSendMessage));
        OnPropertyChanged(nameof(SendButtonText));
        OnPropertyChanged(nameof(HasConnectionBanner));
        SendMessageCommand.NotifyCanExecuteChanged();
    }

    private void RefreshSelectedRoomHeader()
    {
        if (IsWhisperActive)
        {
            return;
        }

        if (SelectedRoom is null)
        {
            RoomTitle = AppLocalization.Translate("Kein Raum");
            RoomTopic = string.Empty;
            return;
        }

        RoomTitle = SelectedRoom.Name;
        RoomTopic = SelectedRoom.Topic;
        VoiceSectionTitle = AppLocalization.Format(
            "IM VOICE · {0}",
            SelectedRoom.Name.ToUpperInvariant());
        RoomTopic = SelectedRoom.Topic;
    }

    /// <summary>
    /// Tells the voice encryption who this window lists in the voice room it
    /// is connected to. The key of an encrypted conversation is only shared
    /// with members the user can see there.
    /// </summary>
    private void ReportVisibleVoiceMembers()
    {
        if (_activeVoiceChannelId is { } channelId)
        {
            ReportVisibleVoiceMembers(channelId);
        }
    }

    private void ReportVisibleVoiceMembers(Guid channelId) =>
        _voice.SetVisibleVoiceMembers(
            channelId,
            _memberMap.Values.Where(member => member.VoiceChannelId == channelId).Select(member => member.Id));

    private void RefreshMemberCollections()
    {
        ReportVisibleVoiceMembers();
        UpdateVoiceAdmission();
        if (SelectedRoom is null)
        {
            VoiceMembers.Clear();
            OnlineMembers.Clear();
            HasVoiceMembers = false;
            HasOnlineMembers = false;
            return;
        }

        var voice = _memberMap.Values
            .Where(member => member.VoiceChannelId == SelectedRoom.Id)
            .OrderBy(member => member.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        var online = _memberMap.Values
            .Where(member => member.VoiceChannelId != SelectedRoom.Id)
            .OrderBy(member => member.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        VoiceMembers.Clear();
        foreach (var member in voice)
        {
            VoiceMembers.Add(member);
        }

        OnlineMembers.Clear();
        foreach (var member in online)
        {
            OnlineMembers.Add(member);
        }

        HasVoiceMembers = voice.Length > 0;
        HasOnlineMembers = online.Length > 0;
        VoiceSectionTitle = AppLocalization.Format(
            "IM VOICE · {0}",
            SelectedRoom.Name.ToUpperInvariant());
        UpdateMemberLabels();
    }

    private void UpdateMemberLabels()
    {
        OnlineCount = _memberMap.Count;
        OnlineCountLabel = OnlineCount == 1 ? "1 online" : $"{OnlineCount} online";
        ServerSubtitle = Rooms.Count == 1
            ? AppLocalization.Translate("1 Raum")
            : AppLocalization.Format("{0} Räume", Rooms.Count);
    }

    private void UpdateRoomVoiceCounts()
    {
        foreach (var room in Rooms)
        {
            room.VoiceCount = _memberMap.Values.Count(member => member.VoiceChannelId == room.Id);
        }
    }

    private IReadOnlyDictionary<Guid, string> RoomNames() =>
        _roomMap.Values.ToDictionary(room => room.Id, room => room.Name);

    /// <summary>
    /// The presence can arrive before the rooms (at sign-in): members in
    /// voice learn the name of their room once the room is known, and the
    /// new name of a renamed one.
    /// </summary>
    private void RefreshMemberVoiceRooms()
    {
        var names = RoomNames();
        foreach (var member in _memberMap.Values)
        {
            member.UpdateVoiceRoom(names);
        }
    }

    /// <summary>Day dividers and blocks of messages (<see cref="MessageGrouping"/>).</summary>
    private void UpdateDayDividers() => MessageGrouping.Apply(Messages, FormatDay);

    private static string FormatDay(DateTime date)
    {
        var today = DateTime.Today;
        if (date == today)
        {
            return AppLocalization.Translate("Heute");
        }

        if (date == today.AddDays(-1))
        {
            return AppLocalization.Translate("Gestern");
        }

        return date.ToString("dddd, d. MMMM yyyy", CultureInfo.CurrentCulture);
    }

    private RoomItemViewModel? _previousRoom;

    private string? CurrentDraftKey => IsWhisperActive
        ? SelectedWhisper is null ? null : $"whisper:{SelectedWhisper.Id:D}"
        : SelectedRoom is null ? null : $"room:{SelectedRoom.Id:D}";

    private string GetDraft(string? key) =>
        key is not null && _settingsStore.Current.Drafts.TryGetValue(SettingsKey(key), out var draft)
            ? draft
            : string.Empty;

    private void UpdateDraft(string value)
    {
        var key = CurrentDraftKey;
        if (key is null || IsEditing)
        {
            return;
        }

        var drafts = _settingsStore.Current.Drafts;
        key = SettingsKey(key);
        if (string.IsNullOrEmpty(value))
        {
            drafts.Remove(key);
        }
        else
        {
            drafts[key] = value;
        }
    }

    private void SaveDraftSnapshot()
    {
        try
        {
            _settingsStore.Save(_settingsStore.Current);
        }
        catch (Exception)
        {
        }
    }

    partial void OnSelectedRoomChanging(RoomItemViewModel? value) => SaveDraftSnapshot();

    partial void OnSelectedRoomChanged(RoomItemViewModel? value)
    {
        NotifyConversationProtection();
        _previousRoom?.IsActive = false;
        value?.IsActive = !IsWhisperActive;
        _previousRoom = value;
        if (!IsWhisperActive && !_openingRoom)
        {
            // Changed without OpenRoom (the voice room's name, a refreshed or
            // deleted room): files picked for the old room must not go out
            // with the next message here, and its screen share is not this
            // room's.
            DiscardPendingAttachments();
            if (IsScreenSharing && _screenShareChannelId != value?.Id)
            {
                _ = StopScreenShareAsync(stopServer: true, showToast: false);
            }

            if (value is not null)
            {
                _ = RefreshScreenShareAsync(value.Id);
            }
        }

        if (!IsWhisperActive)
        {
            _historyGeneration++;
            HasNewerMessages = false;
            ClearRoomMemberBanner();

            // The composer belongs to the conversation on screen. While a
            // whisper is open, the room selection can change in the
            // background (the room was deleted, access was removed); that
            // must not replace what the user is typing to their peer or put a
            // room draft one Enter away from the direct message.
            ResetComposerTargets();
            SetComposerText(GetDraft(value is null ? null : $"room:{value.Id:D}"));
        }

        RefreshMemberCollections();
        UpdateVoiceSelectionState();
        NotifySendState();

        if (!IsWhisperActive)
        {
            RefreshSelectedRoomHeader();
            if (value is not null)
                _ = LoadRoomAsync(value);
            else
                Messages.Clear();
        }
    }

    partial void OnConnectionBannerChanged(string? value) =>
        OnPropertyChanged(nameof(HasConnectionBanner));

    partial void OnIsScreenSharingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStopScreenShare));
        OnPropertyChanged(nameof(ScreenShareStatusText));
    }

    partial void OnIsScreenShareActiveChanged(bool value) =>
        OnPropertyChanged(nameof(CanViewScreenShare));

    partial void OnIsScreenShareOwnedByMeChanged(bool value)
    {
        OnPropertyChanged(nameof(CanViewScreenShare));
        OnPropertyChanged(nameof(ScreenShareStatusText));
    }

    partial void OnMessageInputChanged(string value)
    {
        UpdateDraft(value);
        NotifySendState();

        // Only the user typing counts: restoring a draft on a conversation
        // switch, clearing after a send or inserting a quote made others see
        // "… tippt" for someone who had only opened the room.
        if (_composerSetByApp || string.IsNullOrWhiteSpace(value) ||
            !IsConnected || (!IsWhisperActive && SelectedRoom is null) || IsEditing)
            return;

        var now = DateTimeOffset.UtcNow;
        if (now - _lastTypingSent < TimeSpan.FromSeconds(2.5))
            return;

        _lastTypingSent = now;
        // The conversation is taken here, on the UI thread; read inside the
        // task it could already be the next one.
        var whisperId = IsWhisperActive ? SelectedWhisper?.Id : null;
        var roomId = IsWhisperActive ? null : SelectedRoom?.Id;
        _ = Task.Run(async () =>
        {
            try
            {
                if (whisperId is { } whisper)
                    await _realtime.StartWhisperTypingAsync(whisper);
                else if (roomId is { } room)
                    await _realtime.StartTypingAsync(room);
            }
            catch (Exception)
            {
            }
        });
    }

    /// <summary>Sets the composer text on the app's behalf (not the user typing).</summary>
    private void SetComposerText(string text)
    {
        _composerSetByApp = true;
        try
        {
            MessageInput = text;
        }
        finally
        {
            _composerSetByApp = false;
        }
    }

    partial void OnIsConnectedChanged(bool value)
    {
        NotifySendState();
        NotifyVoiceCommands();
        OnPropertyChanged(nameof(CanRetryConnection));
    }

    partial void OnIsReconnectingChanged(bool value) => OnPropertyChanged(nameof(CanRetryConnection));

    /// <summary>The author shown in a room's preview line: "Du" for messages from this account.</summary>
    private string PreviewAuthor(Guid authorId, string authorName) =>
        authorId == _session.User?.Id ? AppLocalization.Translate("Du") : authorName;
}
