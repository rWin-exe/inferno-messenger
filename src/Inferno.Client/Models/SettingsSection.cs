namespace Inferno.Client.Models;

/// <summary>
/// A part of the settings the app can open them at: a security notice
/// leads to what it is about, the guide for a lost device to its next step.
/// </summary>
public enum SettingsSection
{
    /// <summary>The settings as they open by themselves.</summary>
    General,

    /// <summary>The security page, at its top.</summary>
    Security,

    /// <summary>„Geräte und Anmeldungen“.</summary>
    Devices,

    /// <summary>The fields to change the password.</summary>
    Password,

    /// <summary>The field for the recovery key on a device that waits for confirmation.</summary>
    RecoveryKey,

    TwoFactor,

    Passkeys
}
