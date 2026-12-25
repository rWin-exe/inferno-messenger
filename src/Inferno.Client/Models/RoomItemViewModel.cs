using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Inferno.Client.Localization;
using Inferno.Shared.Contracts;

namespace Inferno.Client.Models;

public partial class RoomItemViewModel : ObservableObject
{
    public RoomItemViewModel(ChannelDto channel, ICommand selectCommand)
    {
        Id = channel.Id;
        Name = channel.Name;
        Topic = channel.Topic;
        Position = channel.Position;
        IsDefault = channel.IsDefault;
        IsPrivate = channel.IsPrivate;
        OwnerId = channel.OwnerId;
        Timer = channel.Timer;
        CreatedAt = channel.CreatedAt;
        MemberSince = channel.MemberSince;
        LastReadAt = channel.LastReadAt;
        UnreadCount = channel.UnreadCount;
        ApplyNewestUnread(channel.NewestUnreadAt);
        SelectCommand = selectCommand;
    }

    public Guid Id { get; }
    public string Name { get; private set; }
    public string Topic { get; private set; }
    public int Position { get; private set; }
    public bool IsDefault { get; private set; }
    public bool IsPrivate { get; private set; }
    public Guid? OwnerId { get; private set; }
    public DateTimeOffset CreatedAt { get; }

    /// <summary>When this account joined the private room; the server sends no older history.</summary>
    public DateTimeOffset? MemberSince { get; private set; }

    /// <summary>
    /// A private room this account joined after it was created: what was written before stays
    /// encrypted for it, and its history starts at the join.
    /// </summary>
    public bool JoinedAfterCreation =>
        IsPrivate && MemberSince is { } since && since - CreatedAt > TimeSpan.FromSeconds(5);
    public ICommand SelectCommand { get; set; }
    public ICommand? ToggleVoiceCommand { get; set; }
    public ICommand? ManageCommand { get; set; }
    public ICommand? ToggleMuteCommand { get; set; }
    public ICommand? ToggleFavoriteCommand { get; set; }
    public ICommand? MarkReadCommand { get; set; }
    public ICommand? MarkAllReadCommand { get; set; }

    [ObservableProperty]
    public partial bool CanManage { get; set; }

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
    public partial int UnreadCount { get; set; }

    [ObservableProperty]
    public partial DateTimeOffset? LastReadAt { get; set; }

    [ObservableProperty]
    public partial string LastMessagePreview { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LastMessageTime { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int VoiceCount { get; set; }

    [ObservableProperty]
    public partial bool IsActive { get; set; }

    public Guid? LastMessageId { get; private set; }

    /// <summary>
    /// Send time (server clock) of the newest message this client has seen in
    /// the room, from the history or a live message. Explicit "mark as read"
    /// sends it as the read watermark.
    /// </summary>
    public DateTimeOffset? NewestMessageAt { get; private set; }

    /// <summary>
    /// Send time of the newest message counted in <see cref="UnreadCount"/>
    /// on this client; null when the count came from the server's room list.
    /// </summary>
    public DateTimeOffset? NewestUnreadAt { get; private set; }

    public bool HasUnread => UnreadCount > 0;

    /// <summary>The count as the badge shows it; the server stops at 100.</summary>
    public string UnreadBadge => UnreadCounts.Format(UnreadCount);
    public bool HasVoice => VoiceCount > 0;
    public string Subtitle => !string.IsNullOrWhiteSpace(LastMessagePreview)
        ? LastMessagePreview
        : Topic;

    public void Apply(ChannelDto channel)
    {
        Name = channel.Name;
        Topic = channel.Topic;
        Position = channel.Position;
        IsDefault = channel.IsDefault;
        IsPrivate = channel.IsPrivate;
        OwnerId = channel.OwnerId;
        Timer = channel.Timer;
        MemberSince = channel.MemberSince ?? MemberSince;
        LastReadAt = channel.LastReadAt ?? LastReadAt;
        UnreadCount = channel.UnreadCount;
        ApplyNewestUnread(channel.NewestUnreadAt);
        OnPropertyChanged(nameof(IsPrivate));
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Topic));
        OnPropertyChanged(nameof(Subtitle));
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
    /// The server's count comes with the send time of the newest message it
    /// stands for. Without it this client did not know how far "mark as
    /// read" has to reach in a room it has not opened (it sent an older time
    /// and the count came back), and cleared the count on any watermark of
    /// another device, however old.
    /// </summary>
    private void ApplyNewestUnread(DateTimeOffset? newestUnreadAt)
    {
        NewestUnreadAt = newestUnreadAt;
        if (newestUnreadAt is { } newest && (NewestMessageAt is null || newest > NewestMessageAt))
        {
            NewestMessageAt = newest;
        }
    }

    /// <summary>A message from someone else arrived that nobody here has seen yet.</summary>
    public void CountUnread(DateTimeOffset sentAt)
    {
        UnreadCount++;
        if (NewestUnreadAt is null || sentAt > NewestUnreadAt)
        {
            NewestUnreadAt = sentAt;
        }
    }

    /// <summary>
    /// The server stored a read watermark (pushed by this or another device).
    /// Messages counted here that are newer than the watermark stay unread:
    /// the device that pushed it had not shown them.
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

        NewestUnreadAt = null;
        if (UnreadCount != 0)
        {
            UnreadCount = 0;
        }
    }

    /// <summary>The disappearing-message timer of a private room as the server reports it (checked when the room is opened).</summary>
    public DisappearingTimerDto? Timer { get; set; }

    /// <summary>When the message in <see cref="LastMessagePreview"/> disappears; the preview goes with it.</summary>
    public DateTimeOffset? PreviewExpiresAt { get; private set; }

    /// <summary>Removes the preview of a message that has disappeared.</summary>
    public void ForgetExpiredPreview(DateTimeOffset now)
    {
        if (PreviewExpiresAt is { } expiresAt && expiresAt <= now)
        {
            PreviewExpiresAt = null;
            ClearPreview();
        }
    }

    public void UpdatePreview(Guid messageId, string author, string content, DateTimeOffset sentAt, DateTimeOffset? expiresAt = null)
    {
        if (expiresAt is { } gone && gone <= DateTimeOffset.UtcNow)
        {
            return;
        }

        PreviewExpiresAt = expiresAt;
        var flat = content.Replace('\n', ' ').Trim();
        if (flat.Length == 0)
        {
            flat = AppLocalization.Translate("Datei geteilt");
        }

        LastMessageId = messageId;
        if (NewestMessageAt is null || sentAt > NewestMessageAt)
        {
            NewestMessageAt = sentAt;
        }

        LastMessagePreview = $"{author}: {flat}";
        LastMessageTime = sentAt.ToLocalTime().ToString("HH:mm");
        OnPropertyChanged(nameof(Subtitle));
    }

    public void ClearPreview()
    {
        LastMessageId = null;
        LastMessagePreview = string.Empty;
        LastMessageTime = string.Empty;
        OnPropertyChanged(nameof(Subtitle));
    }

    partial void OnUnreadCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(UnreadBadge));
    }

    partial void OnIsMutedChanged(bool value) => OnPropertyChanged(nameof(MuteLabel));

    partial void OnIsFavoriteChanged(bool value) => OnPropertyChanged(nameof(FavoriteLabel));

    partial void OnVoiceCountChanged(int value) => OnPropertyChanged(nameof(HasVoice));

    partial void OnLastMessagePreviewChanged(string value) => OnPropertyChanged(nameof(Subtitle));
}
