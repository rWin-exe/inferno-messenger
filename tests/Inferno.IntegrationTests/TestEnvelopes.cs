using System.Security.Cryptography;
using System.Text.Json;
using Inferno.Shared.Crypto;

namespace Inferno.IntegrationTests;

/// <summary>
/// Envelopes for tests that only need the server to take a message:
/// whispers and private rooms accept nothing but an envelope of the one
/// format, naming its author. The content is noise; nobody can open it.
/// </summary>
internal static class TestEnvelopes
{
    public static string For(Guid authorId) => For(authorId, Guid.NewGuid());

    /// <summary>An envelope that names the sender key <paramref name="keyId"/>.</summary>
    public static string For(Guid authorId, Guid keyId) => JsonSerializer.Serialize(
        new E2eeV2Envelope(
            E2eeV2Crypto.Version,
            authorId,
            Guid.NewGuid(),
            keyId,
            0,
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(12)),
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)),
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)),
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(64))),
        JsonSerializerOptions.Web);
}
