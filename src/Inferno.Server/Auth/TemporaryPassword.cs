using System.Security.Cryptography;

namespace Inferno.Server.Auth;

/// <summary>
/// Random temporary passwords for administrator resets: groups of four
/// characters from an unambiguous alphabet (no 0/O, 1/I/L), at least
/// <c>minimumLength</c> characters and at least 80 bits of entropy.
/// </summary>
public static class TemporaryPassword
{
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    public static string Create(int minimumLength)
    {
        // 31 symbols carry ~4.95 bits each; 17 symbols exceed 80 bits.
        var symbols = Math.Max(17, minimumLength);
        var groups = (symbols + 3) / 4;
        var characters = new char[groups * 4];
        for (var index = 0; index < characters.Length; index++)
        {
            characters[index] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }

        return string.Join('-', Enumerable.Range(0, groups).Select(group => new string(characters, group * 4, 4)));
    }
}
