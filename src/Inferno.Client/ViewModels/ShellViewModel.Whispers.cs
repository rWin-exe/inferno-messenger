using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.Client.ViewModels;

public partial class ShellViewModel
{
    private readonly Dictionary<Guid, WhisperItemViewModel> _whisperMap = [];
    private readonly Dictionary<Guid, ContactItemViewModel> _contactMap = [];
    private CancellationTokenSource? _whisperHistoryCts;
    private (string DisplayName, DateTimeOffset ExpiresAt)? _whisperTyping;

    [ObservableProperty]
    public partial ObservableCollection<WhisperItemViewModel> Whispers { get; set; } = [];

    [ObservableProperty]
    public partial ObservableCollection<ContactItemViewModel> Contacts { get; set; } = [];

    [ObservableProperty]
    public partial WhisperItemViewModel? SelectedWhisper { get; set; }

    [ObservableProperty]
    public partial bool IsWhisperActive { get; set; }

    [ObservableProperty]
    public partial bool IsWhisperListMode { get; set; }

    [ObservableProperty]
    public partial string ActivePeerDisplayName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ActivePeerAccent { get; set; } = "#F2A65A";

    [ObservableProperty]
    public partial string ActivePeerSubtitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ComposerPlaceholder { get; set; } = AppLocalization.Translate("Nachricht schreiben …");

    [ObservableProperty]
    public partial int WhisperUnreadTotal { get; set; }

    [ObservableProperty]
    public partial bool CanModerate { get; set; }

    [ObservableProperty]
    public partial bool HasContacts { get; set; }

    [ObservableProperty]
    public partial string WhisperSafetyNumber { get; set; } = string.Empty;

    public bool IsRoomListMode => !IsWhisperListMode;
    public bool HasWhisperUnread => WhisperUnreadTotal > 0;
    public string WhisperUnreadBadge => UnreadCounts.Format(WhisperUnreadTotal);
    public bool HasWhispers => Whispers.Count > 0;
    public bool HasWhisperSafetyNumber => !string.IsNullOrWhiteSpace(WhisperSafetyNumber);

    /// <summary>
    /// Shown while an account has a device this client has not accepted:
    /// nothing is encrypted to it and nothing it signed is shown until the
    /// user confirms the change.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasKeyChangeNotice))]
    public partial string KeyChangeNotice { get; set; } = string.Empty;

    public bool HasKeyChangeNotice => !string.IsNullOrEmpty(KeyChangeNotice);

    private void OnDeviceKeyChangesPending() => Dispatcher.UIThread.Post(RefreshKeyChangeNotice);

    private void RefreshKeyChangeNotice()
    {
        if (_detached)
        {
            return;
        }

        var pending = _e2ee.PendingDeviceChanges;
        KeyChangeNotice = pending.Count == 0
            ? string.Empty
            : AppLocalization.Format(
                "Neue Sicherheitsnummer bei {0}. Vergleiche sie, bevor du die Änderung bestätigst.",
                string.Join(", ", pending.Select(DescribeAccount).Order(StringComparer.CurrentCultureIgnoreCase)));

        // The open whisper's lock flyout says whether its number waits for this.
        RefreshWhisperVerification();
    }

    private string DescribeAccount(Guid userId)
    {
        if (userId == _session.User?.Id)
        {
            return AppLocalization.Translate("deinem Konto");
        }

        return _memberMap.TryGetValue(userId, out var member)
            ? member.DisplayName
            : Whispers.FirstOrDefault(whisper => whisper.OtherUserId == userId)?.DisplayName
              ?? AppLocalization.Translate("einem Mitglied");
    }

    [RelayCommand]
    private void ConfirmKeyChange()
    {
        var accepted = _e2ee.AcceptPendingDeviceChanges();
        RefreshKeyChangeNotice();
        if (!accepted)
        {
            return;
        }

        // What the devices sent in the meantime can be read now.
        ReloadOpenConversation();
        if (IsWhisperActive && SelectedWhisper is { } whisper)
        {
            _ = UpdateWhisperSafetyNumberAsync(whisper);
        }
    }
    public string WhisperListLabel => WhisperUnreadTotal > 0
        ? $"{AppLocalization.Translate("Flüstern")} · {WhisperUnreadBadge}"
        : AppLocalization.Translate("Flüstern");

    [RelayCommand]
    private void ShowRooms() => IsWhisperListMode = false;

    [RelayCommand]
    private void CloseWhisper()
    {
        var room = SelectedRoom;
        SelectedWhisper = null;
        if (room is not null)
        {
            OpenRoom(room);
        }
    }

    [RelayCommand]
    private void ShowWhispers()
    {
        IsWhisperListMode = true;
        if (Whispers.Count == 0)
        {
            _ = LoadWhispersAsync();
        }
    }

    private async Task LoadWhispersAsync()
    {
        try
        {
            var conversations = await _api.GetWhispersAsync();
            var seen = new HashSet<Guid>();

            foreach (var conversation in conversations)
            {
                seen.Add(conversation.Id);
                if (_whisperMap.TryGetValue(conversation.Id, out var existing))
                {
                    existing.Apply(conversation);
                    RememberTimer(conversation.Id, conversation.Timer);
                }
                else
                {
                    var item = new WhisperItemViewModel(conversation, new RelayCommand(() => { }));
                    RememberTimer(conversation.Id, conversation.Timer);
                    ConfigureWhisperCommands(item);
                    item.SelectCommand = new RelayCommand(() => SelectWhisper(item));
                    _whisperMap[conversation.Id] = item;
                    Whispers.Add(item);
                }
            }

            foreach (var staleId in _whisperMap.Keys.Where(id => !seen.Contains(id)).ToArray())
            {
                var stale = _whisperMap[staleId];
                _whisperMap.Remove(staleId);
                Whispers.Remove(stale);
            }

            if (SelectedWhisper is not null && !_whisperMap.ContainsKey(SelectedWhisper.Id))
            {
                SelectedWhisper = null;
            }

            if (ConversationSeen && IsWhisperActive && SelectedWhisper is { } shown && shown.UnreadCount != 0)
            {
                shown.MarkRead(shown.LastReadAt);
            }

            SortWhispers();
            OnPropertyChanged(nameof(HasWhispers));
            ApplyPresenceToConversations();
            _ = ShowLastWhisperMessagesAsync(conversations);
            RefreshWhisperUnreadTotal();
            OpenPendingNotificationTarget();
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    private async Task LoadContactsAsync()
    {
        try
        {
            var contacts = await _api.GetContactsAsync();
            _contactMap.Clear();
            Contacts.Clear();

            foreach (var contact in contacts)
            {
                var item = CreateContactViewModel(contact);
                _contactMap[item.UserId] = item;
                Contacts.Add(item);
            }

            foreach (var member in _memberMap.Values)
            {
                member.IsContact = _contactMap.ContainsKey(member.Id);
            }

            HasContacts = Contacts.Count > 0;
            ApplyPresenceToConversations();
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    private ContactItemViewModel CreateContactViewModel(ContactDto contact)
    {
        var item = new ContactItemViewModel(
            contact,
            new AsyncRelayCommand(() => OpenWhisperAsync(contact.User.Id)),
            new AsyncRelayCommand(() => RemoveContactAsync(contact.User.Id)));
        item.Verification = _e2ee.VerificationOf(item.UserId);
        return item;
    }

    private void RefreshWhisperUnreadTotal()
    {
        WhisperUnreadTotal = Whispers.Sum(whisper => whisper.UnreadCount);
        OnPropertyChanged(nameof(HasWhisperUnread));
        OnPropertyChanged(nameof(WhisperUnreadBadge));
        OnPropertyChanged(nameof(WhisperListLabel));
    }

    private void ConfigureWhisperCommands(WhisperItemViewModel whisper)
    {
        whisper.ToggleMuteCommand = new RelayCommand(() => ToggleWhisperMute(whisper));
        whisper.ToggleFavoriteCommand = new RelayCommand(() => ToggleWhisperFavorite(whisper));
        whisper.MarkReadCommand = new RelayCommand(() => MarkWhisperRead(whisper));
        whisper.IsMuted = IsWhisperMuted(whisper.Id);
        whisper.IsFavorite = IsWhisperFavorite(whisper.Id);
        whisper.Verification = _e2ee.VerificationOf(whisper.OtherUserId);
    }

    private void MarkWhisperRead(WhisperItemViewModel whisper)
    {
        MarkConversationRead($"whisper:{whisper.Id:D}", whisper.NewestMessageAt);
        RefreshWhisperUnreadTotal();
    }

    private bool IsWhisperMuted(Guid id) =>
        _settingsStore.Current.MutedWhisperIds.Contains(id.ToString("D"));

    private bool IsWhisperFavorite(Guid id) =>
        _settingsStore.Current.FavoriteWhisperIds.Contains(id.ToString("D"));

    private void ToggleWhisperMute(WhisperItemViewModel whisper)
    {
        var settings = _settingsStore.Current;
        var id = whisper.Id.ToString("D");
        if (settings.MutedWhisperIds.Contains(id))
        {
            settings.MutedWhisperIds.Remove(id);
        }
        else
        {
            settings.MutedWhisperIds.Add(id);
        }

        whisper.IsMuted = settings.MutedWhisperIds.Contains(id);
        _settingsStore.Save(settings);
    }

    private void ToggleWhisperFavorite(WhisperItemViewModel whisper)
    {
        var settings = _settingsStore.Current;
        var id = whisper.Id.ToString("D");
        if (settings.FavoriteWhisperIds.Contains(id))
        {
            settings.FavoriteWhisperIds.Remove(id);
        }
        else
        {
            settings.FavoriteWhisperIds.Add(id);
        }

        whisper.IsFavorite = settings.FavoriteWhisperIds.Contains(id);
        SortWhispers();
        _settingsStore.Save(settings);
    }

    /// <summary>
    /// Favorites first, then the conversation with the newest message. Moves
    /// items in place, so that the open conversation stays selected.
    /// </summary>
    private void SortWhispers()
    {
        var sorted = Whispers
            .OrderByDescending(item => item.IsFavorite)
            .ThenByDescending(item => item.NewestMessageAt ?? item.CreatedAt)
            .ToArray();
        for (var target = 0; target < sorted.Length; target++)
        {
            var current = Whispers.IndexOf(sorted[target]);
            if (current != target)
            {
                Whispers.Move(current, target);
            }
        }
    }

    private void SelectWhisper(WhisperItemViewModel? whisper)
    {
        SaveDraftSnapshot();
        if (whisper is null)
        {
            SelectedWhisper = null;
            return;
        }

        if (SelectedWhisper == whisper)
        {
            IsWhisperListMode = true;
            return;
        }

        IsWhisperListMode = true;
        SelectedWhisper = whisper;
    }

    private async Task OpenWhisperAsync(Guid otherUserId)
    {
        try
        {
            var conversation = await _api.GetOrCreateWhisperAsync(otherUserId);
            if (!_whisperMap.TryGetValue(conversation.Id, out var item))
            {
                item = new WhisperItemViewModel(conversation, new RelayCommand(() => { }));
                RememberTimer(conversation.Id, conversation.Timer);
                ConfigureWhisperCommands(item);
                item.SelectCommand = new RelayCommand(() => SelectWhisper(item));
                _whisperMap[conversation.Id] = item;
                Whispers.Insert(0, item);
                OnPropertyChanged(nameof(HasWhispers));
            }
            else
            {
                item.Apply(conversation);
                RememberTimer(conversation.Id, conversation.Timer);
            }

            _ = ShowLastWhisperMessagesAsync([conversation]);
            SelectWhisper(item);
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    private async Task StartWhisperWithMemberAsync(MemberViewModel member) =>
        await OpenWhisperAsync(member.Id);

    private async Task ToggleContactAsync(MemberViewModel member)
    {
        try
        {
            if (_contactMap.ContainsKey(member.Id))
            {
                await RemoveContactAsync(member.Id);
                return;
            }

            var contact = await _api.AddContactAsync(member.Id);
            var item = CreateContactViewModel(contact);
            _contactMap[item.UserId] = item;
            Contacts.Add(item);
            HasContacts = true;
            member.IsContact = true;
            ShowToast(AppLocalization.Format("{0} wurde zu deinen Kontakten hinzugefügt.", member.DisplayName));
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    private async Task RemoveContactAsync(Guid userId)
    {
        try
        {
            await _api.RemoveContactAsync(userId);
            if (_contactMap.Remove(userId, out var item))
            {
                Contacts.Remove(item);
            }

            if (_memberMap.TryGetValue(userId, out var member))
            {
                member.IsContact = false;
            }

            HasContacts = Contacts.Count > 0;
            ShowToast("Kontakt entfernt.");
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    private MemberViewModel CreateMemberViewModel(Guid userId)
    {
        var member = new MemberViewModel(userId);
        member.StartWhisperCommand = new AsyncRelayCommand(() => StartWhisperWithMemberAsync(member));
        member.ToggleContactCommand = new AsyncRelayCommand(() => ToggleContactAsync(member));
        member.IsContact = _contactMap.ContainsKey(userId);
        member.Verification = _e2ee.VerificationOf(userId);
        member.Volume = _userVolumes.GetValueOrDefault(userId, 1.0);
        member.VolumeChanged = (id, volume) =>
        {
            _userVolumes[id] = volume;
            _voice.SetUserVolume(id, volume);
        };
        return member;
    }

    private void ApplyPresenceToConversations()
    {
        foreach (var whisper in _whisperMap.Values)
        {
            _memberMap.TryGetValue(whisper.OtherUserId, out var member);
            whisper.ApplyPresence(member is null ? null : ToPresence(member));
        }

        foreach (var contact in _contactMap.Values)
        {
            _memberMap.TryGetValue(contact.UserId, out var member);
            contact.ApplyPresence(member is null ? null : ToPresence(member));
        }

        if (SelectedWhisper is not null)
        {
            UpdateWhisperHeader();
        }
    }

    private static PresenceUserDto? ToPresence(MemberViewModel member) => new(
        member.Id,
        member.Username,
        member.DisplayName,
        member.Role,
        member.Accent,
        member.Status,
        member.VoiceChannelId,
        member.SelfMuted,
        member.SelfDeafened,
        member.VoiceKeyMissing,
        DateTimeOffset.Now);

    private void UpdateWhisperHeader()
    {
        if (SelectedWhisper is null)
        {
            return;
        }

        ActivePeerDisplayName = SelectedWhisper.DisplayName;
        ActivePeerAccent = SelectedWhisper.Accent;
        ActivePeerSubtitle = SelectedWhisper.IsOnline
            ? string.IsNullOrWhiteSpace(SelectedWhisper.Status) ? "Online" : SelectedWhisper.Status
            : "Offline";
        RoomTitle = SelectedWhisper.DisplayName;
        RoomTopic = $"{AppLocalization.Translate("Flüstern")} · @{SelectedWhisper.Username} · {ActivePeerSubtitle}";
        ComposerPlaceholder = AppLocalization.Format("Nachricht an {0}…", SelectedWhisper.DisplayName);
    }

    private async Task UpdateWhisperSafetyNumberAsync(WhisperItemViewModel whisper)
    {
        try
        {
            var number = await _e2ee.GetSafetyNumberAsync(whisper.OtherUserId);
            if (SelectedWhisper?.Id != whisper.Id)
            {
                return;
            }

            WhisperSafetyNumber = number ?? string.Empty;
            OnPropertyChanged(nameof(HasWhisperSafetyNumber));
        }
        catch (Exception)
        {
            if (SelectedWhisper?.Id == whisper.Id)
            {
                WhisperSafetyNumber = string.Empty;
            }
        }
    }

    [RelayCommand]
    private async Task CopyWhisperSafetyNumberAsync()
    {
        if (string.IsNullOrWhiteSpace(WhisperSafetyNumber))
        {
            return;
        }

        if (await _clipboard.SetTextAsync(WhisperSafetyNumber))
        {
            ShowToast("Sicherheitsnummer kopiert.");
        }
        else
        {
            ShowToast("Sicherheitsnummer konnte nicht kopiert werden.", error: true);
        }
    }

    private async Task LoadWhisperAsync(WhisperItemViewModel whisper)
    {
        _whisperHistoryCts?.Cancel();
        _whisperHistoryCts?.Dispose();
        var cts = new CancellationTokenSource();
        _whisperHistoryCts = cts;

        var readKey = $"whisper:{whisper.Id:D}";
        bool BelongsHere(MessageViewModel existing) => existing.WhisperConversationId == whisper.Id;
        bool StillShown() => IsWhisperActive && SelectedWhisper?.Id == whisper.Id;
        var shownBeforeLoad = Messages.Where(BelongsHere).Select(message => message.Id).ToHashSet();
        var lastRead = LatestRead(whisper.LastReadAt, GetLastRead(readKey));
        if (ConversationSeen)
        {
            whisper.MarkRead();
            RefreshWhisperUnreadTotal();
        }

        // See LoadRoomAsync: no foreign conversation under this header while
        // the page loads.
        ShowOnlyLocalMessagesIfForeign(BelongsHere, readKey, StillShown);
        IsLoadingMessages = true;
        IsChatEmpty = false;
        _ = LoadTimerLinesAsync(whisper.Id, isWhisper: true);

        try
        {
            var page = await _api.GetWhisperMessagesAsync(
                whisper.Id,
                limit: _session.Limits.MessagePageSize,
                cancellationToken: cts.Token);
            if (cts.IsCancellationRequested || !StillShown())
            {
                return;
            }

            var loaded = new List<MessageViewModel>(page.Messages.Count);
            await _e2ee.PrepareSenderKeysAsync(page.Messages);
            foreach (var message in page.Messages)
            {
                if (_deletedWhileArriving.Consume(message.Id))
                {
                    continue;
                }

                loaded.Add(await CreateWhisperMessageViewModelAsync(message));
            }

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
            var lastMessage = HistoryMerge.NewestConfirmed(Messages);
            if (lastMessage is not null)
            {
                whisper.UpdatePreview(lastMessage.Content, lastMessage.SentAt, lastMessage.ExpiresAt, lastMessage.IsOwn);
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

    private async Task<MessageViewModel> CreateWhisperMessageViewModelAsync(WhisperMessageDto message)
    {
        var decrypted = await DecryptWhisperAsync(message);
        var replayed = decrypted is not null &&
                       _e2ee.IsReplayedEnvelope($"whisper:{message.ConversationId:D}", message.AuthorId, decrypted, message.Id);
        var note = replayed ? string.Empty : E2eeService.IntegrityNote(decrypted, message.Attachments, message.SentAt);
        var text = replayed
            ? AppLocalization.Translate(E2eeService.ReplayedMessageText)
            : decrypted?.Text ?? AppLocalization.Translate("Nachricht kann nicht entschlüsselt werden.");
        message = message with { Attachments = replayed ? [] : E2eeService.AttachmentsOf(decrypted, message.Attachments) };
        var viewModel = CreateWhisperMessageViewModel(message, text);
        viewModel.IntegrityNote = note;
        if (!replayed)
        {
            viewModel.SignedPayload = decrypted;
            await ApplySealedReactionsAsync(viewModel, message.EncryptedReactions);
        }

        return ApplyPendingEdit(viewModel);
    }

    /// <summary>
    /// Only one of the two participants can have written a whisper; the keys
    /// of anyone else the server names are not asked for at all.
    /// </summary>
    private async Task<E2eeWhisperPayload?> DecryptWhisperAsync(WhisperMessageDto message)
    {
        var whisper = _whisperMap.GetValueOrDefault(message.ConversationId);
        return ConversationGuards.IsWhisperParticipant(message.AuthorId, _session.User?.Id, whisper?.OtherUserId)
            ? await _e2ee.TryDecryptWhisperAsync(
                message.ConversationId,
                message.AuthorId,
                message.EncryptedContent,
                message.ClientNonce,
                message.SentAt,
                message.Attachments)
            : null;
    }

    /// <summary>
    /// The preview in the list is what the newest message says, decrypted
    /// here: the server only knows when it came. The keys for all of them
    /// are fetched in one request.
    /// </summary>
    private async Task ShowLastWhisperMessagesAsync(IReadOnlyList<WhisperConversationDto> conversations)
    {
        var newest = conversations.Select(conversation => conversation.LastMessage).OfType<WhisperMessageDto>().ToArray();
        if (newest.Length == 0)
        {
            return;
        }

        try
        {
            await _e2ee.PrepareSenderKeysAsync(newest);
            foreach (var message in newest)
            {
                if (!_whisperMap.TryGetValue(message.ConversationId, out var whisper) ||
                    (whisper.NewestMessageAt is { } shown && shown > message.SentAt))
                {
                    continue;
                }

                var text = (await DecryptWhisperAsync(message))?.Text
                           ?? AppLocalization.Translate("Nachricht kann nicht entschlüsselt werden.");
                whisper.UpdatePreview(text, message.SentAt, message.ExpiresAt, message.AuthorId == _session.User?.Id);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ClientLog.Warning(exception, "Could not show the newest whisper messages.");
        }
    }

    private MessageViewModel CreateWhisperMessageViewModel(WhisperMessageDto message, string text)
    {
        var viewModel = new MessageViewModel(
            message,
            text,
            _session.User?.Id ?? Guid.Empty,
            CanModerate,
            message.ClientNonce,
            DownloadAttachmentAsync,
            PreviewAttachmentAsync);
        AttachMessageCommands(viewModel);
        viewModel.ApplyReactions(message.Reactions, emoji => ToggleReactionAsync(viewModel, emoji));
        return viewModel;
    }

    private async Task SendWhisperAsync(string text)
    {
        if (SelectedWhisper is null || !IsConnected)
        {
            return;
        }

        var whisper = SelectedWhisper;
        var replyTo = _replyTarget;
        var attachments = PendingAttachments.ToArray();
        if (text.Length == 0 && attachments.Length == 0)
        {
            return;
        }

        var fileInfos = attachments
            .Select(attachment => _e2ee.GetAttachment(attachment.Id)?.Info)
            .Where(info => info is not null)
            .Cast<E2eeFileInfo>()
            .ToArray();
        if (fileInfos.Length != attachments.Length)
        {
            ShowToast("Mindestens ein Anhang wurde unverschlüsselt hochgeladen. Entferne ihn und hänge ihn erneut an.", error: true);
            return;
        }

        // A whisper is always end-to-end encrypted. If it cannot be (the
        // contact has no device yet, the devices changed), it is not sent:
        // there is no falling back to plaintext.
        var nonce = ClientNonce.Create();
        string encryptedContent;
        try
        {
            encryptedContent = await _e2ee.EncryptWhisperAsync(
                whisper.Id,
                whisper.OtherUserId,
                text,
                nonce,
                fileInfos.Length == 0 ? null : fileInfos);
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
            return;
        }

        var pending = CreatePendingWhisperMessage(
            whisper.Id,
            text,
            nonce,
            attachments,
            replyTo);
        ShowOutgoingMessage($"whisper:{whisper.Id:D}", pending, attachments);
        IsSending = true;
        NotifySendState();

        try
        {
            await _realtime.SendWhisperAsync(
                whisper.Id,
                string.Empty,
                nonce,
                attachments.Select(attachment => attachment.Id).ToArray(),
                encryptedContent,
                replyTo?.Id);
        }
        catch (Exception exception)
        {
            MarkSendFailed(pending, exception);
        }
        finally
        {
            IsSending = false;
            NotifySendState();
        }
    }

    private MessageViewModel CreatePendingWhisperMessage(
        Guid conversationId,
        string text,
        string nonce,
        IReadOnlyList<AttachmentViewModel> attachments,
        MessageViewModel? replyTo)
    {
        var user = _session.User;
        var dto = new WhisperMessageDto(
            Guid.NewGuid(),
            conversationId,
            user?.Id ?? Guid.Empty,
            user?.DisplayName ?? "Ich",
            user?.Accent ?? "#F2A65A",
            user?.Role ?? InfernoRoles.Member,
            string.Empty,
            DateTimeOffset.UtcNow,
            null,
            nonce,
            attachments.Count == 0 ? null : attachments.Select(attachment => attachment.ToDto()).ToArray(),
            ReplyToMessageId: replyTo?.Id);
        var viewModel = new MessageViewModel(
            dto,
            text,
            user?.Id ?? Guid.Empty,
            CanModerate,
            nonce,
            DownloadAttachmentAsync,
            PreviewAttachmentAsync)
        {
            IsPending = true
        };
        AttachMessageCommands(viewModel);
        viewModel.SetReplyPreview(replyTo);
        viewModel.RetryCommand = new AsyncRelayCommand(() => RetryWhisperAsync(viewModel));
        viewModel.DiscardCommand = new RelayCommand(() => DiscardFailedMessage($"whisper:{conversationId:D}", viewModel));
        return viewModel;
    }

    private async Task RetryWhisperAsync(MessageViewModel message)
    {
        if (message.IsPending || message.WhisperConversationId is null)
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
                var whisper = _whisperMap.GetValueOrDefault(message.WhisperConversationId.Value);
                if (whisper is null)
                {
                    throw new E2eeException("Der Schlüssel des Kontakts ist nicht verfügbar.");
                }

                encryptedContent = await _e2ee.EncryptWhisperAsync(
                    message.WhisperConversationId.Value,
                    whisper.OtherUserId,
                    message.Content,
                    nonce,
                    fileInfos.Length == 0 ? null : fileInfos);
            }

            await _realtime.SendWhisperAsync(
                message.WhisperConversationId.Value,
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

    private async Task LoadOlderWhispersAsync()
    {
        if (SelectedWhisper is null || !HasMoreMessages || IsLoadingMessages || OldestStoredMessage() is not { } oldest)
        {
            return;
        }

        var generation = _historyGeneration;
        IsLoadingMessages = true;
        try
        {
            var page = await _api.GetWhisperMessagesAsync(
                SelectedWhisper.Id,
                oldest.SentAt,
                _session.Limits.MessagePageSize,
                beforeId: oldest.Id);
            var shown = Messages.Select(message => message.Id).ToHashSet();
            var older = new List<MessageViewModel>(page.Messages.Count);
            await _e2ee.PrepareSenderKeysAsync(page.Messages);
            foreach (var message in page.Messages)
            {
                if (_deletedWhileArriving.Consume(message.Id) || shown.Contains(message.Id))
                {
                    continue;
                }

                older.Add(await CreateWhisperMessageViewModelAsync(message));
            }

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
            // A reload meanwhile owns the flag now (as for rooms).
            if (generation == _historyGeneration)
            {
                IsLoadingMessages = false;
            }
        }
    }

    private void OnWhisperStarted(WhisperConversationDto conversation)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_whisperMap.TryGetValue(conversation.Id, out var existing))
            {
                existing.Apply(conversation);
                RememberTimer(conversation.Id, conversation.Timer);
            }
            else
            {
                var item = new WhisperItemViewModel(conversation, new RelayCommand(() => { }));
                RememberTimer(conversation.Id, conversation.Timer);
                ConfigureWhisperCommands(item);
                item.SelectCommand = new RelayCommand(() => SelectWhisper(item));
                _whisperMap[conversation.Id] = item;
                Whispers.Insert(0, item);
                OnPropertyChanged(nameof(HasWhispers));
            }

            ApplyPresenceToConversations();
            _ = ShowLastWhisperMessagesAsync([conversation]);
            RefreshWhisperUnreadTotal();
        });
    }

    private void OnWhisperReceived(WhisperMessageDto message)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            if (!_whisperMap.TryGetValue(message.ConversationId, out var whisper))
            {
                await LoadWhispersAsync();
                _whisperMap.TryGetValue(message.ConversationId, out whisper);
            }

            if (whisper is null)
            {
                return;
            }

            var viewModel = await CreateWhisperMessageViewModelAsync(message);
            if (_deletedWhileArriving.Consume(message.Id))
            {
                return;
            }

            viewModel.SetReplyPreview(
                Messages.FirstOrDefault(existing => existing.Id == viewModel.ReplyToMessageId));
            if (whisper.NewestMessageAt is null || message.SentAt >= whisper.NewestMessageAt)
            {
                whisper.UpdatePreview(viewModel.Content, message.SentAt, viewModel.ExpiresAt, viewModel.IsOwn);
                SortWhispers();
            }
            _outbox.Confirm($"whisper:{message.ConversationId:D}", message.ClientNonce);

            MaybeNotifyWhisperMessage(message, viewModel);

            if (SelectedWhisper?.Id == message.ConversationId)
            {
                if (Messages.Any(item => item.Id == message.Id))
                {
                    return;
                }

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
                    // An older part of the conversation is shown; the message
                    // comes with the newer pages, not after a gap.
                    if (message.AuthorId != _session.User?.Id)
                    {
                        whisper.CountUnread(message.SentAt);
                        RefreshWhisperUnreadTotal();
                    }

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
                    var key = $"whisper:{message.ConversationId:D}";
                    MarkConversationRead(key, NewestShownSentAt(key));
                }
                else if (message.AuthorId != _session.User?.Id)
                {
                    whisper.CountUnread(message.SentAt);
                    MarkFirstUnseen(viewModel);
                    _readWhenActive = $"whisper:{message.ConversationId:D}";
                }

                RefreshWhisperUnreadTotal();
                FollowLatestRequested?.Invoke();
            }
            else
            {
                if (message.AuthorId != _session.User?.Id)
                {
                    whisper.CountUnread(message.SentAt);
                    RefreshWhisperUnreadTotal();
                    ShowToast(AppLocalization.Format("Neue Flüsternachricht von {0}.", whisper.DisplayName));
                }
            }
        });
    }

    private void OnWhisperEdited(WhisperMessageDto message) =>
        Dispatcher.UIThread.Post(async () => await ApplyWhisperEditAsync(message));

    /// <summary>
    /// An edited whisper: the new envelope is opened like a new message and
    /// applied only as a newer revision of exactly this message (same
    /// author, nonce and signed send time). Runs on the UI thread.
    /// </summary>
    private async Task ApplyWhisperEditAsync(WhisperMessageDto message)
    {
        try
        {
            var edit = await DecryptWhisperAsync(message);
            if (edit is not { IsMessage: true, Revision: > 0 })
            {
                ClientLog.Warning("The edit of whisper {MessageId} could not be opened or is no edit; ignored.", message.Id);
                return;
            }

            var existing = IsWhisperActive && SelectedWhisper?.Id == message.ConversationId
                ? Messages.FirstOrDefault(item => item.Id == message.Id)
                : null;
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

            if (_whisperMap.TryGetValue(message.ConversationId, out var whisper) &&
                whisper.NewestMessageAt == message.SentAt)
            {
                whisper.UpdatePreview(edit.Text, message.SentAt, message.ExpiresAt, message.AuthorId == _session.User?.Id);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ClientLog.Warning(exception, "Could not apply the edit of whisper {MessageId}.", message.Id);
        }
    }

    private void OnWhisperDeleted(Guid conversationId, Guid messageId)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            var existing = Messages.FirstOrDefault(item => item.Id == messageId);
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

            if (IsWhisperActive && SelectedWhisper?.Id == conversationId)
            {
                var last = HistoryMerge.NewestConfirmed(
                    Messages.Where(item => item.WhisperConversationId == conversationId));
                if (last is not null)
                {
                    SelectedWhisper.UpdatePreview(last.Content, last.SentAt, last.ExpiresAt, last.IsOwn);
                }
                else
                {
                    SelectedWhisper.ClearPreview();
                }
            }
            else if (_whisperMap.TryGetValue(conversationId, out var whisper))
            {
                try
                {
                    var page = await _api.GetWhisperMessagesAsync(conversationId, limit: 1);
                    var last = page.Messages.LastOrDefault();
                    if (last is not null)
                    {
                        var preview = (await DecryptWhisperAsync(last))?.Text
                                      ?? AppLocalization.Translate("Nachricht kann nicht entschlüsselt werden.");
                        whisper.UpdatePreview(preview, last.SentAt, last.ExpiresAt, last.AuthorId == _session.User?.Id);
                    }
                    else
                    {
                        whisper.ClearPreview();
                    }
                }
                catch (Exception)
                {
                }
            }
        });
    }

    private void OnWhisperTyping(WhisperTypingDto typing)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (SelectedWhisper?.Id != typing.ConversationId)
            {
                return;
            }

            _whisperTyping = (typing.DisplayName, DateTimeOffset.UtcNow.AddSeconds(4));
            UpdateWhisperTypingText();
        });
    }

    private void OnModerationNotice(ModerationNoticeDto notice)
    {
        Dispatcher.UIThread.Post(() =>
        {
            switch (notice.Action)
            {
                case "role_changed" when notice.Role is not null:
                    var user = _session.User;
                    if (user is not null)
                    {
                        _session.UpdateUser(user with { Role = notice.Role });
                    }

                    IsAdmin = InfernoRoles.IsAdmin(notice.Role);
                    CanModerate = InfernoRoles.CanModerate(notice.Role);
                    ShowToast(AppLocalization.Format("Deine Rolle wurde zu „{0}“ geändert.", RoleLabel(notice.Role)));
                    break;
                case "muted":
                    ShowToast(
                        notice.Until is { } until
                            ? AppLocalization.Format("Du wurdest bis {0} stummgeschaltet.", until.ToLocalTime().ToString("HH:mm"))
                            : AppLocalization.Translate("Du wurdest stummgeschaltet."),
                        error: true);
                    break;
                case "unmuted":
                    ShowToast("Deine Stummschaltung wurde aufgehoben.");
                    break;
                case "banned":
                    ShowToast("Dein Konto wurde gesperrt.", error: true);
                    break;
                case "unbanned":
                    ShowToast("Dein Konto wurde entsperrt.");
                    break;
                default:
                    ShowToast(AppLocalization.Format("Moderationshinweis: {0}", notice.Action));
                    break;
            }
        });
    }

    private static string RoleLabel(string role) => role switch
    {
        InfernoRoles.Admin => AppLocalization.Translate("Admin"),
        InfernoRoles.Moderator => AppLocalization.Translate("Moderator"),
        _ => AppLocalization.Translate("Mitglied")
    };

    private void UpdateWhisperTypingText()
    {
        if (!IsWhisperActive)
        {
            return;
        }

        if (_whisperTyping is { } typing && typing.ExpiresAt > DateTimeOffset.UtcNow)
        {
            TypingText = AppLocalization.Format("{0} tippt …", typing.DisplayName);
        }
        else
        {
            _whisperTyping = null;
            TypingText = string.Empty;
        }
    }

    private void UpdateWhisperPresence(PresenceUserDto? presence, Guid userId)
    {
        if (_whisperMap.Values.FirstOrDefault(item => item.OtherUserId == userId) is { } whisper)
        {
            whisper.ApplyPresence(presence);
            if (SelectedWhisper?.Id == whisper.Id)
            {
                UpdateWhisperHeader();
            }
        }

        if (_contactMap.TryGetValue(userId, out var contact))
        {
            contact.ApplyPresence(presence);
        }
    }

    private void OpenRoom(RoomItemViewModel room)
    {
        // The room that is on screen already: a click on it or on one of its
        // notifications must not throw away what is being written. It
        // deleted the attached uploads on the server and dropped the reply
        // or edit in progress.
        var alreadyShown = !IsWhisperActive && SelectedRoom?.Id == room.Id;
        SaveDraftSnapshot();
        _whisperHistoryCts?.Cancel();
        if (!alreadyShown)
        {
            DiscardPendingAttachments();
            _historyGeneration++;

            // An edit or reply in progress belongs to the conversation being
            // left. Returning from a whisper to the room that was selected
            // before does not change SelectedRoom, so nothing else resets
            // it; the next Enter in the room then overwrote the whisper
            // message being edited.
            ResetComposerTargets();
        }

        if (IsScreenSharing && _screenShareChannelId != room.Id)
        {
            _ = StopScreenShareAsync(stopServer: true, showToast: false);
        }

        IsWhisperListMode = false;
        if (SelectedWhisper is not null)
        {
            SelectedWhisper.IsActive = false;
            SelectedWhisper = null;
        }

        // After the whisper is left: the refresh does nothing while one is
        // open, and the banner kept describing the room shown before it.
        _ = RefreshScreenShareAsync(room.Id);

        if (SelectedRoom?.Id != room.Id)
        {
            _openingRoom = true;
            try
            {
                SelectedRoom = room;
            }
            finally
            {
                _openingRoom = false;
            }
        }
        else
        {
            room.IsActive = true;
            SetComposerText(GetDraft($"room:{room.Id:D}"));
            RefreshSelectedRoomHeader();
            RefreshMemberCollections();
            _ = LoadRoomAsync(room);
        }

        NotifySendState();
    }

    partial void OnWhisperSafetyNumberChanged(string value)
    {
        OnPropertyChanged(nameof(HasWhisperSafetyNumber));
        OnPropertyChanged(nameof(CanConfirmWhisperSafetyNumber));
        OnPropertyChanged(nameof(CanScanWhisperSafetyNumber));
        var selfId = _session.User?.Id;
        var peer = SelectedWhisper;
        WhisperSafetyCode = selfId is { } me && peer is not null
            ? SafetyNumberCode.Encode(me, peer.OtherUserId, value) ?? string.Empty
            : string.Empty;
        WhisperSafetyRows = selfId is { } self && peer is not null
            ? [.. SafetyNumberCode.Parts(self, peer.OtherUserId, value)
                .Select(part => new SafetyNumberRow(NameOf(part.Account), SafetyNumberCode.Group(part.Fingerprint)))]
            : [];

        string NameOf(Guid account) => account == selfId
            ? AppLocalization.Format("{0} (du)", _session.User?.DisplayName ?? string.Empty)
            : peer?.DisplayName ?? string.Empty;
    }

    /// <summary>The whisper's safety number as a QR code payload (see <see cref="SafetyNumberCode"/>).</summary>
    [ObservableProperty]
    public partial string WhisperSafetyCode { get; set; } = string.Empty;

    /// <summary>One line per account: whose fingerprint, and the fingerprint.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<SafetyNumberRow> WhisperSafetyRows { get; set; } = [];

    partial void OnSelectedWhisperChanged(WhisperItemViewModel? value)
    {
        if (value is null)
        {
            foreach (var whisper in Whispers)
                whisper.IsActive = false;
            IsWhisperActive = false;
            _historyGeneration++;
            _whisperHistoryCts?.Cancel();
            _whisperHistoryCts?.Dispose();
            _whisperHistoryCts = null;
            ComposerPlaceholder = AppLocalization.Translate("Nachricht schreiben …");
            ActivePeerDisplayName = string.Empty;
            ActivePeerAccent = "#F2A65A";
            ActivePeerSubtitle = string.Empty;
            _whisperTyping = null;
            TypingText = string.Empty;
            WhisperSafetyNumber = string.Empty;
            OnPropertyChanged(nameof(HasWhisperSafetyNumber));
            if (SelectedRoom is not null)
            {
                SelectedRoom.IsActive = true;
                RefreshSelectedRoomHeader();
            }

            return;
        }

        DiscardPendingAttachments();
        CancelReply();
        _historyGeneration++;
        HasNewerMessages = false;
        _historyCts?.Cancel();
        foreach (var room in Rooms)
            room.IsActive = false;

        foreach (var whisper in Whispers)
            whisper.IsActive = false;
        value.IsActive = true;
        var fromAnotherWhisper = IsWhisperActive;
        IsWhisperActive = true;
        if (fromAnotherWhisper)
        {
            // IsWhisperActive stays as it was, so nothing else shows this
            // whisper's timer and its lines instead of the previous one's.
            ShowConversationTimer();
        }
        IsWhisperListMode = true;
        _editingMessage = null;
        IsEditing = false;
        EditingPreview = string.Empty;
        SetComposerText(GetDraft($"whisper:{value.Id:D}"));
        UpdateWhisperHeader();
        RefreshWhisperVerification();
        // The number of the whisper open before is not this one's: nothing
        // to compare (or verify) until this one's has come.
        WhisperSafetyNumber = string.Empty;
        _ = UpdateWhisperSafetyNumberAsync(value);
        RefreshWhisperUnreadTotal();
        UpdateWhisperTypingText();
        NotifySendState();
        _ = LoadWhisperAsync(value);
    }

    partial void OnIsWhisperListModeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsRoomListMode));
    }

    partial void OnIsWhisperActiveChanged(bool value)
    {
        RefreshWhisperVerification();
        NotifyConversationProtection();
        if (value)
        {
            // The banner belongs to the private room that was open: its
            // members are not this whisper's concern.
            ClearRoomMemberBanner();
        }

        OnPropertyChanged(nameof(IsRoomListMode));
        NotifySendState();
    }

    partial void OnWhisperUnreadTotalChanged(int value)
    {
        OnPropertyChanged(nameof(HasWhisperUnread));
        OnPropertyChanged(nameof(WhisperUnreadBadge));
        OnPropertyChanged(nameof(WhisperListLabel));
    }

    partial void OnHasContactsChanged(bool value) => OnPropertyChanged(nameof(HasContacts));
}
