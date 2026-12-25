using System.Security.Cryptography;
using System.Text;

namespace Inferno.Client.Services.Keychain;

/// <summary>
/// The content of a file sealed with a key from the system keychain
/// (AES-256-GCM, random nonce; what the file is for is bound to it).
/// </summary>
public static class SealedFile
{
    private const int NonceLength = 12;
    private const int TagLength = 16;

    public static string Seal(byte[] key, string content, string purpose)
    {
        var plaintext = Encoding.UTF8.GetBytes(content);
        var sealedContent = new byte[NonceLength + plaintext.Length + TagLength];
        try
        {
            RandomNumberGenerator.Fill(sealedContent.AsSpan(0, NonceLength));
            using var aead = new AesGcm(key, TagLength);
            aead.Encrypt(
                sealedContent.AsSpan(0, NonceLength),
                plaintext,
                sealedContent.AsSpan(NonceLength, plaintext.Length),
                sealedContent.AsSpan(NonceLength + plaintext.Length),
                Encoding.UTF8.GetBytes(purpose));
            return Convert.ToBase64String(sealedContent);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>The content, or null if the key does not open it (another key, another purpose, changed on disk).</summary>
    public static string? Open(byte[] key, string sealedContent, string purpose)
    {
        try
        {
            var bytes = Convert.FromBase64String(sealedContent);
            if (bytes.Length < NonceLength + TagLength)
            {
                return null;
            }

            var plaintext = new byte[bytes.Length - NonceLength - TagLength];
            try
            {
                using var aead = new AesGcm(key, TagLength);
                aead.Decrypt(
                    bytes.AsSpan(0, NonceLength),
                    bytes.AsSpan(NonceLength, plaintext.Length),
                    bytes.AsSpan(NonceLength + plaintext.Length),
                    plaintext,
                    Encoding.UTF8.GetBytes(purpose));
                return Encoding.UTF8.GetString(plaintext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException or ArgumentException)
        {
            return null;
        }
    }
}
