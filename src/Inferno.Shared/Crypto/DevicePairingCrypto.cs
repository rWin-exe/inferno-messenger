using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Inferno.Shared.Crypto;

/// <summary>
/// What two devices of one account compare before the account identity is
/// handed from one to the other. The server names the new device and its
/// keys; without a comparison the holder wrapped the identity for whatever
/// key the server (or someone with a stolen session) put there.
/// <para>
/// <b>Code.</b> Both screens show six digits derived from everything each
/// side believes: both devices' keys, the account identity, and a random
/// value from each. The holder commits to its value before it sees the new
/// device's and reveals it afterwards (commit–reveal). Somebody in the
/// middle, who shows each side other keys, has to fix its own values before
/// it knows the ones that decide the code: one blind attempt at one in a
/// million, instead of trying keys until six digits fit.
/// </para>
/// <para>
/// <b>QR code.</b> The new device shows a hash of its keys (128 bits, far
/// beyond what can be tried until it fits) and a secret that never leaves
/// its screen. The holder scans it, compares the hash with the keys the
/// server names, and proves with the secret that the identity it hands over
/// comes from the device that saw the screen. The text uses only characters
/// of the QR alphanumeric mode (Base32), which keeps the code at version 5
/// with large modules that a phone reads from a distance.
/// </para>
/// </summary>
public static class DevicePairingCrypto
{
    public const int RandomLength = 32;
    public const int CodeDigits = 6;

    /// <summary>Length of the secret in the QR code and of the key hash next to it.</summary>
    public const int QrValueLength = 16;

    /// <summary>Prefix of the text in the QR code, so that other codes are not mistaken for one.</summary>
    public const string QrPrefix = "INFERNO:D";


    /// <summary>Longest accepted relayed pairing message.</summary>
    public const int MaxMessageLength = 1024;

    /// <summary>Longest accepted proof next to an identity transfer.</summary>
    public const int MaxProofLength = 128;

    public static byte[] NewRandom() => RandomNumberGenerator.GetBytes(RandomLength);

    /// <summary>The secret a new device shows in its QR code.</summary>
    public static byte[] NewQrSecret() => RandomNumberGenerator.GetBytes(QrValueLength);

    /// <summary>The holder's commitment to its random value.</summary>
    public static string Commit(ReadOnlySpan<byte> holderRandom, Guid sessionId, Guid holderDeviceId)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("inferno-device-pairing-commit-v1\n"u8);
        Append(hash, sessionId);
        Append(hash, holderDeviceId);
        hash.AppendData(holderRandom);
        return Convert.ToBase64String(hash.GetHashAndReset());
    }

    public static bool IsCommitTo(string? commit, ReadOnlySpan<byte> holderRandom, Guid sessionId, Guid holderDeviceId)
    {
        if (string.IsNullOrWhiteSpace(commit) || holderRandom.Length != RandomLength)
        {
            return false;
        }

        try
        {
            return CryptographicOperations.FixedTimeEquals(
                Convert.FromBase64String(commit),
                Convert.FromBase64String(Commit(holderRandom, sessionId, holderDeviceId)));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// The six digits of a session, as this side sees it. Every argument is
    /// this side's own view; the two codes agree only if the views do.
    /// </summary>
    public static string Code(DevicePairingView view)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("inferno-device-pairing-code-v1\n"u8);
        Append(hash, view.UserId);
        Append(hash, view.SessionId);
        Append(hash, view.HolderDeviceId);
        Append(hash, view.HolderPublicKey);
        Append(hash, view.HolderSigningPublicKey);
        Append(hash, view.HolderKemPublicKey);
        Append(hash, view.NewDeviceId);
        Append(hash, view.NewPublicKey);
        Append(hash, view.NewSigningPublicKey);
        Append(hash, view.NewKemPublicKey);
        Append(hash, view.IdentityPublicKey);
        Append(hash, view.Commit);
        Append(hash, Convert.ToBase64String(view.HolderRandom));
        Append(hash, Convert.ToBase64String(view.NewRandom));
        var number = BinaryPrimitives.ReadUInt64BigEndian(hash.GetHashAndReset()) % 1_000_000UL;
        return number.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>"123 456": easier to read aloud and to compare.</summary>
    public static string FormatCode(string code) =>
        code.Length == CodeDigits ? $"{code[..3]} {code[3..]}" : code;

    /// <summary>The hash of a device's keys that its QR code carries (Base32).</summary>
    public static string KeyHash(Guid userId, Guid deviceId, string publicKey, string signingPublicKey, string kemPublicKey)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("inferno-device-pairing-qr\n"u8);
        Append(hash, userId);
        Append(hash, deviceId);
        Append(hash, publicKey);
        Append(hash, signingPublicKey);
        Append(hash, kemPublicKey);
        return Base32.Encode(hash.GetHashAndReset().AsSpan(0, QrValueLength));
    }

    /// <summary>
    /// The text of the QR code a device that waits for confirmation shows:
    /// <c>INFERNO:D:&lt;account&gt;:&lt;device&gt;:&lt;key hash&gt;:&lt;secret&gt;</c>, each in Base32.
    /// </summary>
    public static string QrText(
        Guid userId,
        Guid deviceId,
        string publicKey,
        string signingPublicKey,
        string kemPublicKey,
        ReadOnlySpan<byte> secret)
    {
        if (secret.Length != QrValueLength)
        {
            throw new ArgumentException("The QR secret has 16 bytes.", nameof(secret));
        }

        return string.Join(
            ':',
            QrPrefix,
            Base32.Encode(userId.ToByteArray(bigEndian: true)),
            Base32.Encode(deviceId.ToByteArray(bigEndian: true)),
            KeyHash(userId, deviceId, publicKey, signingPublicKey, kemPublicKey),
            Base32.Encode(secret));
    }

    /// <summary>Reads <see cref="QrText"/>; null for anything else.</summary>
    public static DevicePairingQr? ParseQr(string? text)
    {
        var parts = text?.Trim().ToUpperInvariant().Split(':');
        if (parts is not { Length: 6 } ||
            !string.Equals($"{parts[0]}:{parts[1]}", QrPrefix, StringComparison.Ordinal) ||
            Base32.Decode(parts[2]) is not { Length: 16 } user ||
            Base32.Decode(parts[3]) is not { Length: 16 } device ||
            Base32.Decode(parts[4]) is not { Length: QrValueLength } ||
            Base32.Decode(parts[5]) is not { Length: QrValueLength } secret)
        {
            return null;
        }

        return new DevicePairingQr(new Guid(user, bigEndian: true), new Guid(device, bigEndian: true), parts[4], secret);
    }

    /// <summary>
    /// What the holder sends along with the identity after scanning: only
    /// who read the secret off the new device's screen can compute it.
    /// </summary>
    public static string TransferProof(
        ReadOnlySpan<byte> secret,
        Guid userId,
        Guid holderDeviceId,
        Guid newDeviceId,
        string identityPublicKey)
    {
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, secret);
        hash.AppendData("inferno-device-pairing-proof-v1\n"u8);
        Append(hash, userId);
        Append(hash, holderDeviceId);
        Append(hash, newDeviceId);
        Append(hash, identityPublicKey);
        return Convert.ToBase64String(hash.GetHashAndReset());
    }

    public static bool IsTransferProof(
        string? proof,
        ReadOnlySpan<byte> secret,
        Guid userId,
        Guid holderDeviceId,
        Guid newDeviceId,
        string identityPublicKey)
    {
        if (string.IsNullOrWhiteSpace(proof) || proof.Length > MaxProofLength || secret.Length != QrValueLength)
        {
            return false;
        }

        try
        {
            return CryptographicOperations.FixedTimeEquals(
                Convert.FromBase64String(proof),
                Convert.FromBase64String(TransferProof(secret, userId, holderDeviceId, newDeviceId, identityPublicKey)));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static void Append(IncrementalHash hash, Guid value)
    {
        Span<byte> bytes = stackalloc byte[16];
        value.TryWriteBytes(bytes, bigEndian: true, out _);
        hash.AppendData(bytes);
    }

    /// <summary>Length-prefixed, so that two fields cannot run into each other.</summary>
    private static void Append(IncrementalHash hash, string? value)
    {
        var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }
}

/// <summary>One side's view of a pairing session; see <see cref="DevicePairingCrypto.Code"/>.</summary>
public sealed record DevicePairingView(
    Guid UserId,
    Guid SessionId,
    Guid HolderDeviceId,
    string HolderPublicKey,
    string HolderSigningPublicKey,
    string HolderKemPublicKey,
    Guid NewDeviceId,
    string NewPublicKey,
    string NewSigningPublicKey,
    string NewKemPublicKey,
    string IdentityPublicKey,
    string Commit,
    byte[] HolderRandom,
    byte[] NewRandom);

/// <param name="KeyHash">See <see cref="DevicePairingCrypto.KeyHash"/>.</param>
/// <param name="Secret">Known only to the device that shows the code and to whoever scanned it.</param>
public sealed record DevicePairingQr(Guid UserId, Guid DeviceId, string KeyHash, byte[] Secret);
