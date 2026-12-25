using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Inferno.Server.Data;

namespace Inferno.Server.Auth;

/// <summary>
/// Hashes 2FA recovery codes with a server-side key. A recovery code carries
/// 40 bits; stored as a plain SHA-256 it could be brute-forced offline from a
/// copy of the database alone (for example a snapshot in <c>backups/</c>).
/// With the key (kept in <c>secrets/</c>, like the data protection keys that
/// guard the TOTP secret) a database copy is not enough.
/// </summary>
public sealed class RecoveryCodeHasher(byte[] key)
{
    private readonly byte[] _key = key.Length >= 32
        ? key
        : throw new ArgumentException("The recovery code key must have at least 32 bytes.", nameof(key));

    public byte[] Hash(string normalizedCode) =>
        HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(normalizedCode));

    /// <summary>
    /// Canonical form <c>XXXX-XXXX</c>; accepts lower case, spaces and a
    /// missing dash as typed by users.
    /// </summary>
    public static string? Normalize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var compact = new string(code
            .Where(character => !char.IsWhiteSpace(character) && character != '-')
            .Select(char.ToUpperInvariant)
            .ToArray());
        return compact.Length == 8 ? $"{compact[..4]}-{compact[4..]}" : compact;
    }
}
