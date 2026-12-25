using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Shared.Contracts;

namespace Inferno.Client.ViewModels;

public partial class ShellViewModel
{
    private readonly Dictionary<string, DateTimeOffset> _desktopNotificationTimes = [];
    private bool _windowActive = true;

    /// <summary>The conversation on screen that got messages while the window was inactive.</summary>
    private string? _readWhenActive;

    private bool _unseenDividerPlaced;

    public event Action? NotificationActivated;

    /// <summary>
    /// Raised for desktop clients that render a custom quick-reply toast
    /// instead of a native OS notification. The handler owns the toast
    /// lifetime; no OS notification is shown when it is present.
    /// </summary>
    public event Action<NotificationItemViewModel>? QuickReplyNotificationRequested;

    /// <summary>
    /// The open conversation is on screen. On a phone it is not while the
    /// chat list or another tab shows: what arrives in it then counts as
    /// unread, as in an inactive window, until it is opened again.
    /// </summary>
    private bool _conversationOnScreen = true;

    /// <summary>What arrives in the open conversation is seen.</summary>
    private bool ConversationSeen => _windowActive && _conversationOnScreen;

    public void SetWindowActive(bool active)
    {
        if (_windowActive == active)
        {
            return;
        }

        _windowActive = active;
        if (!active)
        {
            _unseenDividerPlaced = false;
            return;
        }

        Dispatcher.UIThread.Post(MarkRememberedConversationRead);
    }

    /// <summary>
    /// The phone shows the open conversation, or leaves it for the list. Shown
    /// again, what it holds now is read.
    /// </summary>
    public void SetConversationOnScreen(bool onScreen)
    {
        if (_conversationOnScreen == onScreen)
        {
            return;
        }

        _conversationOnScreen = onScreen;
        if (!onScreen)
        {
            _unseenDividerPlaced = false;
            return;
        }

        if (_windowActive && !_detached && CurrentDraftKey is { } key)
        {
            _readWhenActive = null;
            MarkConversationRead(key, NewestShownSentAt(key));
            RefreshWhisperUnreadTotal();
        }
    }

    private void MarkRememberedConversationRead()
    {
        if (_readWhenActive is not { } key || _detached || !ConversationSeen)
        {
            return;
        }

        _readWhenActive = null;
        if (string.Equals(key, CurrentDraftKey, StringComparison.Ordinal))
        {
            MarkConversationRead(key, NewestShownSentAt(key));
            RefreshWhisperUnreadTotal();
        }
    }

    /// <summary>
    /// Puts the "new messages" divider above the first message that arrived
    /// while the window was inactive.
    /// </summary>
    private void MarkFirstUnseen(MessageViewModel message)
    {
        if (_unseenDividerPlaced)
        {
            return;
        }

        foreach (var existing in Messages)
        {
            existing.ShowUnreadDivider = false;
        }

        message.ShowUnreadDivider = true;
        _unseenDividerPlaced = true;
    }

    private void MaybeNotifyRoomMessage(MessageDto message, RoomItemViewModel? room, MessageViewModel viewModel)
    {
        if (_settingsStore.Current.DoNotDisturb)
        {
            return;
        }

        if (message.AuthorId == _session.User?.Id ||
            IsRoomMuted(message.ChannelId) ||
            !TryConsumeNotification($"room:{message.ChannelId}"))
        {
            return;
        }

        if (_windowActive)
        {
            if (_settingsStore.Current.MessageSoundsEnabled)
            {
                _ = _notifications.PlayMessageSoundAsync();
            }

            return;
        }

        var roomName = room?.Name ?? AppLocalization.Translate("Raum");
        var body = BuildNotificationBody(
            message.Content,
            MessageEncryption.IsClaimed(message.EncryptedContent),
            message.Attachments?.Count ?? 0);
        var title = $"#{roomName} · {message.AuthorName}";
        var target = $"room:{message.ChannelId:D}";
        var notification = AddNotification(title, body, target, viewModel);
        ShowDesktopNotification(
            notification,
            title,
            body,
            target,
            new NotificationReplyContext(target, message.Id, false, null, room?.IsPrivate ?? false));
    }

    private void MaybeNotifyWhisperMessage(WhisperMessageDto message, MessageViewModel viewModel)
    {
        if (_settingsStore.Current.DoNotDisturb)
        {
            return;
        }

        if (message.AuthorId == _session.User?.Id ||
            IsWhisperMuted(message.ConversationId) ||
            !TryConsumeNotification($"whisper:{message.ConversationId}"))
        {
            return;
        }

        if (_windowActive)
        {
            if (_settingsStore.Current.MessageSoundsEnabled)
            {
                _ = _notifications.PlayMessageSoundAsync();
            }

            return;
        }

        var body = BuildNotificationBody(
            string.Empty,
            encrypted: true,
            message.Attachments?.Count ?? 0);
        var title = $"{AppLocalization.Translate("Flüstern")} · {message.AuthorName}";
        var target = $"whisper:{message.ConversationId:D}";
        var whisper = _whisperMap.GetValueOrDefault(message.ConversationId);
        var notification = AddNotification(title, body, target, viewModel);
        ShowDesktopNotification(
            notification,
            title,
            body,
            target,
            new NotificationReplyContext(target, message.Id, true, whisper?.OtherUserId, false));
    }

    private NotificationItemViewModel AddNotification(
        string title,
        string body,
        string target,
        MessageViewModel message)
    {
        var item = new NotificationItemViewModel(
            title,
            body,
            DateTimeOffset.Now.ToString("HH:mm"),
            target,
            new RelayCommand(() => OpenNotification(target)),
            new RelayCommand(() => ReplyToNotification(target, message)),
            message.Id,
            message.AuthorAccent);
        Notifications.Insert(0, item);
        while (Notifications.Count > 50)
        {
            Notifications.RemoveAt(Notifications.Count - 1);
        }

        return item;
    }

    private void ShowDesktopNotification(
        NotificationItemViewModel notification,
        string title,
        string body,
        string target,
        NotificationReplyContext replyContext)
    {
        var settings = _settingsStore.Current;
        if (settings.DoNotDisturb ||
            !settings.DesktopNotificationsEnabled ||
            settings.NotificationDisplaySeconds <= 0)
        {
            return;
        }

        if (QuickReplyNotificationRequested is { } handler)
        {
            try
            {
                _ = _notifications.PlayNotificationSoundAsync();
                handler(notification);
                return;
            }
            catch (Exception exception)
            {
                ClientLog.Warning(exception, "The quick-reply toast failed; falling back to an OS notification.");
            }
        }

        if (_notifications.IsSupported)
        {
            _ = _notifications.ShowAsync(title, body, target, replyContext);
        }
    }

    /// <summary>
    /// Sends an inline notification reply through the same realtime and E2EE
    /// path as the composer. Returns null on success, otherwise a
    /// user-presentable error.
    /// </summary>
    public async Task<string?> SendQuickReplyAsync(NotificationItemViewModel notification, string rawText)
    {
        if (!IsConnected)
        {
            return AppLocalization.Translate("Nicht mit dem Server verbunden.");
        }

        var text = rawText.Trim();
        if (text.Length == 0)
        {
            return AppLocalization.Translate("Bitte eine Antwort eingeben.");
        }

        if (text.Length > _session.Limits.MessageMaxLength)
        {
            return AppLocalization.Format(
                "Die Nachricht darf höchstens {0} Zeichen enthalten.",
                _session.Limits.MessageMaxLength);
        }

        var (targetId, isWhisper) = ParseNotificationTarget(notification.Target);
        if (targetId == Guid.Empty)
        {
            return AppLocalization.Translate("Das Ziel der Benachrichtigung ist nicht mehr verfügbar.");
        }

        try
        {
            var nonce = ClientNonce.Create();
            string? encryptedContent = null;
            if (isWhisper)
            {
                if (!_whisperMap.TryGetValue(targetId, out var whisper))
                {
                    return AppLocalization.Translate("Das Flüstern ist nicht mehr verfügbar.");
                }

                encryptedContent = await _e2ee.EncryptWhisperAsync(
                    whisper.Id,
                    whisper.OtherUserId,
                    text,
                    nonce);

                await _realtime.SendWhisperAsync(
                    whisper.Id,
                    string.Empty,
                    nonce,
                    null,
                    encryptedContent,
                    notification.MessageId == Guid.Empty ? null : notification.MessageId);
            }
            else
            {
                if (!_roomMap.TryGetValue(targetId, out var room))
                {
                    return AppLocalization.Translate("Der Raum ist nicht mehr verfügbar.");
                }

                if (room.IsPrivate)
                {
                    encryptedContent = await _e2ee.EncryptRoomMessageAsync(
                        room.Id,
                        text,
                        nonce);
                }

                await _realtime.SendMessageAsync(
                    room.Id,
                    encryptedContent is null ? text : string.Empty,
                    nonce,
                    null,
                    encryptedContent,
                    notification.MessageId == Guid.Empty ? null : notification.MessageId);
            }

            return null;
        }
        catch (Exception exception)
        {
            return ErrorMessages.For(exception);
        }
    }

    private void OpenNotification(string target)
    {
        var item = Notifications.FirstOrDefault(notification => notification.Target == target);
        var (targetId, isWhisper) = ParseNotificationTarget(target);
        if (targetId == Guid.Empty)
        {
            return;
        }

        _dialogs.ActivateOwner();
        if (isWhisper)
        {
            if (_whisperMap.TryGetValue(targetId, out var whisper))
            {
                SelectWhisper(whisper);
            }
        }
        else if (_roomMap.TryGetValue(targetId, out var room))
        {
            OpenRoom(room);
        }

        if (item is not null)
        {
            Notifications.Remove(item);
        }

        NotificationActivated?.Invoke();
    }

    private void ReplyToNotification(string target, MessageViewModel message)
    {
        OpenNotification(target);
        Dispatcher.UIThread.Post(() => BeginReply(message), DispatcherPriority.Background);
    }

    [RelayCommand]
    private void ClearNotifications() => Notifications.Clear();

    private static (Guid TargetId, bool IsWhisper) ParseNotificationTarget(string target)
    {
        if (target.StartsWith("room:", StringComparison.Ordinal) &&
            Guid.TryParse(target[5..], out var roomId))
        {
            return (roomId, false);
        }
        if (target.StartsWith("whisper:", StringComparison.Ordinal) &&
            Guid.TryParse(target[8..], out var whisperId))
        {
            return (whisperId, true);
        }
        return (Guid.Empty, false);
    }

    // A conversation a notification asked for before the lists had loaded
    // (a tap that started the app). Opened once they are in.
    private string? _pendingActivationTarget;

    private void OnNotificationActionActivated(string target)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!TryOpenNotificationTarget(target))
            {
                _pendingActivationTarget = target;
            }
        });
    }

    /// <summary>Opens what a notification asked for once the lists are loaded.</summary>
    private void OpenPendingNotificationTarget()
    {
        if (_pendingActivationTarget is { } target && TryOpenNotificationTarget(target))
        {
            _pendingActivationTarget = null;
        }
    }

    private bool TryOpenNotificationTarget(string target)
    {
        if (target.StartsWith("room:", StringComparison.Ordinal) &&
            Guid.TryParse(target[5..], out var roomId) &&
            _roomMap.TryGetValue(roomId, out var room))
        {
            _dialogs.ActivateOwner();
            OpenRoom(room);
            return true;
        }

        if (target.StartsWith("whisper:", StringComparison.Ordinal) &&
            Guid.TryParse(target[8..], out var whisperId) &&
            _whisperMap.TryGetValue(whisperId, out var whisper))
        {
            _dialogs.ActivateOwner();
            SelectWhisper(whisper);
            return true;
        }

        return false;
    }

    private bool TryConsumeNotification(string key)
    {
        var now = DateTimeOffset.UtcNow;
        if (_desktopNotificationTimes.TryGetValue(key, out var last) &&
            now - last < TimeSpan.FromSeconds(3))
        {
            return false;
        }

        _desktopNotificationTimes[key] = now;
        if (_desktopNotificationTimes.Count > 64)
        {
            foreach (var stale in _desktopNotificationTimes
                         .Where(pair => now - pair.Value > TimeSpan.FromMinutes(10))
                         .Select(pair => pair.Key)
                         .ToArray())
            {
                _desktopNotificationTimes.Remove(stale);
            }
        }

        return true;
    }

    private static string BuildNotificationBody(string content, bool encrypted, int attachmentCount)
    {
        if (encrypted)
        {
            return AppLocalization.Translate("Neue Ende-zu-Ende-verschlüsselte Nachricht.");
        }

        if (attachmentCount > 0 && string.IsNullOrWhiteSpace(content))
        {
            return AppLocalization.Translate("Datei geteilt.");
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return AppLocalization.Translate("Neue Nachricht.");
        }

        return content;
    }
}
