using System.Security.Cryptography;
using System.Text;

namespace Inferno.Client.Services.Keychain;

/// <summary>The system keychain gives no key right now (locked, not started); nothing is read or written.</summary>
public sealed class KeychainUnavailableException(string message) : Exception(message);

/// <summary>
/// Files that hold secrets (the key store, the session, the drafts), sealed
/// with a key from the system keychain (<see cref="IDeviceKeyProtector"/>).
/// Where the system has no keychain they are written as they are, protected
/// by their file permissions only, and the app says so.
/// </summary>
public static class ProtectedFiles
{
    /// <summary>Sealed with the key from the system keychain.</summary>
    public const string Keychain = "keychain";

    /// <summary>Not sealed: the system has no keychain.</summary>
    public const string Plain = "none";

    /// <summary>The keychain entry of one configuration directory (several profiles of one user do not share it).</summary>
    public static string KeyName(string configDirectory) =>
        "store-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(configDirectory)))))[..16];

    /// <summary>The content as it goes into the file, and how it is protected.</summary>
    /// <exception cref="KeychainUnavailableException">
    /// There is a keychain, but it gives no key right now: rather than
    /// writing the secrets unsealed, nothing is written.
    /// </exception>
    public static (string Protection, string Payload) Seal(AppPaths paths, string content, string purpose)
    {
        if (paths.KeyProtector is not { } protector)
        {
            return (Plain, content);
        }

        return (Keychain, SealedFile.Seal(KeyOf(paths, protector, fresh: false), content, purpose));
    }

    /// <summary>The content of a file, or null if it cannot be opened (another key, another purpose, changed).</summary>
    /// <exception cref="KeychainUnavailableException">The file is sealed and the keychain gives no key right now.</exception>
    public static string? Open(AppPaths paths, string? protection, string payload, string purpose)
    {
        if (string.Equals(protection, Plain, StringComparison.Ordinal))
        {
            return payload;
        }

        if (!string.Equals(protection, Keychain, StringComparison.Ordinal))
        {
            return null;
        }

        if (paths.KeyProtector is null)
        {
            paths.LookForKeyProtectorAgain();
        }

        var protector = paths.KeyProtector
                        ?? throw new KeychainUnavailableException("The file is sealed, but no keychain can be reached.");
        // The key in memory first; should it not open the file, the one the
        // keychain holds now.
        return SealedFile.Open(KeyOf(paths, protector, fresh: false), payload, purpose)
               ?? SealedFile.Open(KeyOf(paths, protector, fresh: true), payload, purpose);
    }

    /// <summary>
    /// The key of this configuration directory. Asked from the keychain once
    /// and then kept in memory with the keys it protects: every save would
    /// otherwise go to the keychain (on macOS, after an update, each time
    /// with a question to the user).
    /// </summary>
    private static byte[] KeyOf(AppPaths paths, IDeviceKeyProtector protector, bool fresh)
    {
        lock (paths.KeychainKeyGate)
        {
            if (!fresh && paths.KeychainKey is { } known)
            {
                return known;
            }

            var key = protector.GetOrCreateKey(KeyName(paths.ConfigDirectory))
                      ?? throw new KeychainUnavailableException($"{protector.Name} gives no key right now.");
            paths.KeychainKey = key;
            return key;
        }
    }
}
