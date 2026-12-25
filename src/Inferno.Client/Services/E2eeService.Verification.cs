namespace Inferno.Client.Services;

/// <summary>What became of comparing a whisper's safety number with the contact.</summary>
public enum SafetyNumberCheck
{
    /// <summary>The numbers are the same: the contact counts as verified now.</summary>
    Verified,

    /// <summary>
    /// A code of this conversation with other numbers: someone is in
    /// between, or one side has not accepted a change of the other yet.
    /// </summary>
    Mismatch,

    /// <summary>A safety number code, but of another conversation.</summary>
    OtherConversation,

    /// <summary>Not an Inferno safety number code.</summary>
    NotACode,

    /// <summary>A change of the contact's safety number waits for the owner to accept it; only then can it be verified.</summary>
    ChangePending,

    /// <summary>
    /// The number compared is not the one this device goes by (it changed
    /// meanwhile, or there is none yet): it has to be compared again.
    /// </summary>
    Outdated
}

/// <summary>
/// "Verified": the owner compared the safety number of a whisper with the
/// contact, by reading the digits or by scanning the contact's code. The
/// ledger keeps the identity that was compared (see
/// <see cref="DeviceKeyLedger.MarkVerified"/>), and the account's vault
/// carries it to the account's other devices (see
/// <see cref="SyncVerificationsAsync(CancellationToken)"/>).
/// </summary>
public sealed partial class E2eeService
{
    /// <summary>Raised, on any thread, when <see cref="VerificationOf"/> may tell something else for an account.</summary>
    public event Action? ContactVerificationChanged;

    /// <summary>Whether the owner verified <paramref name="userId"/>. The own account is never verified.</summary>
    public ContactVerification VerificationOf(Guid userId) =>
        userId == session.User?.Id ? ContactVerification.Unverified : _ledger.VerificationOf(userId);

    /// <summary>
    /// The owner compared <paramref name="comparedNumber"/> (the number this
    /// device showed) with the contact's and says they are the same. It
    /// counts only if it is the number of the identity this device uses for
    /// the contact, with no change pending.
    /// </summary>
    public SafetyNumberCheck MarkVerified(Guid peerUserId, string comparedNumber)
    {
        if (_ledger.PendingIdentity(peerUserId) is not null)
        {
            return SafetyNumberCheck.ChangePending;
        }

        var peerPin = _ledger.PinnedIdentity(peerUserId);
        return SafetyNumberWith(peerUserId, peerPin) is { } number &&
               string.Equals(number, comparedNumber, StringComparison.Ordinal)
            ? Verify(peerUserId, peerPin!)
            : SafetyNumberCheck.Outdated;
    }

    /// <summary>
    /// The owner scanned the code the contact's device shows for this
    /// whisper (see <see cref="SafetyNumberCode"/>). The contact counts as
    /// verified only if it holds the same number as this device.
    /// </summary>
    public SafetyNumberCheck VerifyScannedCode(Guid peerUserId, string? scanned)
    {
        var peerPin = _ledger.PinnedIdentity(peerUserId);
        var check = JudgeScannedCode(
            scanned,
            session.User?.Id ?? Guid.Empty,
            peerUserId,
            SafetyNumberWith(peerUserId, peerPin),
            _ledger.PendingIdentity(peerUserId) is not null);
        return check == SafetyNumberCheck.Verified ? Verify(peerUserId, peerPin!) : check;
    }

    /// <summary>
    /// What a scanned code says about <paramref name="number"/>, the safety
    /// number this device goes by with <paramref name="peerId"/> (null: none
    /// yet). Whose code it is comes first; while a change is pending, no
    /// comparison counts.
    /// </summary>
    internal static SafetyNumberCheck JudgeScannedCode(
        string? scanned,
        Guid selfId,
        Guid peerId,
        string? number,
        bool changePending)
    {
        if (!SafetyNumberCode.TryParse(scanned, out _))
        {
            return SafetyNumberCheck.NotACode;
        }

        if (number is null)
        {
            return SafetyNumberCheck.Outdated;
        }

        return SafetyNumberCode.Compare(scanned, selfId, peerId, number) switch
        {
            SafetyNumberMatch.OtherConversation => SafetyNumberCheck.OtherConversation,
            _ when changePending => SafetyNumberCheck.ChangePending,
            SafetyNumberMatch.Match => SafetyNumberCheck.Verified,
            SafetyNumberMatch.Mismatch => SafetyNumberCheck.Mismatch,
            _ => SafetyNumberCheck.Outdated
        };
    }

    /// <summary>The owner takes back that the contact is verified.</summary>
    /// <returns>False when it was not verified.</returns>
    public bool WithdrawVerification(Guid peerUserId)
    {
        if (!_ledger.WithdrawVerification(peerUserId))
        {
            return false;
        }

        PersistKnownDevices();
        NoteVerificationsChanged();
        return true;
    }

    private SafetyNumberCheck Verify(Guid peerUserId, string peerPin)
    {
        if (!_ledger.MarkVerified(peerUserId, peerPin))
        {
            // A change came in between.
            return _ledger.PendingIdentity(peerUserId) is null
                ? SafetyNumberCheck.Outdated
                : SafetyNumberCheck.ChangePending;
        }

        // What the owner just confirmed is on disk before anything else
        // happens, as an accepted change is; the account's other devices
        // learn of it shortly.
        PersistKnownDevices();
        NoteVerificationsChanged();
        return SafetyNumberCheck.Verified;
    }
}
