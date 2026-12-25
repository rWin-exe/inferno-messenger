using System.Security.Cryptography;
using System.Text;
using Inferno.Shared.Crypto;

namespace Inferno.Client.Services;

/// <summary>One device as the server lists it, with the identity it lists for the device's account.</summary>
/// <param name="IdentityKey">The account identity key the server lists for the account.</param>
/// <param name="IdentitySignature">That identity's certificate for this device, if any.</param>
/// <param name="IsRevoked">The device was revoked (it is listed for verifying older messages).</param>
public readonly record struct DeviceKeyRef(
    Guid DeviceId,
    string PublicKey,
    string SigningPublicKey,
    string KemPublicKey,
    string IdentityKey,
    string? IdentitySignature = null,
    bool IsRevoked = false)
{
    /// <summary>The ledger entry for the identity this device names.</summary>
    public string IdentityPin => DeviceKeyLedger.IdentityPinOf(IdentityKey);
}

public enum SenderStatus
{
    /// <summary>Certified by the identity accepted for the account.</summary>
    Accepted,

    /// <summary>Certified by another identity: a change the user has to accept first.</summary>
    IdentityChanged,

    /// <summary>No valid certificate of the identity it names: nothing it signed counts.</summary>
    NotCertified
}

/// <summary>Whether the owner of this account compared the safety number with a contact.</summary>
public enum ContactVerification
{
    /// <summary>Never compared, or the comparison was taken back: trusted on first use only.</summary>
    Unverified,

    /// <summary>Compared, and the identity is still the one that was compared.</summary>
    Verified,

    /// <summary>Compared once, but the identity changed since (or a change waits to be accepted).</summary>
    Changed
}

/// <summary>
/// What the owner last said about a contact, on one of the account's
/// devices: the identity whose safety number was compared (its ledger
/// entry, see <see cref="DeviceKeyLedger.IdentityPinOf"/>), or null once the
/// verification was taken back; and when. A verification taken back is
/// kept, so that taking back reaches the account's other devices.
/// </summary>
/// <param name="Accepted">
/// The identity the owner accepted after the compared one changed, without
/// comparing again; null while the compared one is in use. The contact is
/// <see cref="ContactVerification.Changed"/> then, on every device of the
/// account, and none of them goes back to the compared identity unasked.
/// </param>
public readonly record struct VerificationEntry(string? Pin, DateTimeOffset At, string? Accepted = null)
{
    public bool IsWithdrawn => Pin is null;

    /// <summary>The identity the owner goes by: the accepted one after a change, else the compared one; null once taken back.</summary>
    public string? Current => Pin is null ? null : Accepted ?? Pin;

    /// <summary>The entry as it is kept: no accepted identity beside a verification taken back, or equal to the compared one.</summary>
    public VerificationEntry Normalized() =>
        this with
        {
            At = At.ToUniversalTime(),
            Accepted = Pin is null || string.Equals(Accepted, Pin, StringComparison.Ordinal) ? null : Accepted
        };
}

/// <summary>What taking in the verifications of the account's other devices changed.</summary>
/// <param name="Changed">Accounts whose entry changed.</param>
/// <param name="Accepted">Accounts whose accepted identity is now the one verified elsewhere.</param>
public sealed record VerificationMerge(IReadOnlyList<Guid> Changed, IReadOnlyList<Guid> Accepted);

/// <summary>
/// Remembers the identity of each account this device has accepted, and
/// the identity the owner verified by comparing the safety number.
/// </summary>
/// <remarks>
/// <para>
/// Which devices an account has comes from the server. A device counts (it
/// gets copies, and what it signs is shown as the account's) only with a
/// certificate of the account's identity (<see cref="AccountIdentityCrypto"/>)
/// that covers all of its keys. Without a memory of the identity, a server
/// could put in an identity of its own and certify devices with it.
/// </para>
/// <para>
/// The first look at an account accepts the identity the server names
/// (trust on first use; comparing the safety number is what verifies it).
/// From then on, devices under another identity are a change the user has
/// to accept. Until then nothing is encrypted for the account and nothing
/// it sends under the new identity is shown. The own account is accepted
/// with the identity this device holds.
/// </para>
/// <para>
/// Verified is a separate entry: the identity whose safety number the owner
/// compared. Only the accepted identity can be verified, and only while no
/// change is pending, so that what was compared is what this device uses.
/// The entry stays when the identity changes: the account is then
/// <see cref="ContactVerification.Changed"/> until it is verified again or
/// the verification is taken back. A change never passes for verified.
/// </para>
/// <para>
/// The entries follow the account: every device of it takes in what the
/// others verified or took back (<see cref="MergeVerifications"/>, newer
/// wins). A verification made elsewhere is the owner's word on the
/// contact's identity, so it decides what this device accepts: a change to
/// exactly that identity is accepted, and on the first look at the contact
/// another identity is not taken on trust (<see cref="Introduce"/>).
/// </para>
/// </remarks>
public sealed class DeviceKeyLedger
{
    private const int MaxRememberedCertificates = 4096;

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, string> _accepted = [];
    private readonly Dictionary<Guid, VerificationEntry> _verified = [];
    private readonly Dictionary<Guid, string> _pending = [];
    private readonly HashSet<string> _certified = new(StringComparer.Ordinal);

    public DeviceKeyLedger(
        IReadOnlyDictionary<Guid, string>? accepted = null,
        IReadOnlyDictionary<Guid, VerificationEntry>? verifications = null)
    {
        foreach (var (userId, pin) in accepted ?? new Dictionary<Guid, string>())
        {
            _accepted[userId] = pin;
        }

        foreach (var (userId, entry) in verifications ?? new Dictionary<Guid, VerificationEntry>())
        {
            if (entry.Pin is null || entry.Pin.Length > 0)
            {
                _verified[userId] = entry.Normalized();
            }
        }
    }

    /// <summary>The clock of verifications; replaceable in tests.</summary>
    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>Raised after the accepted or the verified identities changed: what <see cref="Snapshot"/> returns is worth saving.</summary>
    public event Action? SnapshotChanged;

    /// <summary>Raised after an identity change was seen, and after pending changes were accepted.</summary>
    public event Action? PendingChanged;

    /// <summary>
    /// Raised when <see cref="VerificationOf"/> may tell something else for
    /// an account: verified, taken back, or a change of a verified identity
    /// seen or accepted.
    /// </summary>
    public event Action? VerificationChanged;

    /// <summary>Accounts whose identity changed and has not been accepted.</summary>
    public IReadOnlyCollection<Guid> PendingUsers
    {
        get
        {
            lock (_gate)
            {
                return [.. _pending.Keys];
            }
        }
    }

    /// <summary>The ledger entry of an identity: its fingerprint; empty for a key that is none.</summary>
    internal static string IdentityPinOf(string? identityKey)
    {
        if (string.IsNullOrWhiteSpace(identityKey))
        {
            return string.Empty;
        }

        try
        {
            return AccountIdentityCrypto.Fingerprint(identityKey);
        }
        catch (FormatException)
        {
            return string.Empty;
        }
    }

    /// <summary>The identity accepted for the account, as a ledger entry, or null.</summary>
    public string? PinnedIdentity(Guid userId)
    {
        lock (_gate)
        {
            return _accepted.GetValueOrDefault(userId);
        }
    }

    /// <summary>True once an identity has been accepted for the account.</summary>
    public bool IsKnown(Guid userId)
    {
        lock (_gate)
        {
            return _accepted.ContainsKey(userId);
        }
    }

    /// <summary>The identity of a change seen for the account and not accepted yet, as a ledger entry, or null.</summary>
    public string? PendingIdentity(Guid userId)
    {
        lock (_gate)
        {
            return _pending.GetValueOrDefault(userId);
        }
    }

    /// <summary>Whether the owner verified the account, and whether that still holds.</summary>
    public ContactVerification VerificationOf(Guid userId)
    {
        lock (_gate)
        {
            if (!_verified.TryGetValue(userId, out var entry) || entry.Pin is not { } verified)
            {
                return ContactVerification.Unverified;
            }

            if (_pending.ContainsKey(userId))
            {
                return ContactVerification.Changed;
            }

            // Verified on another device of the account and not looked at
            // here yet: the first look takes exactly the identity the owner
            // goes by (see Introduce), anything else is a change.
            var current = _accepted.TryGetValue(userId, out var accepted) ? accepted : entry.Current;
            return string.Equals(current, verified, StringComparison.Ordinal)
                ? ContactVerification.Verified
                : ContactVerification.Changed;
        }
    }

    /// <summary>
    /// The owner compared the safety number of <paramref name="identityPin"/>
    /// with the contact. Taken only for the identity accepted for the
    /// account and only while no change is pending: a number compared for
    /// any other identity says nothing about the one this device uses.
    /// </summary>
    /// <returns>False when it was not taken.</returns>
    public bool MarkVerified(Guid userId, string identityPin)
    {
        lock (_gate)
        {
            if (identityPin.Length == 0 ||
                _pending.ContainsKey(userId) ||
                !string.Equals(_accepted.GetValueOrDefault(userId), identityPin, StringComparison.Ordinal))
            {
                return false;
            }

            var known = _verified.TryGetValue(userId, out var previous);
            if (known && string.Equals(previous.Pin, identityPin, StringComparison.Ordinal) && previous.Accepted is null)
            {
                return true;
            }

            _verified[userId] = new VerificationEntry(identityPin, NextTime(known ? previous : null));
        }

        SnapshotChanged?.Invoke();
        VerificationChanged?.Invoke();
        return true;
    }

    /// <summary>The owner takes the verification back: the account is unverified again, whatever its identity.</summary>
    /// <returns>False when the account was not verified.</returns>
    public bool WithdrawVerification(Guid userId)
    {
        lock (_gate)
        {
            if (!_verified.TryGetValue(userId, out var previous) || previous.IsWithdrawn)
            {
                return false;
            }

            // Kept as taken back, so that the account's other devices learn of it.
            _verified[userId] = new VerificationEntry(null, NextTime(previous));
        }

        SnapshotChanged?.Invoke();
        VerificationChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// The time of a new entry: now, but always after the entry it replaces,
    /// so that a decision taken after another one wins over it even where
    /// the clocks of the account's devices disagree.
    /// </summary>
    private DateTimeOffset NextTime(VerificationEntry? previous)
    {
        var now = Clock().ToUniversalTime();
        if (previous is not { At: var at } || at < now)
        {
            return now;
        }

        return at == DateTimeOffset.MaxValue ? at : at.AddTicks(1);
    }

    /// <summary>
    /// Takes in what the account's other devices verified, accepted or took
    /// back: per account the newer entry wins (<see cref="VerificationDocument.Newer"/>).
    /// An entry that wins here is the owner's latest word on that contact:
    /// if this device accepted another identity for it than the one the
    /// owner goes by (<see cref="VerificationEntry.Current"/>), or a change
    /// to exactly that identity waits, that identity becomes the accepted
    /// one, for this account only. Devices under any other identity are then
    /// a change the owner has to accept.
    /// </summary>
    public VerificationMerge MergeVerifications(IReadOnlyDictionary<Guid, VerificationEntry> incoming)
    {
        var changed = new List<Guid>();
        var accepted = new List<Guid>();
        var pendingChanged = false;
        lock (_gate)
        {
            foreach (var (userId, entry) in incoming)
            {
                var theirs = entry.Normalized();
                if (theirs.Pin is { Length: 0 } ||
                    (_verified.TryGetValue(userId, out var ours) && VerificationDocument.Newer(ours, theirs) == ours))
                {
                    continue;
                }

                _verified[userId] = theirs;
                changed.Add(userId);
                if (theirs.Current is not { } pin)
                {
                    continue;
                }

                var adopted = false;
                if (_accepted.TryGetValue(userId, out var current) && !string.Equals(current, pin, StringComparison.Ordinal))
                {
                    _accepted[userId] = pin;
                    adopted = true;
                }

                if (string.Equals(_pending.GetValueOrDefault(userId), pin, StringComparison.Ordinal))
                {
                    _pending.Remove(userId);
                    pendingChanged = true;
                    adopted = true;
                }

                if (adopted)
                {
                    accepted.Add(userId);
                }
            }
        }

        if (changed.Count > 0)
        {
            SnapshotChanged?.Invoke();
            VerificationChanged?.Invoke();
        }

        if (pendingChanged)
        {
            PendingChanged?.Invoke();
        }

        return new VerificationMerge(changed, accepted);
    }

    /// <summary>Every account's entry, verifications taken back included.</summary>
    public Dictionary<Guid, VerificationEntry> Verifications()
    {
        lock (_gate)
        {
            return new Dictionary<Guid, VerificationEntry>(_verified);
        }
    }

    /// <summary>The own account: the identity this device holds is the one it accepts.</summary>
    public void SetOwnIdentity(Guid userId, string identityKey)
    {
        var pin = IdentityPinOf(identityKey);
        if (pin.Length == 0)
        {
            return;
        }

        bool changed;
        lock (_gate)
        {
            changed = !string.Equals(_accepted.GetValueOrDefault(userId), pin, StringComparison.Ordinal);
            _accepted[userId] = pin;
            _pending.Remove(userId);
        }

        if (changed)
        {
            SnapshotChanged?.Invoke();
        }
    }

    /// <summary>
    /// The first look at an account: the identity the server names for it
    /// is accepted, if it certifies at least one of the listed devices.
    /// Changes nothing for an account that is known. If the owner verified
    /// another identity for the account (on any of the account's devices),
    /// the server's is not taken on trust: the verified one counts as
    /// accepted, and the server's is a change the owner has to accept.
    /// </summary>
    public void Introduce(Guid userId, IEnumerable<DeviceKeyRef> everyDevice)
    {
        if (IsKnown(userId))
        {
            return;
        }

        var devices = everyDevice as IReadOnlyCollection<DeviceKeyRef> ?? everyDevice.ToArray();
        var identity = devices
            .GroupBy(device => device.IdentityKey, StringComparer.Ordinal)
            .OrderByDescending(group => group.Count())
            .Select(group => group.Key)
            .FirstOrDefault();
        if (identity is null || !devices.Any(device => device.IdentityKey == identity && IsCertified(userId, device)))
        {
            return;
        }

        var pin = IdentityPinOf(identity);
        var disagrees = false;
        lock (_gate)
        {
            if (_accepted.ContainsKey(userId))
            {
                return;
            }

            if (_verified.TryGetValue(userId, out var verification) &&
                verification.Current is { } owners &&
                !string.Equals(owners, pin, StringComparison.Ordinal))
            {
                // The server names another identity than the one the owner
                // compared (or accepted after it changed): nothing is
                // encrypted for it until the owner decides, so that a new
                // device of the owner cannot be given another identity than
                // the owner's other devices.
                _accepted[userId] = owners;
                _pending[userId] = pin;
                disagrees = true;
            }
            else
            {
                _accepted[userId] = pin;
            }
        }

        SnapshotChanged?.Invoke();
        if (disagrees)
        {
            PendingChanged?.Invoke();
            VerificationChanged?.Invoke();
        }
    }

    /// <summary>
    /// The devices to encrypt for: those with a valid certificate of the
    /// identity they name. Devices under another identity than the accepted
    /// one stay in, so that <see cref="Check"/> reports the change instead of
    /// the account silently getting nothing.
    /// </summary>
    public IReadOnlyList<DeviceKeyRef> Usable(Guid userId, IEnumerable<DeviceKeyRef> devices)
    {
        var list = devices as IReadOnlyList<DeviceKeyRef> ?? devices.ToArray();
        Introduce(userId, list);
        return list.Where(device => IsCertified(userId, device)).ToArray();
    }

    /// <summary>
    /// True when every device in <paramref name="devices"/> has a valid
    /// certificate of the identity accepted for the account. A device under
    /// another identity, validly certified by it, is noted as a change the
    /// user has to accept.
    /// </summary>
    public bool Check(Guid userId, IEnumerable<DeviceKeyRef> devices)
    {
        var pinned = PinnedIdentity(userId);
        var accepted = pinned is not null;
        string? changed = null;
        foreach (var device in devices)
        {
            if (!IsCertified(userId, device))
            {
                accepted = false;
            }
            else if (!string.Equals(device.IdentityPin, pinned, StringComparison.Ordinal))
            {
                accepted = false;
                changed ??= pinned is null ? null : device.IdentityPin;
            }
        }

        if (changed is not null)
        {
            bool raise;
            bool wasVerified;
            lock (_gate)
            {
                raise = !string.Equals(_pending.GetValueOrDefault(userId), changed, StringComparison.Ordinal);
                wasVerified = IsVerifiedLocked(userId);
                _pending[userId] = changed;
            }

            if (raise)
            {
                PendingChanged?.Invoke();
                if (wasVerified)
                {
                    VerificationChanged?.Invoke();
                }
            }
        }

        return accepted;
    }

    /// <summary>
    /// Whether what <paramref name="sender"/> signed counts as the account's.
    /// <paramref name="everyDevice"/> is what the server lists for the
    /// account: on the first look at it, its identity is accepted from there.
    /// </summary>
    public SenderStatus JudgeSender(Guid userId, DeviceKeyRef sender, IEnumerable<DeviceKeyRef> everyDevice)
    {
        Introduce(userId, everyDevice.Append(sender).ToArray());
        if (Check(userId, [sender]))
        {
            return SenderStatus.Accepted;
        }

        return IsCertified(userId, sender) ? SenderStatus.IdentityChanged : SenderStatus.NotCertified;
    }

    /// <summary>
    /// The user has looked at the change: exactly the identities that were
    /// seen become accepted (not whatever the server lists by now).
    /// Accepting a change is not comparing the new number: a verified
    /// account stays <see cref="ContactVerification.Changed"/>, unless the
    /// identity accepted now is the very one that was verified. For a
    /// verified account the accepted identity goes into its entry
    /// (<see cref="VerificationEntry.Accepted"/>), so that the account's
    /// other devices go by it too.
    /// </summary>
    public bool AcceptPending()
    {
        bool verifiedAmongThem;
        lock (_gate)
        {
            if (_pending.Count == 0)
            {
                return false;
            }

            verifiedAmongThem = false;
            foreach (var (userId, pin) in _pending)
            {
                _accepted[userId] = pin;
                if (!_verified.TryGetValue(userId, out var entry) || entry.IsWithdrawn)
                {
                    continue;
                }

                verifiedAmongThem = true;
                var decided = (entry with { Accepted = pin }).Normalized();
                if (!string.Equals(decided.Accepted, entry.Accepted, StringComparison.Ordinal))
                {
                    _verified[userId] = decided with { At = NextTime(entry) };
                }
            }

            _pending.Clear();
        }

        SnapshotChanged?.Invoke();
        PendingChanged?.Invoke();
        if (verifiedAmongThem)
        {
            VerificationChanged?.Invoke();
        }

        return true;
    }

    /// <summary>
    /// The accepted identities and the verifications (those taken back
    /// included), for saving; in one step, so that they fit together.
    /// </summary>
    public (Dictionary<Guid, string> Accepted, Dictionary<Guid, VerificationEntry> Verifications) Snapshot()
    {
        lock (_gate)
        {
            return (new Dictionary<Guid, string>(_accepted), new Dictionary<Guid, VerificationEntry>(_verified));
        }
    }

    /// <summary>Whether the account has a verification that was not taken back; under <see cref="_gate"/>.</summary>
    private bool IsVerifiedLocked(Guid userId) =>
        _verified.TryGetValue(userId, out var entry) && !entry.IsWithdrawn;

    /// <summary>Whether the identity the device names certified it, with all of its keys.</summary>
    private bool IsCertified(Guid userId, DeviceKeyRef device)
    {
        if (device.IdentitySignature is null)
        {
            return false;
        }

        var cacheKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(
            '\n',
            userId.ToString("N"),
            device.DeviceId.ToString("N"),
            device.PublicKey,
            device.SigningPublicKey,
            device.KemPublicKey,
            device.IdentityKey,
            device.IdentitySignature))));
        lock (_gate)
        {
            if (_certified.Contains(cacheKey))
            {
                return true;
            }
        }

        if (!AccountIdentityCrypto.IsCertified(
                device.IdentityKey,
                device.IdentitySignature,
                userId,
                device.DeviceId,
                device.PublicKey,
                device.SigningPublicKey,
                device.KemPublicKey))
        {
            return false;
        }

        lock (_gate)
        {
            if (_certified.Count >= MaxRememberedCertificates)
            {
                _certified.Clear();
            }

            _certified.Add(cacheKey);
        }

        return true;
    }
}
