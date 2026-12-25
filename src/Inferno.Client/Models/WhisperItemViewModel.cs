using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Inferno.Client.Localization;
using Inferno.Client.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;

namespace Inferno.Client.Models;

public partial class WhisperItemViewModel : ObservableObject
{
    public WhisperItemViewModel(WhisperConversationDto conversation, ICommand selectCommand)
    {
        Id = conversation.Id;
        CreatedAt = conversation.CreatedAt;
        SelectCommand = selectCommand;
        Apply(conversation);
    }

    public Guid Id { get; }
    public DateTimeOffset CreatedAt { get; }

    /// <summary>The disappearing-message timer as the server reports it (checked when the whisper is opened).</summary>
    public DisappearingTimerDto? Timer { get; set; }

    /// <summary>When the message in <see cref="LastMessagePreview"/> disappears; the preview goes with it.</summary>
    public DateTimeOffset? PreviewExpiresAt { get; private set; }
    public Guid OtherUserId { get; private set; }
    public string Username { get; private set; } = string.Empty;
    public string DisplayName { get; private set; } = string.Empty;
    public string Accent { get; private set; } = "#F2A65A";
    public string Role { get; private set; } = InfernoRoles.Member;
    public string Status { get; private set; } = string.Empty;
    public ICommand SelectCommand { get; set; }
    public ICommand? ToggleMuteCommand { get; set; }
    public ICommand? ToggleFavoriteCommand { get; set; }
    public ICommand? MarkReadCommand { get; set; }

    [ObservableProperty]
    public partial bool IsMuted { get; set; }

    [ObservableProperty]
    public partial bool IsFavorite { get; set; }

    public string MuteLabel => AppLocalization.Translate(IsMuted
        ? "Benachrichtigungen aktivieren"
        : "Benachrichtigungen stummschalten");

    public string FavoriteLabel => AppLocalization.Translate(IsFavorite
        ? "Favorit entfernen"
        : "Als Favorit markieren");

    [ObservableProperty]
    public partial bool IsOnline { get; set; }

    [ObservableProperty]
    public partial string LastMessagePreview { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LastMessageTime { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int UnreadCount { get; set; }

    [ObservableProperty]
    public partial DateTimeOffset? LastReadAt { get; set; }

    [ObservableProperty]
    public partial bool IsActive { get; set; }

    /// <summary>Whether the owner compared the safety number with the other participant.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVerified))]
    [NotifyPropertyChangedFor(nameof(IsVerificationChanged))]
    public partial ContactVerification Verification { get; set; }

    public bool IsVerified => Verification == ContactVerification.Verified;
    public bool IsVerificationChanged => Verification == ContactVerification.Changed;

    public bool HasUnread => UnreadCount > 0;

    /// <summary>The count as the badge shows it; the server stops at 100.</summary>
    public string UnreadBadge => UnreadCounts.Format(UnreadCount);
    public bool IsAdmin => InfernoRoles.IsAdmin(Role);
    public bool IsModerator => InfernoRoles.IsModerator(Role);
    public string PresenceLabel => AppLocalization.Translate(IsOnline ? "Online" : "Offline");
    public string Subtitle => string.IsNullOrWhiteSpace(LastMessagePreview)
        ? PresenceLabel
        : LastMessagePreview;

    public void Apply(WhisperConversationDto conversation)
    {
        OtherUserId = conversation.OtherUser.Id;
        Username = conversation.OtherUser.Username;
        DisplayName = conversation.OtherUser.DisplayName;
        Accent = conversation.OtherUser.Accent;
        Role = conversation.OtherUser.Role;
        Status = conversation.OtherUser.Status;
        IsOnline = conversation.OtherUser.IsOnline;
        LastReadAt = conversation.LastReadAt ?? LastReadAt;
        UnreadCount = conversation.UnreadCount;
        NewestUnreadAt = null;
        Timer = conversation.Timer;
        // The text of the newest message is the shell's to decrypt
        // (ShowLastWhisperMessagesAsync); the server knows only when it came.
        if (conversation.LastMessageAt is not { } lastAt)
        {
            LastMessagePreview = string.Empty;
            LastMessageTime = string.Empty;
        }
        else if (NewestMessageAt is null || lastAt > NewestMessageAt)
        {
            NewestMessageAt = lastAt;
            LastMessageTime = lastAt.ToLocalTime().ToString("HH:mm");
        }

        NotifyIdentityChanged();
    }

    public void ApplyPresence(PresenceUserDto? presence)
    {
        if (presence is null)
        {
            IsOnline = false;
            NotifyIdentityChanged();
            return;
        }

        DisplayName = presence.DisplayName;
        Accent = presence.Accent;
        Role = presence.Role;
        Status = presence.Status;
        IsOnline = true;
        NotifyIdentityChanged();
    }

    /// <param name="fromMe">The message is this account's own; the preview then starts with "Du:".</param>
    public void UpdatePreview(string content, DateTimeOffset sentAt, DateTimeOffset? expiresAt = null, bool fromMe = false)
    {
        if (expiresAt is { } gone && gone <= DateTimeOffset.UtcNow)
        {
            return;
        }

        SetPreview(content, sentAt, fromMe);
        PreviewExpiresAt = expiresAt;
        OnPropertyChanged(nameof(Subtitle));
    }

    /// <summary>Removes the preview of a message that has disappeared.</summary>
    public void ForgetExpiredPreview(DateTimeOffset now)
    {
        if (PreviewExpiresAt is { } expiresAt && expiresAt <= now)
        {
            PreviewExpiresAt = null;
            ClearPreview();
        }
    }

    /// <summary>
    /// Send time (server clock) of the newest message this client has seen in
    /// the conversation. Explicit "mark as read" sends it as the watermark.
    /// </summary>
    public DateTimeOffset? NewestMessageAt { get; private set; }

    /// <summary>
    /// Send time of the newest message counted in <see cref="UnreadCount"/>
    /// on this client; null when the count came from the server.
    /// </summary>
    public DateTimeOffset? NewestUnreadAt { get; private set; }

    /// <summary>A message from the other participant arrived that nobody here has seen yet.</summary>
    public void CountUnread(DateTimeOffset sentAt)
    {
        UnreadCount++;
        if (NewestUnreadAt is null || sentAt > NewestUnreadAt)
        {
            NewestUnreadAt = sentAt;
        }
    }

    public void MarkRead(DateTimeOffset? timestamp = null)
    {
        LastReadAt = timestamp ?? DateTimeOffset.UtcNow;
        NewestUnreadAt = null;
        if (UnreadCount != 0)
        {
            UnreadCount = 0;
        }
    }

    /// <summary>
    /// The server stored a read watermark (pushed by this or another device).
    /// Messages counted here that are newer than it stay unread.
    /// </summary>
    public void ApplyReadState(DateTimeOffset timestamp)
    {
        if (LastReadAt is null || timestamp >= LastReadAt)
        {
            LastReadAt = timestamp;
        }

        if (NewestUnreadAt is { } newestUnread && newestUnread > timestamp)
        {
            return;
        }

        // A count from the server's list has no time of its own. The newest
        // message of the conversation stands in for it: a watermark older
        // than that (another device that had not seen it yet) used to clear
        // the count all the same.
        if (NewestUnreadAt is null && UnreadCount != 0 &&
            NewestMessageAt is { } newest && newest > timestamp)
        {
            return;
        }

        NewestUnreadAt = null;
        if (UnreadCount != 0)
        {
            UnreadCount = 0;
        }
    }

    public void ClearPreview()
    {
        LastMessagePreview = string.Empty;
        LastMessageTime = string.Empty;
        OnPropertyChanged(nameof(Subtitle));
    }

    private void SetPreview(string preview, DateTimeOffset? sentAt, bool fromMe = false)
    {
        if (sentAt is { } at && (NewestMessageAt is null || at > NewestMessageAt))
        {
            NewestMessageAt = at;
        }

        if (string.IsNullOrWhiteSpace(preview) && sentAt is not null)
        {
            preview = AppLocalization.Translate("Datei geteilt");
        }

        if (fromMe && !string.IsNullOrWhiteSpace(preview))
        {
            preview = $"{AppLocalization.Translate("Du")}: {preview.Replace('\n', ' ').Trim()}";
        }

        LastMessagePreview = preview;
        LastMessageTime = sentAt is null ? string.Empty : sentAt.Value.ToLocalTime().ToString("HH:mm");
    }

    private void NotifyIdentityChanged()
    {
        OnPropertyChanged(nameof(Username));
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(Accent));
        OnPropertyChanged(nameof(Role));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(IsAdmin));
        OnPropertyChanged(nameof(IsModerator));
        OnPropertyChanged(nameof(PresenceLabel));
        OnPropertyChanged(nameof(Subtitle));
    }

    partial void OnUnreadCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(UnreadBadge));
    }

    partial void OnIsMutedChanged(bool value) => OnPropertyChanged(nameof(MuteLabel));

    partial void OnIsFavoriteChanged(bool value) => OnPropertyChanged(nameof(FavoriteLabel));

    partial void OnLastMessagePreviewChanged(string value) => OnPropertyChanged(nameof(Subtitle));

    partial void OnIsOnlineChanged(bool value)
    {
        OnPropertyChanged(nameof(PresenceLabel));
        OnPropertyChanged(nameof(Subtitle));
    }
}
