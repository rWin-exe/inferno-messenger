namespace Inferno.Shared.Contracts;

public sealed record UserSummaryDto(
    Guid Id,
    string Username,
    string DisplayName,
    string Role,
    string Accent,
    string Status,
    bool IsOnline);

/// <param name="UnreadCount">
/// Unread messages from the other person, counted up to
/// <see cref="UnreadCounts.Cap"/>.
/// </param>
/// <param name="LastMessage">
/// The newest message, so the app can show what it says without loading the
/// conversation: whispers are encrypted, the server has no preview of its own.
/// </param>
public sealed record WhisperConversationDto(
    Guid Id,
    UserSummaryDto OtherUser,
    WhisperMessageDto? LastMessage,
    DateTimeOffset? LastMessageAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastReadAt = null,
    int UnreadCount = 0,
    DisappearingTimerDto? Timer = null);

/// <param name="EncryptedContent">
/// The envelope. Whispers are always end-to-end encrypted; there is no
/// plaintext.
/// </param>
public sealed record WhisperMessageDto(
    Guid Id,
    Guid ConversationId,
    Guid AuthorId,
    string AuthorName,
    string AuthorAccent,
    string AuthorRole,
    string EncryptedContent,
    DateTimeOffset SentAt,
    DateTimeOffset? EditedAt,
    string? ClientNonce,
    IReadOnlyList<AttachmentDto>? Attachments = null,
    Guid? ReplyToMessageId = null,
    IReadOnlyList<ReactionDto>? Reactions = null,
    IReadOnlyList<EncryptedReactionDto>? EncryptedReactions = null,
    DateTimeOffset? ExpiresAt = null);

public sealed record ReadStateDto(
    Guid TargetId,
    bool IsWhisper,
    DateTimeOffset LastReadAt);

/// <summary>
/// One entry of <c>MarkReadMany</c>: a room or whisper read up to
/// <paramref name="ReadUpTo"/> (send time of the newest message shown), or
/// up to now when it is null.
/// </summary>
public sealed record ReadMarkDto(
    Guid TargetId,
    bool IsWhisper,
    DateTimeOffset? ReadUpTo);

public sealed record WhisperPageDto(
    IReadOnlyList<WhisperMessageDto> Messages,
    bool HasMore);

public sealed record ContactDto(
    UserSummaryDto User,
    DateTimeOffset AddedAt);

public sealed record WhisperTypingDto(
    Guid ConversationId,
    Guid UserId,
    string DisplayName);
