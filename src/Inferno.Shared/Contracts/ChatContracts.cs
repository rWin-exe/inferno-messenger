namespace Inferno.Shared.Contracts;

public sealed record ReactionDto(
    string Emoji,
    int Count,
    bool ReactedByMe);

/// <summary>
/// One member's reaction to an encrypted message: an envelope only the
/// members can open (<see cref="Inferno.Shared.Crypto.E2eeReactionPayload"/>).
/// </summary>
/// <param name="UpdatedAt">When the server stored it (the reacting device's time is inside).</param>
public sealed record EncryptedReactionDto(
    Guid UserId,
    string EncryptedContent,
    DateTimeOffset UpdatedAt);

/// <summary>
/// A member reacted to an encrypted message, changed or took back the
/// reaction (<paramref name="EncryptedContent"/> null).
/// </summary>
/// <param name="ConversationId">The private room or the whisper.</param>
public sealed record EncryptedReactionUpdateDto(
    Guid MessageId,
    bool IsWhisper,
    Guid ConversationId,
    Guid UserId,
    string? EncryptedContent,
    DateTimeOffset UpdatedAt);

/// <summary>
/// The reactions of a message after someone toggled one. It goes to every
/// member, but <see cref="ReactionDto.ReactedByMe"/> in it describes
/// <paramref name="ActorId"/>: a receiver that is somebody else keeps its own
/// flag (see <see cref="ForViewer"/>).
/// </summary>
/// <param name="ActorEmoji">The actor's reaction after the toggle; null when removed.</param>
public sealed record ReactionUpdateDto(
    Guid MessageId,
    bool IsWhisper,
    IReadOnlyList<ReactionDto> Reactions,
    Guid ActorId,
    string? ActorEmoji = null)
{
    /// <summary>
    /// The reactions as <paramref name="viewerId"/> should see them, given the
    /// emoji the viewer had reacted with before (one reaction per member).
    /// </summary>
    public IReadOnlyList<ReactionDto> ForViewer(Guid? viewerId, string? viewerEmoji) =>
        ActorId != viewerId
            ? Reactions.Select(reaction => reaction with { ReactedByMe = reaction.Emoji == viewerEmoji }).ToArray()
            : Reactions;
}

public sealed record MessageDto(
    Guid Id,
    Guid ChannelId,
    Guid AuthorId,
    string AuthorName,
    string AuthorAccent,
    string AuthorRole,
    string Content,
    DateTimeOffset SentAt,
    DateTimeOffset? EditedAt,
    string? ClientNonce,
    IReadOnlyList<AttachmentDto>? Attachments = null,
    string? EncryptedContent = null,
    Guid? ReplyToMessageId = null,
    IReadOnlyList<ReactionDto>? Reactions = null,
    IReadOnlyList<EncryptedReactionDto>? EncryptedReactions = null,
    DateTimeOffset? ExpiresAt = null);

public sealed record MessagePageDto(
    IReadOnlyList<MessageDto> Messages,
    bool HasMore);

/// <summary>
/// Text/encrypted payload used by the HTTP quick-reply endpoints and by
/// clients that need to send without an active SignalR selection context.
/// </summary>
public sealed record QuickReplyRequest(
    string Content,
    string? ClientNonce = null,
    string? EncryptedContent = null,
    Guid? ReplyToMessageId = null);
