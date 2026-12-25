namespace Inferno.Shared.Contracts;

/// <summary>
/// One row of the account's "Geräte und Anmeldungen": an encryption device
/// with the sign-in it currently runs on, or a sign-in without a device (a
/// script, or an app that never set up encryption). Both are ways into the
/// account, so both are in one list, and removing a row ends both.
/// </summary>
/// <param name="DeviceId">The encryption device; null for a sign-in without one.</param>
/// <param name="Name">The device's name, or the program a sign-in without device named (empty when it named none).</param>
/// <param name="IsConfirmed">
/// The account identity has certified the device; false for a sign-in
/// without device.
/// </param>
/// <param name="AddedAt">When the device was registered, or the sign-in made.</param>
/// <param name="LastSeenAt">When the device last registered, or the sign-in last renewed its tokens.</param>
/// <param name="SessionId">
/// The device's most recently active sign-in, or the sign-in of a row
/// without device; null while the device is signed out.
/// </param>
/// <param name="SessionLastSeenAt">When that sign-in last renewed its tokens.</param>
/// <param name="IsCurrent">The row of the sign-in that asks.</param>
public sealed record AccountDeviceDto(
    Guid? DeviceId,
    string Name,
    bool IsConfirmed,
    DateTimeOffset AddedAt,
    DateTimeOffset LastSeenAt,
    Guid? SessionId,
    DateTimeOffset? SessionLastSeenAt,
    bool IsCurrent);

/// <summary>
/// Removes one row of the device list: a device with its keys and every
/// sign-in on it, or a sign-in. Exactly one of both is named.
/// </summary>
/// <param name="SessionId">
/// A sign-in. If it registered a device that no other sign-in uses, the
/// device goes with it: what that sign-in brought along goes too.
/// </param>
public sealed record RemoveAccountDeviceRequest(Guid? DeviceId = null, Guid? SessionId = null);
