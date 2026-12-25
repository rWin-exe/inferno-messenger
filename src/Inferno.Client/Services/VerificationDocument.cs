using System.Text.Json;
using System.Text.Json.Serialization;

namespace Inferno.Client.Services;

/// <summary>
/// The account's verifications as one document: what goes, sealed, into the
/// vault record of kind <c>trust</c> (see <c>AccountVaultCrypto.SealRecord</c>).
/// Per contact the identity the owner compared, or null for a verification
/// taken back, and when; after a change the owner accepted without
/// comparing again, also the identity accepted. Every device of the account keeps the whole of it
/// and merges what the others wrote (<see cref="Merge"/>): per contact the
/// newer entry wins, so devices that change different contacts at the same
/// time end up with both changes.
/// </summary>
internal static class VerificationDocument
{
    /// <summary>The version of the document format.</summary>
    public const int FormatVersion = 1;

    /// <summary>
    /// Most contacts the document holds; at most 233 bytes each (with an
    /// accepted identity) it stays inside a vault record
    /// (<c>AccountVaultCrypto.MaxRecordPlaintextLength</c>).
    /// </summary>
    public const int MaxContacts = 800;

    private const int PinLength = 64;

    private static readonly JsonSerializerOptions JsonOptions = new();

    /// <summary>
    /// The entry that counts of two for the same contact: the newer one. Of
    /// two equally new ones, a verification taken back wins, else the
    /// ordinally greater identity, then the ordinally greater accepted one,
    /// so that every device decides alike.
    /// </summary>
    public static VerificationEntry Newer(VerificationEntry first, VerificationEntry second)
    {
        var firstTicks = first.At.UtcTicks;
        var secondTicks = second.At.UtcTicks;
        if (firstTicks != secondTicks)
        {
            return firstTicks > secondTicks ? first : second;
        }

        if (first.Pin is null || second.Pin is null)
        {
            return first.Pin is null ? first : second;
        }

        var byPin = string.CompareOrdinal(first.Pin, second.Pin);
        if (byPin != 0)
        {
            return byPin > 0 ? first : second;
        }

        return string.CompareOrdinal(first.Accepted, second.Accepted) >= 0 ? first : second;
    }

    /// <summary>
    /// Both sets of entries in one: per contact the newer entry
    /// (<see cref="Newer"/>). The order of the arguments does not matter,
    /// and merging again changes nothing.
    /// </summary>
    public static Dictionary<Guid, VerificationEntry> Merge(
        IReadOnlyDictionary<Guid, VerificationEntry> first,
        IReadOnlyDictionary<Guid, VerificationEntry> second)
    {
        var merged = new Dictionary<Guid, VerificationEntry>(first);
        foreach (var (userId, entry) in second)
        {
            merged[userId] = merged.TryGetValue(userId, out var known) ? Newer(known, entry) : entry;
        }

        return merged;
    }

    /// <summary>
    /// At most <paramref name="maxContacts"/> entries: verifications before
    /// those taken back, newer before older. The oldest verifications taken
    /// back go first; they only matter to a device that has not heard of
    /// them for a long time.
    /// </summary>
    public static Dictionary<Guid, VerificationEntry> Fit(
        IReadOnlyDictionary<Guid, VerificationEntry> entries,
        int maxContacts = MaxContacts)
    {
        if (entries.Count <= maxContacts)
        {
            return new Dictionary<Guid, VerificationEntry>(entries);
        }

        return entries
            .OrderBy(pair => pair.Value.IsWithdrawn)
            .ThenByDescending(pair => pair.Value.At.UtcTicks)
            .ThenBy(pair => pair.Key)
            .Take(maxContacts)
            .ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    /// <summary>Whether both hold the same entries.</summary>
    public static bool SameAs(
        IReadOnlyDictionary<Guid, VerificationEntry> first,
        IReadOnlyDictionary<Guid, VerificationEntry> second) =>
        first.Count == second.Count &&
        first.All(pair => second.TryGetValue(pair.Key, out var other) &&
                          string.Equals(pair.Value.Pin, other.Pin, StringComparison.Ordinal) &&
                          string.Equals(pair.Value.Accepted, other.Accepted, StringComparison.Ordinal) &&
                          pair.Value.At.UtcTicks == other.At.UtcTicks);

    /// <summary>The document as JSON (UTF-8), contacts in a fixed order.</summary>
    public static byte[] Serialize(IReadOnlyDictionary<Guid, VerificationEntry> entries)
    {
        var contacts = new SortedDictionary<Guid, StoredEntry?>();
        foreach (var (userId, entry) in entries)
        {
            var kept = entry.Normalized();
            contacts[userId] = new StoredEntry(kept.Pin, kept.At, kept.Accepted);
        }

        return JsonSerializer.SerializeToUtf8Bytes(new StoredDocument(FormatVersion, contacts), JsonOptions);
    }

    /// <summary>
    /// The entries of a document as <see cref="Serialize"/> wrote it; null if
    /// it is none, of another version, or holds anything unusable.
    /// </summary>
    public static Dictionary<Guid, VerificationEntry>? TryParse(ReadOnlySpan<byte> json)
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

        if (document is not { Version: FormatVersion, Contacts: { } contacts })
        {
            return null;
        }

        var entries = new Dictionary<Guid, VerificationEntry>(contacts.Count);
        foreach (var (userId, entry) in contacts)
        {
            if (userId == Guid.Empty || entry is null || !IsPinOrNone(entry.Pin) ||
                (entry.Accepted is not null &&
                 (entry.Pin is null || !IsPin(entry.Accepted) || string.Equals(entry.Accepted, entry.Pin, StringComparison.Ordinal))))
            {
                return null;
            }

            entries[userId] = new VerificationEntry(entry.Pin, entry.At.ToUniversalTime(), entry.Accepted);
        }

        return entries;
    }

    /// <summary>A ledger entry of an identity (see <see cref="DeviceKeyLedger.IdentityPinOf"/>), or null for one taken back.</summary>
    private static bool IsPinOrNone(string? pin) => pin is null || IsPin(pin);

    /// <summary>A ledger entry of an identity (see <see cref="DeviceKeyLedger.IdentityPinOf"/>).</summary>
    private static bool IsPin(string pin) =>
        pin.Length == PinLength && pin.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private sealed record StoredDocument(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("contacts")] IDictionary<Guid, StoredEntry?>? Contacts);

    private sealed record StoredEntry(
        [property: JsonPropertyName("pin")] string? Pin,
        [property: JsonPropertyName("at")] DateTimeOffset At,
        [property: JsonPropertyName("accepted"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Accepted = null);
}
