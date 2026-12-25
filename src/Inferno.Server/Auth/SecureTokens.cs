using System.Security.Cryptography;
using System.Text;

namespace Inferno.Server.Auth;

public static class SecureTokens
{
    public static string CreateRefreshToken() =>
        Inferno.Shared.Voice.Base64Url.Encode(RandomNumberGenerator.GetBytes(32));

    public static byte[] Hash(string token) =>
        SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));

    public static string CreateInviteCode(int length = 12)
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var characters = new char[length];
        for (var index = 0; index < characters.Length; index++)
        {
            characters[index] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }

        // Grouped in blocks of four for readability; the default length of 12
        // yields the classic XXXX-XXXX-XXXX shape.
        var builder = new StringBuilder(length + (length / 4));
        for (var index = 0; index < characters.Length; index++)
        {
            if (index > 0 && index % 4 == 0)
            {
                builder.Append('-');
            }

            builder.Append(characters[index]);
        }

        return builder.ToString();
    }
}
