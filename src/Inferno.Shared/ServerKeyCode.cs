namespace Inferno.Shared;

/// <summary>
/// The server's key as people compare it: the first 128 bits of the SHA-256
/// of its public key (what the apps pin), as eight groups of four hex
/// digits. The server logs it ("Server key code"), the apps show it before
/// they trust a server. Forging a key with the same code takes 2^128
/// attempts; the full 64 digits gave no more protection, only more to read.
/// </summary>
public static class ServerKeyCode
{
    public const int Bytes = 16;

    /// <summary>The code of a SHA-256 hash of the public key.</summary>
    public static string Format(ReadOnlySpan<byte> sha256)
    {
        if (sha256.Length < Bytes)
        {
            throw new ArgumentException("A SHA-256 hash has 32 bytes.", nameof(sha256));
        }

        return Group(Convert.ToHexString(sha256[..Bytes]));
    }

    /// <summary>
    /// The code of a pin as the apps store it (hex, with or without colons);
    /// the input itself when it is not one.
    /// </summary>
    public static string FromFingerprint(string fingerprint)
    {
        var hex = fingerprint.Replace(":", string.Empty, StringComparison.Ordinal).Trim().ToUpperInvariant();
        return hex.Length >= Bytes * 2 && hex.All(Uri.IsHexDigit)
            ? Group(hex[..(Bytes * 2)])
            : fingerprint;
    }

    private static string Group(string hex) =>
        string.Join(' ', Enumerable.Range(0, hex.Length / 4).Select(index => hex.Substring(index * 4, 4)));
}
