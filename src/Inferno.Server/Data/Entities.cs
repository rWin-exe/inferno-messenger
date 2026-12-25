namespace Inferno.Server.Data;

public sealed class User
{
    public Guid Id { get; set; }
    public required string Username { get; set; }
    public required string DisplayName { get; set; }
    public required string PasswordHash { get; set; }
    public required string Role { get; set; }
    public required string Accent { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset? MutedUntil { get; set; }
    public DateTimeOffset? BannedAt { get; set; }
    public string? BanReason { get; set; }
    public string? TotpSecret { get; set; }
    public DateTimeOffset? TotpEnabledAt { get; set; }
    public long? TotpLastUsedStep { get; set; }

    /// <summary>
    /// When the account's sessions were last ended together (password change
    /// or reset, "sign out other devices", detected token theft, ban). Access
    /// tokens are checked against their own session (<see cref="UserSession"/>);
    /// this stamp only voids what was authorized before it and finishes
    /// later: a sign-in whose password was checked meanwhile, a passkey
    /// ceremony.
    /// </summary>
    public DateTimeOffset? SessionsRevokedAt { get; set; }

    /// <summary>
    /// Set when an administrator reset the password: the user signs in with a
    /// temporary password and is asked to choose a new one.
    /// </summary>
    public bool MustChangePassword { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }

    /// <summary>
    /// The account identity key (P-256 SubjectPublicKeyInfo, base64) that
    /// certifies the account's device keys; null until a device created one.
    /// </summary>
    public string? IdentityPublicKey { get; set; }
    public DateTimeOffset? IdentityCreatedAt { get; set; }

    /// <summary>The account's key bundle sealed under its recovery key; the server cannot open it.</summary>
    public string? RecoveryEnvelope { get; set; }
    public DateTimeOffset? RecoveryEnvelopeUpdatedAt { get; set; }

    public ICollection<RefreshToken> RefreshTokens { get; set; } = [];
    public ICollection<Message> Messages { get; set; } = [];
}

/// <summary>
/// One sign-in of an account, the "sid" of its access tokens: made by a
/// password, passkey or registration sign-in, kept across every refresh,
/// ended by signing out, by removal from the device list or when all of the
/// account's sessions end. Every request checks that the session of its
/// token is still active, so ending one takes effect at once.
/// </summary>
public sealed class UserSession
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;

    /// <summary>The encryption device the session registered last (<c>POST /api/e2ee/devices</c>), if any.</summary>
    public Guid? DeviceId { get; set; }

    /// <summary>The program it signed in with, from its User-Agent; empty when it named none.</summary>
    public required string ClientName { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When it signed in or last renewed its tokens.</summary>
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokedReason { get; set; }

    /// <summary>
    /// Access tokens of this session issued before this instant are refused.
    /// Set when the session's owner changes the password or signs out the
    /// other sessions: a copy of an earlier token of this very session stops
    /// working at once too, not only when it expires. Whole seconds, as JWT
    /// "nbf" has them.
    /// </summary>
    public DateTimeOffset? TokensNotBefore { get; set; }
}

/// <summary>
/// A security notice the owner of the account sees (see
/// <c>SecurityNoticeKinds</c>), kept until one of their devices handles
/// it: a device that was offline when it happened sees it on its next
/// connection.
/// </summary>
public sealed class SecurityNotice
{
    public long Id { get; set; }
    public Guid UserId { get; set; }
    public required string Kind { get; set; }
    public string? Detail { get; set; }
    public Guid? SubjectId { get; set; }

    /// <summary>The session whose request caused it; its device does not show it.</summary>
    public Guid? ActorSessionId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class RefreshToken
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;

    /// <summary>The session this token renews; rotation keeps it.</summary>
    public Guid SessionId { get; set; }
    public UserSession Session { get; set; } = null!;
    public required byte[] TokenHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokedReason { get; set; }

    /// <summary>The token this one was rotated into.</summary>
    public Guid? ReplacedById { get; set; }

    /// <summary>
    /// SHA-256 of the client's attempt ID for the rotation. A client that
    /// lost the answer retries with the same ID; a thief replaying the token
    /// does not know it.
    /// </summary>
    public byte[]? RotationAttemptHash { get; set; }
}

public sealed class Channel
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public string Topic { get; set; } = string.Empty;
    public int Position { get; set; }
    public bool IsDefault { get; set; }
    public bool IsPrivate { get; set; }
    public Guid? OwnerId { get; set; }
    public User? Owner { get; set; }

    /// <summary>
    /// SHA-256 of the lookup value of a private room's code
    /// (<c>RoomInviteCrypto.Lookup</c>). The owner's app draws the code; the
    /// server never sees it, and nothing about the room's invitation follows
    /// from this.
    /// </summary>
    public byte[]? JoinCodeHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// The member list the owner last signed (JSON of SignedMemberListDto).
    /// Every private room has one from its creation on; public rooms none.
    /// </summary>
    public string? SignedMemberList { get; set; }

    /// <summary>
    /// The disappearing-message timer of a private room in seconds (0: off),
    /// as the owner last set and signed it; the Timer* columns are null until
    /// a timer was set.
    /// </summary>
    public int TimerSeconds { get; set; }
    public Guid? TimerSetBy { get; set; }
    public DateTimeOffset? TimerSetAt { get; set; }
    public string? TimerSignature { get; set; }

    public ICollection<Message> Messages { get; set; } = [];
    public ICollection<ChannelMember> Members { get; set; } = [];
}

public sealed class Message
{
    public Guid Id { get; set; }
    public Guid ChannelId { get; set; }
    public Channel Channel { get; set; } = null!;
    public Guid AuthorId { get; set; }
    public User Author { get; set; } = null!;
    public required string Content { get; set; }
    public string? EncryptedContent { get; set; }
    public string? ClientNonce { get; set; }
    public Guid? ReplyToMessageId { get; set; }
    public DateTimeOffset SentAt { get; set; }
    public DateTimeOffset? EditedAt { get; set; }

    /// <summary>When the message disappears (the room's timer when it was sent); null when it stays.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>The sender key the envelope names; null for a message in plain text.</summary>
    public Guid? SenderKeyId { get; set; }

    public ICollection<Attachment> Attachments { get; set; } = [];
}

public sealed class Invite
{
    public Guid Id { get; set; }
    public required byte[] CodeHash { get; set; }
    public required string CodeHint { get; set; }
    public Guid CreatedById { get; set; }
    public User CreatedBy { get; set; } = null!;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public int MaxUses { get; set; }
    public int Uses { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class DirectConversation
{
    public Guid Id { get; set; }
    public Guid UserLowId { get; set; }
    public User UserLow { get; set; } = null!;
    public Guid UserHighId { get; set; }
    public User UserHigh { get; set; } = null!;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastMessageAt { get; set; }
    public Guid? LastMessageId { get; set; }

    /// <summary>
    /// The disappearing-message timer in seconds (0: off), as a participant
    /// last set and signed it; the Timer* columns are null until a timer was
    /// set.
    /// </summary>
    public int TimerSeconds { get; set; }
    public Guid? TimerSetBy { get; set; }
    public DateTimeOffset? TimerSetAt { get; set; }
    public string? TimerSignature { get; set; }

    public ICollection<DirectMessage> Messages { get; set; } = [];
}

/// <summary>
/// One change of the disappearing-message timer of a whisper or a private
/// room, kept as the member who made it signed it: the conversation's
/// history shows every change as a line. Exactly one of
/// <see cref="DirectConversationId"/> and <see cref="ChannelId"/> is set, and
/// the change goes with its conversation.
/// </summary>
public sealed class TimerChange
{
    public long Id { get; set; }
    public Guid? DirectConversationId { get; set; }
    public Guid? ChannelId { get; set; }

    /// <summary>0 = off; otherwise one of the timers a member can choose.</summary>
    public int Seconds { get; set; }
    public Guid SetBy { get; set; }

    /// <summary>When it was set, as signed (milliseconds).</summary>
    public DateTimeOffset SetAt { get; set; }
    public required string Signature { get; set; }
}

public sealed class DirectMessage
{
    public Guid Id { get; set; }
    public Guid ConversationId { get; set; }
    public DirectConversation Conversation { get; set; } = null!;
    public Guid AuthorId { get; set; }
    public User Author { get; set; } = null!;
    /// <summary>Whispers are always end-to-end encrypted: the server holds only the envelope.</summary>
    public required string EncryptedContent { get; set; }
    public string? ClientNonce { get; set; }
    public Guid? ReplyToMessageId { get; set; }
    public DateTimeOffset SentAt { get; set; }
    public DateTimeOffset? EditedAt { get; set; }

    /// <summary>When the whisper disappears (the conversation's timer when it was sent); null when it stays.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>The sender key the envelope names.</summary>
    public Guid? SenderKeyId { get; set; }

    public ICollection<Attachment> Attachments { get; set; } = [];
}

public sealed class ReadState
{
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public bool IsWhisper { get; set; }
    public Guid TargetId { get; set; }
    public DateTimeOffset LastReadAt { get; set; }
}

/// <summary>
/// One member's reaction to a message: the emoji in a public room, an
/// envelope (<see cref="EncryptedContent"/>) in a whisper or a private room,
/// where the server does not learn which emoji it is.
/// </summary>
public sealed class MessageReaction
{
    public Guid MessageId { get; set; }
    public bool IsWhisper { get; set; }
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public string? Emoji { get; set; }
    public string? EncryptedContent { get; set; }

    /// <summary>The sender key the envelope names; null for an emoji in plain text.</summary>
    public Guid? SenderKeyId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class Attachment
{
    public Guid Id { get; set; }
    public Guid UploaderId { get; set; }
    public User Uploader { get; set; } = null!;
    public Guid? MessageId { get; set; }
    public Message? Message { get; set; }
    public Guid? DirectMessageId { get; set; }
    public DirectMessage? DirectMessage { get; set; }
    public required string FileName { get; set; }
    public required string ContentType { get; set; }
    public required string StorageName { get; set; }
    public long Size { get; set; }
    public required string Sha256 { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class PasskeyCredential
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public required byte[] CredentialId { get; set; }
    public required byte[] PublicKey { get; set; }
    public uint SignCount { get; set; }
    public Guid AaGuid { get; set; }
    public string Transports { get; set; } = string.Empty;
    public required string Nickname { get; set; }
    public bool IsBackupEligible { get; set; }
    public bool IsBackedUp { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
}

public sealed class DeviceKey
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public required string Name { get; set; }
    public required string PublicKey { get; set; }
    public required string SigningPublicKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }

    /// <summary>
    /// The account identity's certificate for this device, covering all of
    /// its keys; null until a device that holds the identity confirms it.
    /// </summary>
    public string? IdentitySignature { get; set; }

    /// <summary>The device's ML-KEM-768 public key.</summary>
    public required string KemPublicKey { get; set; }
}

/// <summary>
/// A sender key of E2EE v2, wrapped for one recipient device. The server
/// cannot open it; it keeps it for as long as messages written under the
/// key may exist, so that the device can read them again later.
/// </summary>
public sealed class SenderKeyShare
{
    public long Id { get; set; }
    public Guid KeyId { get; set; }
    public Guid ConversationId { get; set; }
    public Guid SenderUserId { get; set; }
    public Guid SenderDeviceId { get; set; }
    public Guid RecipientUserId { get; set; }
    public Guid RecipientDeviceId { get; set; }
    public required string Share { get; set; }

    /// <summary>A key of a disappearing conversation, as its sender declared it; it never goes into a vault.</summary>
    public bool Ephemeral { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// A sender key in an account's vault, sealed under one of the account's
/// vault keys: every confirmed device of the account can read the history
/// with it, the server cannot.
/// </summary>
public sealed class VaultEntry
{
    public long Id { get; set; }
    public Guid UserId { get; set; }
    public Guid ConversationId { get; set; }
    public Guid SenderDeviceId { get; set; }
    public Guid KeyId { get; set; }
    public int Version { get; set; }
    public required string Box { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// A record of an account's vault (the account's verifications): one
/// document per kind, sealed under one of the account's vault keys and
/// replaced as a whole. The server sees its size and when it changed, not
/// what it says.
/// </summary>
public sealed class VaultRecord
{
    public long Id { get; set; }
    public Guid UserId { get; set; }
    public required string Kind { get; set; }

    /// <summary>Counts the writes, from 1; bound to the sealed document.</summary>
    public long Revision { get; set; }

    /// <summary>The vault key version it is sealed under.</summary>
    public int Version { get; set; }
    public required string Box { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One version of an account's vault key, sealed for one of its devices and signed by the account identity.</summary>
public sealed class VaultKeyEnvelope
{
    public long Id { get; set; }
    public Guid UserId { get; set; }
    public int Version { get; set; }
    public Guid DeviceId { get; set; }
    public required string Box { get; set; }
    public required string Signature { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class Contact
{
    public Guid OwnerId { get; set; }
    public User Owner { get; set; } = null!;
    public Guid ContactId { get; set; }
    public User ContactUser { get; set; } = null!;
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class ModerationLog
{
    public Guid Id { get; set; }
    public Guid ActorId { get; set; }
    public User Actor { get; set; } = null!;
    public Guid TargetId { get; set; }
    public User Target { get; set; } = null!;
    public required string Action { get; set; }
    public string? Reason { get; set; }
    public string? Role { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
}

public sealed class RecoveryCode
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    /// <summary>HMAC-SHA256 of the code under the server's recovery code key.</summary>
    public required byte[] CodeHash { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
}

public sealed class ChannelMember
{
    public Guid ChannelId { get; set; }
    public Channel Channel { get; set; } = null!;
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public DateTimeOffset JoinedAt { get; set; }

    /// <summary>
    /// The invitation (<c>RoomInviteCrypto.Ticket</c>) whose code the member
    /// proved when joining. Null for a member the owner added, and after the
    /// code was replaced: the owner's signed list names them then.
    /// </summary>
    public string? JoinTicket { get; set; }

    /// <summary>
    /// The proof itself (<c>RoomInviteCrypto.ProveJoin</c>). Handed to the
    /// room's members, whose apps count the member in only if it holds for
    /// an invitation the owner signed: a member the server adds on its own
    /// has none.
    /// </summary>
    public string? JoinProof { get; set; }
}

/// <summary>
/// A member the owner removed from a private room. The join code alone does
/// not bring them back (it may have been shared where they can still read
/// it); only the owner adding them again does. The owner's signed list
/// excludes them as well, so the members' apps do not count them in even if
/// the server lets them back.
/// </summary>
public sealed class ChannelRemoval
{
    public Guid ChannelId { get; set; }
    public Channel Channel { get; set; } = null!;
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public DateTimeOffset RemovedAt { get; set; }
}
