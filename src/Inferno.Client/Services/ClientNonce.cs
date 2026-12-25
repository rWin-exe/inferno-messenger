using System.Security.Cryptography;

namespace Inferno.Client.Services;

public static class ClientNonce
{
    public static string Create() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
}
