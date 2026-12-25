namespace Inferno.Shared.Contracts;

/// <summary>
/// A security-relevant change on the user's own account, pushed to every
/// signed-in device of that user. A device that did not cause the change is
/// how the owner notices a takeover: a new sign-in, a passkey or an
/// encryption key they did not add. The server keeps it until one of the
/// owner's devices marks it handled, so a device that was offline sees it
/// when it connects again.
/// </summary>
/// <param name="Id">
/// The kept notice; 0 for the signals between devices that are only pushed
/// (see <see cref="SecurityNoticeKinds.IsKept"/>).
/// </param>
/// <param name="Kind">One of <see cref="SecurityNoticeKinds"/>.</param>
/// <param name="At">When the change happened (server time).</param>
/// <param name="Detail">Name of the passkey, device or program involved, if any.</param>
/// <param name="SubjectId">ID of the sign-in, passkey or device involved, if any.</param>
/// <param name="ActorSessionId">
/// The sign-in whose request caused the change. Its own device does not show
/// the notice: what one did oneself is no news.
/// </param>
public sealed record SecurityNoticeDto(
    long Id,
    string Kind,
    DateTimeOffset At,
    string? Detail = null,
    Guid? SubjectId = null,
    Guid? ActorSessionId = null);

public static class SecurityNoticeKinds
{
    /// <summary>A new sign-in: <c>SubjectId</c> is its session, <c>Detail</c> the program it signed in with.</summary>
    public const string SignedIn = "signed_in";
    public const string PasskeyAdded = "passkey_added";
    public const string PasskeyRemoved = "passkey_removed";
    public const string TwoFactorEnabled = "two_factor_enabled";
    public const string TwoFactorDisabled = "two_factor_disabled";
    public const string DeviceKeyAdded = "device_key_added";

    /// <summary>
    /// A device (its keys and every sign-in on it) or a sign-in without a
    /// device was removed from the account's device list: <c>SubjectId</c>
    /// is the device, or the sign-in when no device went with it.
    /// </summary>
    public const string DeviceRemoved = "device_removed";

    /// <summary>The account identity key was replaced (all devices holding the previous one were lost).</summary>
    public const string AccountIdentityReplaced = "account_identity_replaced";

    /// <summary>
    /// One of the account's devices handed the identity key over to the
    /// device <c>SubjectId</c>; that device fetches it. Not shown to the user.
    /// </summary>
    public const string IdentityTransferAvailable = "identity_transfer_available";

    /// <summary>A step of the device comparison waits for the device named as subject; nothing to show.</summary>
    public const string DevicePairingMessage = "device_pairing_message";

    /// <summary>
    /// Whether the server keeps a notice of this kind until it is handled.
    /// The two signals between devices are only pushed: they are acted on at
    /// once by the device they name, and that device fetches what waits for
    /// it when it connects.
    /// </summary>
    public static bool IsKept(string kind) => kind is not (IdentityTransferAvailable or DevicePairingMessage);
}
