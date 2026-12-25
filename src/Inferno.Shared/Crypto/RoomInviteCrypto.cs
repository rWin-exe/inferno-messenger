using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Inferno.Shared.Crypto;

/// <summary>
/// The code of a private room and what follows from it. The owner's app
/// draws the code; the server never sees it. From the code come
/// <list type="bullet">
/// <item>a lookup value, by which the server finds the room (it keeps a
/// hash of it), and</item>
/// <item>an Ed25519 key pair, the room's invitation. The owner signs its
/// public half into the room's member list
/// (<see cref="RoomMemberListCrypto"/>); whoever joins signs their account
/// with the private half, and every member's app checks that against the
/// list.</item>
/// </list>
/// A joiner with the code is a member without anybody confirming them, and
/// the server, which only knows the lookup value, can add nobody the apps
/// accept: it cannot sign for the invitation.
/// </summary>
public static class RoomInviteCrypto
{
    /// <summary>Random bytes of a code: 120 bits, 24 Base32 characters, six groups of four.</summary>
    public const int CodeBytes = 15;

    /// <summary>Length of a lookup value, a ticket (Ed25519 public key) and a seed.</summary>
    public const int KeyBytes = 32;

    /// <summary>Length of a join proof (an Ed25519 signature).</summary>
    public const int ProofBytes = 64;

    private static readonly byte[] LookupInfo = "inferno-room-code-lookup-v1"u8.ToArray();
    private static readonly byte[] TicketInfo = "inferno-room-ticket-v1"u8.ToArray();
    private const string JoinPurpose = "inferno-room-join-v1";

    /// <summary>A new code, as it is shown: "ABCD-EFGH-IJKL-MNOP-QRST-UVWX".</summary>
    public static string NewCode()
    {
        var bytes = RandomNumberGenerator.GetBytes(CodeBytes);
        try
        {
            return Format(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>
    /// The secret of a code as typed or pasted: case, spaces and dashes of
    /// any kind (a messenger may turn "-" into "–") do not matter, and the
    /// digits 0, 1 and 8, which the code never contains, count as the letters
    /// O, I and B they get mistaken for. Null for anything that is not a code.
    /// </summary>
    public static byte[]? Parse(string? code)
    {
        var text = new string((code ?? string.Empty)
            .Where(char.IsLetterOrDigit)
            .Select(character => char.ToUpperInvariant(character) switch
            {
                '0' => 'O',
                '1' => 'I',
                '8' => 'B',
                var other => other
            })
            .ToArray());
        return text.Length == CodeBytes * 8 / 5 && Base32.Decode(text) is { Length: CodeBytes } secret
            ? secret
            : null;
    }

    /// <summary>The code of <paramref name="secret"/> in groups of four.</summary>
    public static string Format(ReadOnlySpan<byte> secret)
    {
        var text = Base32.Encode(secret);
        return string.Join('-', Enumerable.Range(0, (text.Length + 3) / 4)
            .Select(index => text.Substring(index * 4, Math.Min(4, text.Length - (index * 4)))));
    }

    /// <summary>What the server stores (hashed) and is given to find the room: nothing about the invitation follows from it.</summary>
    public static string Lookup(ReadOnlySpan<byte> secret) =>
        Convert.ToBase64String(HKDF.DeriveKey(HashAlgorithmName.SHA256, secret.ToArray(), KeyBytes, [], LookupInfo));

    /// <summary>The room's invitation: the public half of the key pair the code stands for.</summary>
    public static string Ticket(ReadOnlySpan<byte> secret)
    {
        var seed = Seed(secret);
        try
        {
            return Convert.ToBase64String(new Ed25519PrivateKeyParameters(seed, 0).GeneratePublicKey().GetEncoded());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    /// <summary>
    /// The joiner's proof: the account <paramref name="userId"/> knows the
    /// code of the room whose invitation is <see cref="Ticket"/>. Bound to the
    /// invitation, so it counts in this room only, and to the account, so it
    /// passes for nobody else.
    /// </summary>
    public static string ProveJoin(ReadOnlySpan<byte> secret, Guid userId)
    {
        var seed = Seed(secret);
        try
        {
            var key = new Ed25519PrivateKeyParameters(seed, 0);
            var statement = JoinStatement(Convert.ToBase64String(key.GeneratePublicKey().GetEncoded()), userId);
            var signer = new Ed25519Signer();
            signer.Init(true, key);
            signer.BlockUpdate(statement, 0, statement.Length);
            return Convert.ToBase64String(signer.GenerateSignature());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    /// <summary>True when <paramref name="proof"/> is the invitation's signature for <paramref name="userId"/>.</summary>
    public static bool VerifyJoin(string? ticket, Guid userId, string? proof)
    {
        if (DecodeBase64(ticket, KeyBytes) is not { } publicKey ||
            DecodeBase64(proof, ProofBytes) is not { } signature ||
            userId == Guid.Empty)
        {
            return false;
        }

        try
        {
            var statement = JoinStatement(ticket!, userId);
            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(publicKey, 0));
            verifier.BlockUpdate(statement, 0, statement.Length);
            return verifier.VerifySignature(signature);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>True for a ticket as <see cref="Ticket"/> writes it.</summary>
    public static bool IsTicket(string? ticket) => DecodeBase64(ticket, KeyBytes) is not null;

    /// <summary>True for a lookup value as <see cref="Lookup"/> writes it.</summary>
    public static bool IsLookup(string? lookup) => DecodeBase64(lookup, KeyBytes) is not null;

    private static byte[] Seed(ReadOnlySpan<byte> secret)
    {
        if (secret.Length != CodeBytes)
        {
            throw new ArgumentException("A room code has 120 bits.", nameof(secret));
        }

        return HKDF.DeriveKey(HashAlgorithmName.SHA256, secret.ToArray(), KeyBytes, [], TicketInfo);
    }

    private static byte[] JoinStatement(string ticket, Guid userId) =>
        Encoding.UTF8.GetBytes($"{JoinPurpose}\n{ticket}\n{userId:N}");

    private static byte[]? DecodeBase64(string? text, int length)
    {
        if (string.IsNullOrEmpty(text) || text.Length != ((length + 2) / 3) * 4)
        {
            return null;
        }

        var bytes = new byte[length + 2];
        return Convert.TryFromBase64String(text, bytes, out var written) && written == length ? bytes[..length] : null;
    }
}
