using System.Text.Json;
using System.Text.Json.Serialization;
using Inferno.Shared.Crypto;

namespace Inferno.Client.Services;

/// <summary>Why the account has the recovery key it has.</summary>
public enum RecoveryKeyReason
{
    /// <summary>Made with the account's first device or a new account identity.</summary>
    Created,

    /// <summary>The owner asked for a new one.</summary>
    Renewed,

    /// <summary>A device that knew the previous one was removed from the account.</summary>
    DeviceRemoved,

    /// <summary>The owner renewed the account identity.</summary>
    IdentityRenewed
}

/// <summary>
/// The account's recovery key as its devices know it: the key, since when
/// and why it is the account's, and whether the owner said it is kept
/// somewhere safe.
/// </summary>
public sealed record RecoveryKeyState(string Key, DateTimeOffset At, RecoveryKeyReason Reason, bool Kept);

/// <summary>
/// The account's recovery key as one document: what goes, sealed, into the
/// vault record of kind <c>recovery</c> (see <c>AccountVaultCrypto.SealRecord</c>).
/// The server stores it together with the recovery envelope sealed under
/// that key, so that every confirmed device knows the key that opens it.
/// </summary>
internal static class RecoveryDocument
{
    /// <summary>The version of the document format.</summary>
    public const int FormatVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new();

    /// <summary>
    /// The state that counts of two: the newer key (of two equally new
    /// ones, the ordinally greater, so that every device decides alike).
    /// Kept belongs to the key: if either says the winning key is kept, it is.
    /// </summary>
    public static RecoveryKeyState Newer(RecoveryKeyState first, RecoveryKeyState second)
    {
        var firstTicks = first.At.UtcTicks;
        var secondTicks = second.At.UtcTicks;
        var winner = firstTicks != secondTicks
            ? firstTicks > secondTicks ? first : second
            : string.CompareOrdinal(first.Key, second.Key) >= 0 ? first : second;
        var other = ReferenceEquals(winner, first) ? second : first;
        return !winner.Kept && other.Kept && string.Equals(other.Key, winner.Key, StringComparison.Ordinal)
            ? winner with { Kept = true }
            : winner;
    }

    /// <summary>Whether both name the same key, time, reason and kept state.</summary>
    public static bool SameAs(RecoveryKeyState first, RecoveryKeyState second) =>
        string.Equals(first.Key, second.Key, StringComparison.Ordinal) &&
        first.At.UtcTicks == second.At.UtcTicks &&
        first.Reason == second.Reason &&
        first.Kept == second.Kept;

    /// <summary>The document as JSON (UTF-8).</summary>
    public static byte[] Serialize(RecoveryKeyState state) =>
        JsonSerializer.SerializeToUtf8Bytes(
            new StoredDocument(FormatVersion, state.Key, state.At.ToUniversalTime(), state.Reason, state.Kept),
            JsonOptions);

    /// <summary>
    /// The state in a document as <see cref="Serialize"/> wrote it; null if
    /// it is none, of another version, or names no recovery key.
    /// </summary>
    public static RecoveryKeyState? TryParse(ReadOnlySpan<byte> json)
    {
        StoredDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<StoredDocument>(json, JsonOptions);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or ArgumentException)
        {
            return null;
        }

        if (document is not { Version: FormatVersion, Key: { } key } ||
            !string.Equals(AccountVaultCrypto.NormalizeRecoveryKey(key), key, StringComparison.Ordinal) ||
            !Enum.IsDefined(document.Reason))
        {
            return null;
        }

        return new RecoveryKeyState(key, document.At.ToUniversalTime(), document.Reason, document.Kept);
    }

    private sealed record StoredDocument(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("key")] string? Key,
        [property: JsonPropertyName("at")] DateTimeOffset At,
        [property: JsonPropertyName("reason")] RecoveryKeyReason Reason,
        [property: JsonPropertyName("kept")] bool Kept);
}
