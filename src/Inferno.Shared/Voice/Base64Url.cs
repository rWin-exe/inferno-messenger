using BclBase64Url = System.Buffers.Text.Base64Url;

namespace Inferno.Shared.Voice;

/// <summary>
/// Unpadded base64url (RFC 4648 §5) for tokens and keys in URLs and JSON.
/// Thin wrapper over <see cref="BclBase64Url"/>: one allocation per call
/// instead of the three string copies of the former Replace/Trim chain.
/// </summary>
public static class Base64Url
{
    public static string Encode(ReadOnlySpan<byte> data) => BclBase64Url.EncodeToString(data);

    public static bool TryDecode(string? value, out byte[] bytes)
    {
        bytes = [];
        // TryDecodeFromChars only reports a too small destination; malformed
        // input throws. Callers pass attacker-controlled strings, so validate
        // first instead of turning bad input into exceptions.
        if (string.IsNullOrWhiteSpace(value) || !BclBase64Url.IsValid(value, out var decodedLength))
        {
            return false;
        }

        var buffer = new byte[decodedLength];
        if (!BclBase64Url.TryDecodeFromChars(value, buffer, out var written))
        {
            return false;
        }

        bytes = written == buffer.Length ? buffer : buffer[..written];
        return true;
    }
}
