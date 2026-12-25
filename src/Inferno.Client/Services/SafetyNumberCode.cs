using System.Text;
using Inferno.Shared.Crypto;

namespace Inferno.Client.Services;

public enum SafetyNumberMatch
{
    /// <summary>Both accounts' fingerprints are the ones this device sees.</summary>
    Match,

    /// <summary>Same conversation, different identities: someone is in between (or an identity changed).</summary>
    Mismatch,

    /// <summary>A code of another conversation.</summary>
    OtherConversation,

    /// <summary>Not an Inferno safety number code.</summary>
    Invalid
}

/// <summary>
/// The safety number of a whisper as a QR code payload: a tag of the
/// conversation (who talks with whom) and both accounts' fingerprints, in
/// the order of the account ids (as the number reads):
/// <c>INFERNO:S:&lt;tag&gt;:&lt;60 digits&gt;</c>. Only characters of the
/// QR alphanumeric mode, so the code stays at version 4 and scans easily
/// from a phone screen. A device that scans the code of its peer compares
/// it with <see cref="Compare"/>; anyone else can still read the digits.
/// </summary>
public sealed record SafetyNumberCode(string ConversationTag, string FirstFingerprint, string SecondFingerprint)
{
    public const string Prefix = "INFERNO:S:";

    /// <summary>Base32 characters of the conversation tag (40 bits).</summary>
    private const int TagLength = 8;

    /// <summary>The payload for the number shown in a whisper between these two accounts.</summary>
    /// <returns>Null when <paramref name="safetyNumber"/> is not a whisper safety number.</returns>
    public static string? Encode(Guid selfId, Guid peerId, string safetyNumber) =>
        selfId != peerId && TrySplit(safetyNumber, out var first, out var second)
            ? $"{Prefix}{Tag(selfId, peerId)}:{first}{second}"
            : null;

    /// <summary>The two parts of a whisper's safety number with the account each belongs to, in reading order.</summary>
    public static IReadOnlyList<(Guid Account, string Fingerprint)> Parts(Guid selfId, Guid peerId, string safetyNumber)
    {
        if (selfId == peerId || !TrySplit(safetyNumber, out var first, out var second))
        {
            return [];
        }

        var (low, high) = selfId.CompareTo(peerId) < 0 ? (selfId, peerId) : (peerId, selfId);
        return [(low, first), (high, second)];
    }

    public static bool TryParse(string? payload, out SafetyNumberCode code)
    {
        code = null!;
        var text = payload?.Trim().ToUpperInvariant();
        if (text is null || !text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var parts = text[Prefix.Length..].Split(':');
        var digits = E2eeService.AccountFingerprintDigits;
        if (parts.Length != 2 ||
            parts[0].Length != TagLength ||
            Base32.Decode(parts[0]) is null ||
            parts[1].Length != 2 * digits ||
            !parts[1].All(char.IsAsciiDigit))
        {
            return false;
        }

        code = new SafetyNumberCode(parts[0], parts[1][..digits], parts[1][digits..]);
        return true;
    }

    /// <summary>
    /// Compares a scanned code with the number this device shows for the
    /// whisper between <paramref name="selfId"/> and <paramref name="peerId"/>.
    /// </summary>
    public static SafetyNumberMatch Compare(string? scanned, Guid selfId, Guid peerId, string safetyNumber)
    {
        if (!TryParse(scanned, out var theirs) ||
            Encode(selfId, peerId, safetyNumber) is not { } own ||
            !TryParse(own, out var mine))
        {
            return SafetyNumberMatch.Invalid;
        }

        if (theirs.ConversationTag != mine.ConversationTag)
        {
            return SafetyNumberMatch.OtherConversation;
        }

        // Fixed-time: the comparison should not tell how much of a forged
        // fingerprint matched.
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                   Encoding.ASCII.GetBytes(theirs.FirstFingerprint + theirs.SecondFingerprint),
                   Encoding.ASCII.GetBytes(mine.FirstFingerprint + mine.SecondFingerprint))
            ? SafetyNumberMatch.Match
            : SafetyNumberMatch.Mismatch;
    }

    /// <summary>40 bits that tell one conversation from another (not a secret: it only spares a false alarm).</summary>
    private static string Tag(Guid first, Guid second)
    {
        var (low, high) = first.CompareTo(second) < 0 ? (first, second) : (second, first);
        var hash = System.Security.Cryptography.SHA256.HashData(
            [.. "inferno-safety-number-tag\n"u8, .. low.ToByteArray(bigEndian: true), .. high.ToByteArray(bigEndian: true)]);
        return Base32.Encode(hash.AsSpan(0, 5));
    }

    /// <summary>"12345 67890 … / 13579 24680 …" into the two fingerprints without spaces.</summary>
    private static bool TrySplit(string? safetyNumber, out string first, out string second)
    {
        first = second = string.Empty;
        var blocks = safetyNumber?.Split('/', StringSplitOptions.TrimEntries);
        if (blocks is not { Length: 2 })
        {
            return false;
        }

        first = blocks[0].Replace(" ", string.Empty, StringComparison.Ordinal);
        second = blocks[1].Replace(" ", string.Empty, StringComparison.Ordinal);
        return IsFingerprint(first) && IsFingerprint(second);
    }

    private static bool IsFingerprint(string value) =>
        value.Length == E2eeService.AccountFingerprintDigits && value.All(char.IsAsciiDigit);

    /// <summary>A fingerprint as the app shows it: groups of five digits.</summary>
    public static string Group(string fingerprint) =>
        string.Join(' ', fingerprint.Chunk(5).Select(chunk => new string(chunk)));
}

/// <summary>One account in a safety number: whose it is, and its fingerprint in groups of five.</summary>
public sealed record SafetyNumberRow(string Name, string Fingerprint)
{
    /// <summary>The digits in lines of three groups: easier to compare, and they fit a phone.</summary>
    public string Lines => string.Join(
        '\n',
        Fingerprint.Split(' ', StringSplitOptions.RemoveEmptyEntries).Chunk(3).Select(groups => string.Join(' ', groups)));
}
