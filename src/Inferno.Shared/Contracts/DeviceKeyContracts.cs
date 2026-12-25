namespace Inferno.Shared.Contracts;

/// <param name="KemPublicKey">The device's ML-KEM-768 key (<c>HybridKem</c>).</param>
/// <param name="IdentityKey">
/// Only from an account's first device: the identity it created for the
/// account (<c>AccountIdentityCrypto</c>). Every later device receives the
/// identity from one of the others.
/// </param>
/// <param name="IdentitySignature">
/// The identity's certificate for this device (<c>AccountIdentityCrypto.CertifyDevice</c>),
/// if the device holds the identity.
/// </param>
/// <param name="SessionProof">
/// The device's signature over the calling session (see
/// <c>SessionBindingCrypto</c>): only a session that holds the device's
/// keys is listed under it and goes when it is removed.
/// </param>
public sealed record RegisterDeviceKeyRequest(
    Guid DeviceId,
    string Name,
    string PublicKey,
    string SigningPublicKey,
    string KemPublicKey,
    string? IdentityKey = null,
    string? IdentitySignature = null,
    string? SessionProof = null);

/// <param name="AccountIdentityKey">The account's identity public key.</param>
/// <param name="IdentitySignature">
/// The identity's certificate for the device, covering all of its keys;
/// null while no device that holds the identity has confirmed it.
/// </param>
public sealed record DeviceKeyDto(
    Guid DeviceId,
    string Name,
    string PublicKey,
    string SigningPublicKey,
    string KemPublicKey,
    string AccountIdentityKey,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastSeenAt,
    DateTimeOffset? RevokedAt = null,
    string? IdentitySignature = null);

/// <summary>
/// A device of another member, as far as encrypting to it needs: its keys.
/// What the device is called and when it was last used is its owner's
/// business and stays with the owner's own device list.
/// </summary>
public sealed record ChannelDeviceKeyDto(
    Guid UserId,
    Guid DeviceId,
    string PublicKey,
    string SigningPublicKey,
    string KemPublicKey,
    string AccountIdentityKey,
    string? IdentitySignature = null);

/// <summary>A sender key wrapped for one recipient device (<c>E2eeV2Crypto.WrapSenderKey</c>).</summary>
public sealed record SenderKeyShareDto(Guid RecipientDeviceId, string Share);

/// <summary>
/// The shares of one sender key: what the devices of a conversation need to
/// read what <paramref name="SenderDeviceId"/> writes there under
/// <paramref name="KeyId"/>. Sent in parts if there are many devices.
/// </summary>
/// <param name="Ephemeral">
/// A key of a disappearing conversation: it never goes into a vault, and it
/// is bound to the shares (<c>E2eeV2Crypto.EphemeralKind</c>), so the server
/// cannot pass it off as an ordinary one.
/// </param>
public sealed record PutSenderKeyRequest(
    Guid ConversationId,
    Guid SenderDeviceId,
    Guid KeyId,
    IReadOnlyList<SenderKeyShareDto> Shares,
    bool Ephemeral = false);

public sealed record SenderKeyRef(Guid SenderDeviceId, Guid KeyId);

/// <param name="DeviceIds">The asking account's devices whose shares are wanted (its current one and earlier ones).</param>
public sealed record SenderKeyQueryRequest(
    Guid ConversationId,
    IReadOnlyList<SenderKeyRef> Keys,
    IReadOnlyList<Guid> DeviceIds);

public sealed record SenderKeyShareResult(Guid SenderDeviceId, Guid KeyId, Guid RecipientDeviceId, string Share, bool Ephemeral = false);

/// <summary>
/// Replaces the account identity, for an owner who lost every device that
/// held it. Contacts see the change and have to confirm it.
/// </summary>
/// <param name="DeviceId">The calling device; it holds the new identity.</param>
/// <param name="DeviceCertificate">The new identity's certificate for that device.</param>
/// <param name="CurrentPassword">
/// A session alone (a stolen token, an unattended device) must not be
/// enough to take over what the account's contacts trust.
/// </param>
/// <param name="TwoFactorCode">
/// With two-factor authentication on the account, a code from the
/// authenticator or a recovery code: a known password alone is not enough
/// either.
/// </param>
public sealed record ReplaceAccountIdentityRequest(
    string PublicKey,
    Guid DeviceId,
    string DeviceCertificate,
    string CurrentPassword,
    string? TwoFactorCode = null);

public sealed record DeviceCertificateRequest(string Signature);

/// <summary>
/// A device's new receive keys (ECDH and ML-KEM), with the account
/// identity's certificate that covers them and the unchanged signing key.
/// Devices replace them weekly; the private parts of earlier ones go once
/// nothing is left for them.
/// </summary>
public sealed record RotateReceiveKeysRequest(string PublicKey, string KemPublicKey, string IdentitySignature);

/// <summary>
/// A share held for one of the calling account's devices, with what it
/// takes to open it: the conversation, whether it is a whisper, and the
/// sender.
/// </summary>
/// <param name="Id">Ascending; the next page starts after the last one.</param>
public sealed record DeviceShareDto(
    long Id,
    Guid ConversationId,
    bool IsWhisper,
    Guid SenderUserId,
    Guid SenderDeviceId,
    Guid KeyId,
    string Share,
    bool Ephemeral);

/// <summary>Shares a device no longer needs on the server: their keys are in the account's vault.</summary>
public sealed record ReleaseSharesRequest(IReadOnlyList<SenderKeyRef> Keys);

/// <summary>
/// The member list of a private room as its owner signed it
/// (<c>RoomMemberListCrypto</c>): sorted member ids (owner included), the
/// room's invitations (public keys whose code admits a joiner,
/// <c>RoomInviteCrypto</c>) and the accounts the owner removed.
/// </summary>
public sealed record SignedMemberListDto(
    long Version,
    IReadOnlyList<Guid> MemberIds,
    DateTimeOffset SignedAt,
    string Signature,
    IReadOnlyList<string> Tickets,
    IReadOnlyList<Guid> Excluded);

/// <summary>
/// A member's proof that they joined with the room's code: the
/// invitation's signature over their account (<c>RoomInviteCrypto.ProveJoin</c>).
/// </summary>
public sealed record RoomJoinProofDto(Guid UserId, string Ticket, string Proof);

/// <summary>The signed list of a private room and the join proofs of its members: together they say who gets copies.</summary>
public sealed record RoomMembershipDto(SignedMemberListDto List, IReadOnlyList<RoomJoinProofDto> Joins);

/// <summary>The identity key wrapped by <paramref name="FromDeviceId"/> for <paramref name="TargetDeviceId"/>.</summary>
/// <param name="Proof">
/// After scanning the new device's QR code: the proof that the sender read
/// the secret off its screen (<c>DevicePairingCrypto.TransferProof</c>).
/// </param>
public sealed record IdentityTransferRequest(Guid FromDeviceId, Guid TargetDeviceId, string Envelope, string? Proof = null);

public sealed record IdentityTransferDto(Guid FromDeviceId, string Envelope, DateTimeOffset CreatedAt, string? Proof = null);

/// <summary>
/// One step of the comparison between two devices of an account
/// (<c>DevicePairingCrypto</c>). The server only passes it on.
/// </summary>
public sealed record DevicePairingMessageRequest(Guid FromDeviceId, Guid TargetDeviceId, string Payload);

public sealed record DevicePairingMessageDto(Guid FromDeviceId, string Payload, DateTimeOffset CreatedAt);

