using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Inferno.Client.Services.Keychain;

/// <summary>
/// Windows: the key lies next to the files it seals, protected with DPAPI
/// for the signed-in Windows user. Another user of the computer, or a copy
/// of the files on another computer, cannot open it.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiKeyProtector(string directory) : IDeviceKeyProtector
{
    private static readonly byte[] Entropy = "inferno-device-key"u8.ToArray();

    public string Name => "Windows DPAPI";

    public byte[]? GetOrCreateKey(string name)
    {
        var path = PathOf(name);
        try
        {
            if (File.Exists(path))
            {
                var key = ProtectedData.Unprotect(Convert.FromBase64String(File.ReadAllText(path, Encoding.ASCII)), Entropy, DataProtectionScope.CurrentUser);
                return key.Length == 32 ? key : null;
            }

            var created = DeviceKeyProtector.NewKey();
            Directory.CreateDirectory(directory);
            var temporary = path + ".tmp";
            File.WriteAllText(
                temporary,
                Convert.ToBase64String(ProtectedData.Protect(created, Entropy, DataProtectionScope.CurrentUser)),
                Encoding.ASCII);
            File.Move(temporary, path, overwrite: false);
            return created;
        }
        catch (Exception exception) when (exception is CryptographicException or IOException or UnauthorizedAccessException or FormatException)
        {
            ClientLog.Warning(exception, "The DPAPI-protected device key {Name} could not be read or created.", name);
            return null;
        }
    }

    public void DeleteKey(string name)
    {
        try
        {
            File.Delete(PathOf(name));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ClientLog.Warning(exception, "The DPAPI-protected device key {Name} could not be removed.", name);
        }
    }

    private string PathOf(string name) => Path.Combine(directory, $"{name}.dpapi");
}
