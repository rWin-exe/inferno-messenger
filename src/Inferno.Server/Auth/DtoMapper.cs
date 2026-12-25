using Inferno.Server.Data;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Auth;

public static class DtoMapper
{
    public static UserDto ToUserDto(User user) => new(
        user.Id,
        user.Username,
        user.DisplayName,
        user.Role,
        user.Accent,
        user.Status,
        user.CreatedAt,
        user.TotpEnabledAt is not null,
        user.MustChangePassword);

    public static ChannelDto ToChannelDto(Channel channel) => new(
        channel.Id,
        channel.Name,
        channel.Topic,
        channel.Position,
        channel.IsDefault,
        channel.CreatedAt,
        channel.IsPrivate,
        channel.OwnerId,
        Timer: ToTimerDto(channel));

    /// <summary>The disappearing-message timer of a private room as its owner signed it; null if none was ever set.</summary>
    public static DisappearingTimerDto? ToTimerDto(Channel channel) =>
        channel.IsPrivate
            ? ToTimerDto(channel.TimerSeconds, channel.TimerSetBy, channel.TimerSetAt, channel.TimerSignature)
            : null;

    /// <summary>The disappearing-message timer of a whisper as a participant signed it; null if none was ever set.</summary>
    public static DisappearingTimerDto? ToTimerDto(DirectConversation conversation) =>
        ToTimerDto(conversation.TimerSeconds, conversation.TimerSetBy, conversation.TimerSetAt, conversation.TimerSignature);

    private static DisappearingTimerDto? ToTimerDto(int seconds, Guid? setBy, DateTimeOffset? setAt, string? signature) =>
        setAt is { } at && setBy is { } by && signature is not null
            ? new DisappearingTimerDto(seconds, by, at, signature)
            : null;

    public static MessageDto ToMessageDto(
        Message message,
        IReadOnlyList<ReactionDto>? reactions = null,
        IReadOnlyList<EncryptedReactionDto>? encryptedReactions = null) => new(
        message.Id,
        message.ChannelId,
        message.AuthorId,
        message.Author.DisplayName,
        message.Author.Accent,
        message.Author.Role,
        message.Content,
        message.SentAt,
        message.EditedAt,
        // Encrypted messages sign this nonce in, and readers check it against
        // the stored one. Live deliveries always carried it; history and
        // search did not, so every encrypted room message loaded later was
        // flagged as replayed. Whispers carry it the same way.
        message.ClientNonce,
        message.Attachments.Select(ToAttachmentDto).ToArray(),
        message.EncryptedContent,
        message.ReplyToMessageId,
        reactions,
        encryptedReactions,
        message.ExpiresAt);

    public static AttachmentDto ToAttachmentDto(Attachment attachment) => new(
        attachment.Id,
        attachment.FileName,
        attachment.ContentType,
        attachment.Size,
        attachment.Sha256,
        attachment.CreatedAt);

    public static PasskeySummaryDto ToPasskeySummaryDto(PasskeyCredential passkey) => new(
        passkey.Id,
        passkey.Nickname,
        passkey.CreatedAt,
        passkey.LastUsedAt);

    public static DeviceKeyDto ToDeviceKeyDto(DeviceKey key, string accountIdentityKey) => new(
        key.Id,
        key.Name,
        key.PublicKey,
        key.SigningPublicKey,
        key.KemPublicKey,
        accountIdentityKey,
        key.CreatedAt,
        key.LastSeenAt,
        key.RevokedAt,
        key.IdentitySignature);

    public static ChannelDeviceKeyDto ToChannelDeviceKeyDto(DeviceKey key, string accountIdentityKey) => new(
        key.UserId,
        key.Id,
        key.PublicKey,
        key.SigningPublicKey,
        key.KemPublicKey,
        accountIdentityKey,
        key.IdentitySignature);

    public static UserSummaryDto ToUserSummary(User user, bool isOnline) => new(
        user.Id,
        user.Username,
        user.DisplayName,
        user.Role,
        user.Accent,
        user.Status,
        isOnline);

    public static WhisperMessageDto ToWhisperMessage(
        DirectMessage message,
        IReadOnlyList<ReactionDto>? reactions = null,
        IReadOnlyList<EncryptedReactionDto>? encryptedReactions = null) => new(
        message.Id,
        message.ConversationId,
        message.AuthorId,
        message.Author.DisplayName,
        message.Author.Accent,
        message.Author.Role,
        message.EncryptedContent,
        message.SentAt,
        message.EditedAt,
        message.ClientNonce,
        message.Attachments.Select(ToAttachmentDto).ToArray(),
        message.ReplyToMessageId,
        reactions,
        encryptedReactions,
        message.ExpiresAt);

    public static PresenceUserDto ToPresenceDto(
        User user,
        DateTimeOffset onlineSince,
        Guid? voiceChannelId = null,
        bool selfMuted = false,
        bool selfDeafened = false) => new(
        user.Id,
        user.Username,
        user.DisplayName,
        user.Role,
        user.Accent,
        user.Status,
        voiceChannelId,
        selfMuted,
        selfDeafened,
        VoiceKeyMissing: false,
        onlineSince);
}
