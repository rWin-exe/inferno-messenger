using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Shared.Contracts;

namespace Inferno.Client.ViewModels;

public partial class ShellViewModel
{
    [ObservableProperty]
    public partial string MobileDisplayName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string MobileStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? MobileProfileError { get; set; }

    [ObservableProperty]
    public partial bool IsMobileProfileSaving { get; set; }

    [ObservableProperty]
    public partial bool IsPttEnabled { get; set; }

    private bool _loadingPttSetting;

    /// <summary>
    /// Every room and whisper in one list (tab "Chats"): favorites first,
    /// then the unread ones, then the rest, each by their newest message;
    /// rooms without messages at the end in the server's order.
    /// </summary>
    public ObservableCollection<object> ChatList { get; } = [];

    private bool _chatListAttached;
    private bool _chatListUpdatePending;

    /// <summary>Keeps <see cref="ChatList"/> in step with the rooms and whispers (once, from the view).</summary>
    public void AttachChatList()
    {
        if (_chatListAttached)
        {
            return;
        }

        _chatListAttached = true;
        Rooms.CollectionChanged += OnChatSourceChanged;
        Whispers.CollectionChanged += OnChatSourceChanged;
        foreach (var room in Rooms)
        {
            room.PropertyChanged += OnChatItemChanged;
        }

        foreach (var whisper in Whispers)
        {
            whisper.PropertyChanged += OnChatItemChanged;
        }

        UpdateChatList();
    }

    private void OnChatSourceChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (var item in e.OldItems?.OfType<INotifyPropertyChanged>() ?? [])
        {
            item.PropertyChanged -= OnChatItemChanged;
        }

        foreach (var item in e.NewItems?.OfType<INotifyPropertyChanged>() ?? [])
        {
            item.PropertyChanged += OnChatItemChanged;
        }

        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var room in Rooms)
            {
                room.PropertyChanged -= OnChatItemChanged;
                room.PropertyChanged += OnChatItemChanged;
            }

            foreach (var whisper in Whispers)
            {
                whisper.PropertyChanged -= OnChatItemChanged;
                whisper.PropertyChanged += OnChatItemChanged;
            }
        }

        ScheduleChatListUpdate();
    }

    private void OnChatItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RoomItemViewModel.UnreadCount) or nameof(RoomItemViewModel.IsFavorite)
            or nameof(RoomItemViewModel.LastMessageTime) or nameof(RoomItemViewModel.LastMessagePreview))
        {
            ScheduleChatListUpdate();
        }
    }

    /// <summary>One update for a burst of changes (a list refresh changes every row).</summary>
    private void ScheduleChatListUpdate()
    {
        if (_chatListUpdatePending)
        {
            return;
        }

        _chatListUpdatePending = true;
        Dispatcher.UIThread.Post(UpdateChatList, DispatcherPriority.Background);
    }

    /// <summary>Brings <see cref="ChatList"/> into order with as few moves as possible.</summary>
    public void UpdateChatList()
    {
        _chatListUpdatePending = false;
        var desired = ChatListOrder.Sort(Rooms, Whispers);
        var wanted = desired.ToHashSet();
        for (var index = ChatList.Count - 1; index >= 0; index--)
        {
            if (!wanted.Contains(ChatList[index]))
            {
                ChatList.RemoveAt(index);
            }
        }

        for (var index = 0; index < desired.Count; index++)
        {
            var current = ChatList.IndexOf(desired[index]);
            if (current < 0)
            {
                ChatList.Insert(index, desired[index]);
            }
            else if (current != index)
            {
                ChatList.Move(current, index);
            }
        }
    }

    /// <summary>Opens a room or whisper of the chat list.</summary>
    public void OpenChat(object item)
    {
        switch (item)
        {
            case RoomItemViewModel room:
                room.SelectCommand.Execute(null);
                break;
            case WhisperItemViewModel whisper:
                whisper.SelectCommand.Execute(null);
                break;
        }
    }

    /// <summary>The voice bar: back to the room of the call.</summary>
    public bool OpenVoiceRoom()
    {
        if (_voiceDesiredChannelId is not { } id || !_roomMap.TryGetValue(id, out var room))
        {
            return false;
        }

        OpenRoom(room);
        return true;
    }

    /// <summary>
    /// Back closes the topmost layer of the conversation: the emoji picker,
    /// then the member list. The view closes its pages before these and
    /// goes back from the conversation to the list after them.
    /// </summary>
    /// <returns>False when none was open.</returns>
    public bool CloseTopmostLayer()
    {
        if (IsEmojiPickerOpen || IsEmojiVariantPickerOpen)
        {
            CloseEmojiPicker();
            return true;
        }

        if (IsMemberPanelOpen)
        {
            IsMemberPanelOpen = false;
            return true;
        }

        return false;
    }

    public void LoadMobileSettings()
    {
        _loadingPttSetting = true;
        IsPttEnabled = string.Equals(
            _settingsStore.Current.VoiceMode,
            AppSettings.VoiceModePtt,
            StringComparison.Ordinal);
        _loadingPttSetting = false;
    }

    partial void OnIsPttEnabledChanged(bool value)
    {
        if (_loadingPttSetting)
            return;

        var settings = _settingsStore.Current;
        settings.VoiceMode = value ? AppSettings.VoiceModePtt : AppSettings.VoiceModeVad;
        _settingsStore.Save(settings);
        UpdateInputModeLabels();
        UpdateGlobalPushToTalk();
    }

    /// <summary>Fills the profile fields of the tab "Ich" with what is stored.</summary>
    public void PrepareMobileProfile()
    {
        MobileDisplayName = _session.User?.DisplayName ?? UserDisplayName;
        // The stored status, not the label shown for an empty one: saving
        // made the placeholder "Online" the account's real status.
        MobileStatus = _session.User?.Status ?? string.Empty;
        MobileProfileError = null;
    }

    [RelayCommand]
    private async Task SaveMobileProfileAsync()
    {
        if (IsMobileProfileSaving)
        {
            return;
        }

        var displayName = MobileDisplayName.Trim();
        var status = MobileStatus.Trim();
        if (displayName.Length < _session.Limits.DisplayNameMinLength ||
            displayName.Length > _session.Limits.DisplayNameMaxLength)
        {
            MobileProfileError = AppLocalization.Format(
                "Der Anzeigename muss {0}–{1} Zeichen lang sein.",
                _session.Limits.DisplayNameMinLength,
                _session.Limits.DisplayNameMaxLength);
            return;
        }

        if (status.Length > _session.Limits.StatusMaxLength)
        {
            MobileProfileError = AppLocalization.Format(
                "Der Status darf maximal {0} Zeichen enthalten.",
                _session.Limits.StatusMaxLength);
            return;
        }

        IsMobileProfileSaving = true;
        MobileProfileError = null;
        try
        {
            var updated = await _api.UpdateProfileAsync(new UpdateProfileRequest(displayName, status));
            _session.UpdateUser(updated);
            UserDisplayName = updated.DisplayName;
            UserStatus = string.IsNullOrWhiteSpace(updated.Status)
                ? AppLocalization.Translate("Online")
                : updated.Status;
            ShowToast(AppLocalization.Translate("Profil gespeichert."));
        }
        catch (Exception exception)
        {
            MobileProfileError = ErrorMessages.For(exception);
        }
        finally
        {
            IsMobileProfileSaving = false;
        }
    }

    /// <summary>A short note over the app, from the phone's pages.</summary>
    public void ShowMobileToast(string message, bool error = false) => ShowToast(message, error);

    public bool IsVoiceAvailable => true;

    public Task OpenSearchResultFromMobileAsync(SearchResultViewModel result) =>
        OpenSearchResultAsync(result);

    /// <summary>
    /// Opens a room, after creating or joining it for example. Such a room
    /// is not in the list yet: without loading the list first, "open room"
    /// closed the page and nothing else happened.
    /// </summary>
    public async Task OpenRoomFromMobileAsync(Guid roomId)
    {
        if (!_roomMap.ContainsKey(roomId))
        {
            try
            {
                await LoadRoomsAsync();
            }
            catch (Exception exception)
            {
                ShowToast(ErrorMessages.For(exception), error: true);
                return;
            }
        }

        if (_roomMap.TryGetValue(roomId, out var room))
        {
            OpenRoom(room);
        }
    }

    public bool HasTypingText => !string.IsNullOrWhiteSpace(TypingText);

    partial void OnTypingTextChanged(string value) =>
        OnPropertyChanged(nameof(HasTypingText));
}
