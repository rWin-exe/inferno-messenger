using System.Security.Cryptography;

namespace Inferno.Client.Services.Keychain;

/// <summary>
/// Keeps the key that seals this device's key store and session in the
/// system's own keychain: DPAPI on Windows, the Keychain on macOS and iOS,
/// the Secret Service on Linux, the Android Keystore on Android. Files on
/// disk then hold only ciphertext; another program that reads them gets
/// nothing without the keychain, which the system guards per user (and on
/// phones per app).
/// </summary>
public interface IDeviceKeyProtector
{
    /// <summary>Where the key lives, for the settings and the log ("Windows DPAPI"); a product name, not translated.</summary>
    string Name { get; }

    /// <summary>
    /// The key stored under <paramref name="name"/>: 32 bytes, created on
    /// first use. Null if the keychain cannot be reached right now (locked,
    /// not running); nothing is created then.
    /// </summary>
    byte[]? GetOrCreateKey(string name);

    /// <summary>Removes the key; what it sealed cannot be read afterwards.</summary>
    void DeleteKey(string name);
}

/// <summary>Chooses the keychain of the platform the app runs on.</summary>
public static class DeviceKeyProtector
{
    private static readonly Lock Gate = new();
    private static bool _detected;
    private static IDeviceKeyProtector? _detectedProtector;

    /// <summary>Set by a mobile head before the app starts: the keychain of that platform.</summary>
    public static IDeviceKeyProtector? Current { get; set; }

    /// <summary>
    /// The keychain for the files in <paramref name="configDirectory"/>, or
    /// null where the system has none (a Linux desktop without a Secret
    /// Service): the files are then protected only by their permissions,
    /// and the app says so.
    /// </summary>
    public static IDeviceKeyProtector? For(string configDirectory)
    {
        if (Current is { } current)
        {
            return current;
        }

        if (OperatingSystem.IsWindows())
        {
            return new DpapiKeyProtector(configDirectory);
        }

        lock (Gate)
        {
            if (!_detected)
            {
                _detectedProtector = OperatingSystem.IsMacOS()
                    ? MacKeychainProtector.TryCreate()
                    : OperatingSystem.IsLinux() ? SecretServiceProtector.TryCreate() : null;
                _detected = true;
            }

            return _detectedProtector;
        }
    }

    /// <summary>
    /// Forgets that no keychain was found, so the next <see cref="For"/>
    /// looks again: the Secret Service may have started after the app.
    /// </summary>
    internal static void DetectAgain()
    {
        lock (Gate)
        {
            if (_detectedProtector is null)
            {
                _detected = false;
            }
        }
    }

    /// <summary>A fresh random key for a keychain entry.</summary>
    internal static byte[] NewKey() => RandomNumberGenerator.GetBytes(32);
}
