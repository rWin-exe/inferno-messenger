namespace Inferno.Shared.Contracts;

/// <summary>A sender key in the account's vault (<c>AccountVaultCrypto.SealEntry</c>).</summary>
public sealed record VaultEntryDto(Guid ConversationId, Guid SenderDeviceId, Guid KeyId, int Version, string Box);

/// <param name="DeviceId">The calling device; it has to be an active device of the account.</param>
public sealed record PutVaultEntriesRequest(Guid DeviceId, IReadOnlyList<VaultEntryDto> Entries);

public sealed record VaultEntryQueryRequest(Guid ConversationId, IReadOnlyList<SenderKeyRef> Keys);

/// <summary>
/// A vault key sealed for one device of the account, with the account
/// identity's signature (<c>AccountVaultCrypto.SealVaultKey</c>).
/// </summary>
public sealed record VaultKeyEnvelopeDto(int Version, Guid DeviceId, string Box, string Signature);

/// <summary>The newest vault key version of the account and the devices it was sealed for.</summary>
public sealed record VaultKeyStateDto(int Version, IReadOnlyList<Guid> Devices);

/// <summary>A new version of the vault key, sealed for every active device of the account.</summary>
/// <param name="DeviceId">The calling device; it has to be an active device of the account.</param>
/// <param name="Recovery">
/// With a new version (and only then): the next revision of the record of
/// the recovery key, sealed under the new version, with the recovery
/// envelope. The server stores all of it in one step.
/// </param>
public sealed record PutVaultKeyRequest(
    Guid DeviceId,
    int Version,
    IReadOnlyList<VaultKeyEnvelopeDto> Envelopes,
    PutVaultRecordRequest? Recovery = null);

/// <summary>
/// The account's key bundle sealed under its recovery key
/// (<c>AccountVaultCrypto.SealRecovery</c>). It is written only together
/// with the vault record <see cref="VaultRecordKinds.Recovery"/>, which
/// tells the account's devices which recovery key it is sealed under.
/// </summary>
public sealed record RecoveryEnvelopeDto(string Envelope, DateTimeOffset UpdatedAt);

/// <summary>
/// A record of the account's vault (<c>AccountVaultCrypto.SealRecord</c>):
/// one document per kind, replaced as a whole. The server sees its size and
/// when it changed.
/// </summary>
/// <param name="Revision">Counts the writes, from 1; bound to the sealed document.</param>
/// <param name="Version">The vault key version it is sealed under.</param>
public sealed record VaultRecordDto(string Kind, long Revision, int Version, string Box, DateTimeOffset UpdatedAt);

/// <summary>A new revision of a vault record, sealed under the account's current vault key.</summary>
/// <param name="DeviceId">The calling device; it has to be an active, confirmed device of the account.</param>
/// <param name="ExpectedRevision">
/// The revision the device read (0: none). The server stores the record as
/// the next revision only while it still holds this one, else it answers
/// <c>vault_record_outdated</c>.
/// </param>
/// <param name="RecoveryEnvelope">
/// Only and always for <see cref="VaultRecordKinds.Recovery"/>: the
/// account's key bundle sealed under the recovery key the record names. The
/// server stores both in one step, so that the envelope always opens with
/// the key the account's devices know.
/// </param>
public sealed record PutVaultRecordRequest(Guid DeviceId, long ExpectedRevision, int Version, string Box, string? RecoveryEnvelope = null);

/// <summary>A device of the account stored a new revision of a vault record (realtime event).</summary>
public sealed record VaultRecordChangedDto(string Kind, long Revision);

/// <summary>The kinds of vault records the server keeps.</summary>
public static class VaultRecordKinds
{
    /// <summary>The account's verifications: whose safety number the owner compared.</summary>
    public const string Trust = "trust";

    /// <summary>The account's recovery key: which one is current, since when and why, and whether the owner keeps it.</summary>
    public const string Recovery = "recovery";

    public static bool IsKnown(string? kind) => kind is Trust or Recovery;
}

/// <summary>Asks the server whether the password is right, before the app shows something that needs it.</summary>
public sealed record PasswordCheckRequest(string CurrentPassword);
