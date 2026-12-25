using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Inferno.Client.Localization;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.Client.Models;

public partial class MessageViewModel : ObservableObject
{
    public MessageViewModel(
        MessageDto message,
        Guid currentUserId,
        bool currentUserCanModerate,
        string? clientNonce = null,
        Func<AttachmentDto, Task>? downloadHandler = null,
        bool isEncrypted = false,
        Func<AttachmentDto, Task>? previewHandler = null)
        : this(
            message.Id,
            message.ChannelId,
            null,
            message.AuthorId,
            message.AuthorName,
            message.AuthorAccent,
            message.AuthorRole,
            message.Content,
            message.SentAt,
            message.EditedAt,
            currentUserId,
            currentUserCanModerate,
            clientNonce,
            message.Attachments,
            downloadHandler,
            isEncrypted || MessageEncryption.IsClaimed(message.EncryptedContent),
            message.ReplyToMessageId,
            previewHandler,
            message.ExpiresAt)
    {
    }

    /// <param name="text">What decrypting the message gave: whispers carry no plaintext.</param>
    public MessageViewModel(
        WhisperMessageDto message,
        string text,
        Guid currentUserId,
        bool currentUserCanModerate,
        string? clientNonce = null,
        Func<AttachmentDto, Task>? downloadHandler = null,
        Func<AttachmentDto, Task>? previewHandler = null)
        : this(
            message.Id,
            Guid.Empty,
            message.ConversationId,
            message.AuthorId,
            message.AuthorName,
            message.AuthorAccent,
            message.AuthorRole,
            text,
            message.SentAt,
            message.EditedAt,
            currentUserId,
            currentUserCanModerate,
            clientNonce,
            message.Attachments,
            downloadHandler,
            true,
            message.ReplyToMessageId,
            previewHandler,
            message.ExpiresAt)
    {
    }

    private MessageViewModel(
        Guid id,
        Guid channelId,
        Guid? whisperConversationId,
        Guid authorId,
        string authorName,
        string authorAccent,
        string authorRole,
        string content,
        DateTimeOffset sentAt,
        DateTimeOffset? editedAt,
        Guid currentUserId,
        bool currentUserCanModerate,
        string? clientNonce,
        IReadOnlyList<AttachmentDto>? attachments,
        Func<AttachmentDto, Task>? downloadHandler,
        bool isEncrypted,
        Guid? replyToMessageId,
        Func<AttachmentDto, Task>? previewHandler,
        DateTimeOffset? serverExpiresAt)
    {
        Id = id;
        _serverExpiresAt = serverExpiresAt;
        UpdateExpiry();
        ClientNonce = clientNonce;
        ChannelId = channelId;
        WhisperConversationId = whisperConversationId;
        AuthorId = authorId;
        AuthorName = authorName;
        AuthorAccent = authorAccent;
        AuthorRole = authorRole;
        Content = content;
        SentAt = sentAt;
        IsOwn = authorId == currentUserId;
        IsEncrypted = isEncrypted;
        ReplyToMessageId = replyToMessageId;
        ReplyAuthor = replyToMessageId is null
            ? string.Empty
            : AppLocalization.Translate("Unbekannte Nachricht");
        ReplyPreview = replyToMessageId is null
            ? string.Empty
            : AppLocalization.Translate("Nachricht nicht mehr verfügbar");
        CanDelete = IsOwn || currentUserCanModerate;
        // An encrypted message (every whisper, everything in a private room)
        // is edited only by its author, with a new envelope; moderators can
        // delete it. A plain one is edited by its author within a day or by
        // a moderator in a room. The server enforces both.
        var withinWindow = DateTimeOffset.UtcNow - sentAt < TimeSpan.FromHours(24);
        _canEdit = isEncrypted
            ? IsOwn && withinWindow
            : (currentUserCanModerate && (IsOwn || whisperConversationId is null)) || (IsOwn && withinWindow);
        IsAdminAuthor = InfernoRoles.IsAdmin(authorRole);
        IsModeratorAuthor = InfernoRoles.IsModerator(authorRole);
        PostedLocal = sentAt.ToLocalTime();
        TimeLabel = PostedLocal.ToString("HH:mm", CultureInfo.CurrentCulture);
        // An encrypted message counts as edited only by a signed revision
        // (SignedPayload), not because the server says so.
        EditedLabel = editedAt is null || isEncrypted ? string.Empty : AppLocalization.Translate("bearbeitet");
        EditedAt = isEncrypted ? null : editedAt;
        Attachments = (attachments ?? [])
            .Select(item => new AttachmentViewModel(item, downloadHandler, previewHandler))
            .ToArray();
        Reactions.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasReactions));
    }

    public Guid Id { get; }
    public Guid ChannelId { get; }
    public string? ClientNonce { get; }
    public Guid? WhisperConversationId { get; }
    public bool IsWhisper => WhisperConversationId is not null;
    public Guid AuthorId { get; }
    public string AuthorName { get; private set; }
    public string AuthorAccent { get; }
    public string AuthorRole { get; }
    public DateTimeOffset SentAt { get; }
    public DateTimeOffset PostedLocal { get; }
    public bool IsOwn { get; }
    public bool IsEncrypted { get; }

    /// <summary>
    /// Readable text in a private room, which is encrypted without
    /// exception: only the server can have put it there. Its text is not
    /// shown (<see cref="Inferno.Client.Services.E2eeService.ForgedPlaintextText"/>).
    /// </summary>
    public bool IsUnprotected { get; set; }
    public bool IsAdminAuthor { get; }
    public bool IsModeratorAuthor { get; }
    public bool CanDelete { get; }
    private readonly bool _canEdit;
    private readonly DateTimeOffset? _serverExpiresAt;

    /// <summary>
    /// When the message disappears: the earlier of what the server says and
    /// what the sender signed (send time plus timer). Null for one that stays.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDisappearing), nameof(ExpiryLabel))]
    public partial DateTimeOffset? ExpiresAt { get; private set; }

    public bool IsDisappearing => ExpiresAt is not null;

    public string ExpiryLabel => ExpiresAt is { } expiresAt
        ? AppLocalization.Format("Verschwindet am {0}", expiresAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture))
        : string.Empty;

    public bool IsExpiredAt(DateTimeOffset now) => ExpiresAt is { } expiresAt && expiresAt <= now;

    private void UpdateExpiry()
    {
        DateTimeOffset? signed = SignedPayload is { SentAtUnixMs: { } sentAtMs, ExpiresInSeconds: > 0 and var seconds } &&
                                 sentAtMs is >= 0 and <= 253402300799999
            ? DateTimeOffset.FromUnixTimeMilliseconds(sentAtMs).AddSeconds(seconds)
            : null;
        ExpiresAt = (signed, _serverExpiresAt) switch
        {
            ({ } a, { } b) => a < b ? a : b,
            ({ } a, null) => a,
            (null, var b) => b
        };
    }

    public bool CanEdit => _canEdit && !IsUnprotected && (!IsEncrypted || SignedPayload is { IsMessage: true });

    /// <summary>
    /// What the sender signed for an encrypted message, as shown: its nonce,
    /// signed send time, files and revision. Null for a plain message and
    /// for one that could not be opened. An edit starts from it, and only a
    /// higher revision replaces it (<see cref="MarkEncryptedEdit"/>).
    /// </summary>
    public E2eeWhisperPayload? SignedPayload
    {
        get;
        set
        {
            field = value is { IsMessage: true } ? value : null;
            if (field is { Revision: > 0, EditedAtUnixMs: { } editedAtUnixMs })
            {
                EditedAt = editedAtUnixMs is >= 0 and <= 253402300799999
                    ? DateTimeOffset.FromUnixTimeMilliseconds(editedAtUnixMs)
                    : null;
                EditedLabel = AppLocalization.Translate("bearbeitet");
            }

            UpdateExpiry();
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(ShowActions));
        }
    }
    public Guid? ReplyToMessageId { get; }
    public bool HasReply => ReplyToMessageId is not null;
    public string TimeLabel { get; }
    public IReadOnlyList<AttachmentViewModel> Attachments { get; }
    public ObservableCollection<ReactionViewModel> Reactions { get; } = [];
    public IReadOnlyList<string> ReactionOptions { get; } =
    [
        "👍", "🔥", "😂", "❤️", "🎉", "😮", "😢", "👀"
    ];
    public bool HasAttachments => Attachments.Count > 0;

    // The members' reactions to an encrypted message, opened on this
    // device: who reacted with what, and when by their own clock.
    private readonly Dictionary<Guid, string> _sealedReactions = [];
    private readonly Dictionary<Guid, long> _sealedReactionTimes = [];

    /// <summary>The emoji <paramref name="me"/> reacted with to this encrypted message, or null.</summary>
    public string? OwnSealedReaction(Guid me) => _sealedReactions.GetValueOrDefault(me);

    /// <summary>
    /// Takes a member's opened reaction to this encrypted message, or its
    /// removal (<paramref name="reaction"/> null), and counts again. Of two
    /// reactions by the same member the later one counts, so a server cannot
    /// bring back an older one. Returns whether anything changed.
    /// </summary>
    public bool ApplySealedReaction(Guid userId, E2eeReactionPayload? reaction, Guid me, Func<string, Task>? toggle)
    {
        if (!IsEncrypted)
        {
            return false;
        }

        if (reaction is null)
        {
            if (!_sealedReactions.Remove(userId))
            {
                return false;
            }
        }
        else
        {
            if (_sealedReactionTimes.TryGetValue(userId, out var known) && known >= reaction.AtUnixMs)
            {
                return false;
            }

            _sealedReactionTimes[userId] = reaction.AtUnixMs;
            if (reaction.Emoji is { } emoji)
            {
                _sealedReactions[userId] = emoji;
            }
            else
            {
                _sealedReactions.Remove(userId);
            }
        }

        ApplyReactions(
            [.. _sealedReactions
                .GroupBy(entry => entry.Value)
                .Select(group => new ReactionDto(group.Key, group.Count(), group.Any(entry => entry.Key == me)))
                .OrderByDescending(item => item.Count)
                .ThenBy(item => item.Emoji, StringComparer.Ordinal)],
            toggle);
        return true;
    }
    public bool HasReactions => Reactions.Count > 0;
    public bool CanReact => !IsPending && !IsFailed;
    public string PreviewContent => !string.IsNullOrWhiteSpace(Content)
        ? Content
        : Attachments.FirstOrDefault() is { } attachment
            ? AppLocalization.Format("Datei: {0}", attachment.FileName)
            : string.Empty;
    public bool ShowActions => !IsPending && !IsFailed && (CanReply || CanEdit || CanDelete);

    [ObservableProperty]
    public partial string Content { get; set; }

    [ObservableProperty]
    public partial string EditedLabel { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReplyHeader))]
    public partial string ReplyAuthor { get; set; } = string.Empty;

    public string ReplyHeader => string.IsNullOrWhiteSpace(ReplyAuthor)
        ? string.Empty
        : AppLocalization.Format("Antwort an {0}", ReplyAuthor);

    [ObservableProperty]
    public partial string ReplyPreview { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowDayDivider { get; set; }

    [ObservableProperty]
    public partial bool ShowUnreadDivider { get; set; }

    /// <summary>
    /// Follows a message of the same author a few minutes before: shown
    /// without avatar and name, as one block with that message.
    /// </summary>
    [ObservableProperty]
    public partial bool IsContinuation { get; set; }

    // The "new messages" line starts a block of its own.
    partial void OnShowUnreadDividerChanged(bool value)
    {
        if (value)
        {
            IsContinuation = false;
        }
    }

    [ObservableProperty]
    public partial string DayLabel { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsPending { get; set; }

    [ObservableProperty]
    public partial bool IsFailed { get; set; }

    [ObservableProperty]
    public partial bool IsHighlighted { get; set; }

    /// <summary>
    /// Shown under an encrypted message where the server's account differs
    /// from what the sender signed: files it did not deliver, a send time it
    /// moved. It can still do both; it cannot make them go unnoticed.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIntegrityNote))]
    public partial string IntegrityNote { get; set; } = string.Empty;

    public bool HasIntegrityNote => !string.IsNullOrEmpty(IntegrityNote);

    public ICommand? EditCommand { get; set; }
    public ICommand? DeleteCommand { get; set; }
    public ICommand? CopyCommand { get; set; }
    public ICommand? QuoteCommand { get; set; }
    public ICommand? ReplyCommand { get; set; }
    public ICommand? JumpToReplyCommand { get; set; }
    public ICommand? AddReactionCommand { get; set; }
    public ICommand? RetryCommand { get; set; }

    /// <summary>Drops a message that could not be sent (instead of retrying it).</summary>
    public ICommand? DiscardCommand { get; set; }

    public bool CanCopy => !IsPending && !IsFailed && !IsEncrypted &&
                           !string.IsNullOrWhiteSpace(Content);
    public bool CanQuote => !IsPending && !IsFailed &&
                            (!string.IsNullOrWhiteSpace(Content) || HasAttachments);
    public bool CanReply => !IsPending && !IsFailed;

    public void ApplyReactions(
        IReadOnlyList<ReactionDto>? reactions,
        Func<string, Task>? toggle)
    {
        Reactions.Clear();
        foreach (var reaction in reactions ?? [])
        {
            Reactions.Add(new ReactionViewModel(
                reaction.Emoji,
                reaction.Count,
                reaction.ReactedByMe,
                toggle is null ? null : new CommunityToolkit.Mvvm.Input.AsyncRelayCommand(
                    () => toggle(reaction.Emoji))));
        }
    }

    public void SetReplyPreview(MessageViewModel? target)
    {
        if (ReplyToMessageId is null)
        {
            return;
        }

        if (target is null)
        {
            ReplyAuthor = AppLocalization.Translate("Unbekannte Nachricht");
            ReplyPreview = AppLocalization.Translate("Nachricht nicht mehr verfügbar");
            return;
        }

        ReplyAuthor = target.AuthorName;
        ReplyPreview = !string.IsNullOrWhiteSpace(target.Content)
            ? target.Content
            : target.HasAttachments
                ? AppLocalization.Translate("Datei geteilt")
                : AppLocalization.Translate("Nachricht");
    }

    /// <summary>
    /// Applies an edit announced by the server. End-to-end encrypted messages
    /// cannot be edited, and an edit event carries plaintext: accepting one
    /// would let the server put its own words under a verified sender and the
    /// encryption marker. Returns whether the edit was applied.
    /// </summary>
    public bool MarkEdited(string content, DateTimeOffset? editedAt)
    {
        if (IsEncrypted)
        {
            return false;
        }

        Content = content;
        EditedAt = editedAt;
        EditedLabel = editedAt is null ? string.Empty : AppLocalization.Translate("bearbeitet");
        return true;
    }

    /// <summary>
    /// Applies an edit of an encrypted message, once opened and bound to this
    /// message (nonce and signed send time). Only a higher revision replaces
    /// what is shown: a server cannot bring an older text back this way.
    /// Returns whether the edit was applied.
    /// </summary>
    public bool MarkEncryptedEdit(E2eeWhisperPayload edit)
    {
        if (!IsEncrypted || edit is not { IsMessage: true, Revision: { } revision } ||
            revision <= (SignedPayload?.Revision ?? 0))
        {
            return false;
        }

        Content = edit.Text;
        SignedPayload = edit;
        return true;
    }

    public DateTimeOffset? EditedAt { get; private set; }
}

public partial class MessageViewModel
{
    partial void OnIsPendingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowActions));
        OnPropertyChanged(nameof(CanCopy));
        OnPropertyChanged(nameof(CanReply));
        OnPropertyChanged(nameof(CanReact));
    }

    partial void OnIsFailedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowActions));
        OnPropertyChanged(nameof(CanCopy));
        OnPropertyChanged(nameof(CanReply));
        OnPropertyChanged(nameof(CanReact));
    }

    partial void OnContentChanged(string value) => OnPropertyChanged(nameof(CanCopy));
}
