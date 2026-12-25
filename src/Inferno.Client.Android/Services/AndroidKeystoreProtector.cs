using Android.Security.Keystore;
using Inferno.Client.Services.Keychain;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;

namespace Inferno.Client.Services;

/// <summary>
/// Android: a key in the Android Keystore (in the phone's secure hardware
/// where it has one) seals the device key; only the sealed form lies in the
/// app's files. The Keystore key cannot be read out, not even by the app.
/// </summary>
public sealed class AndroidKeystoreProtector(string directory) : IDeviceKeyProtector
{
    private const string KeyStoreName = "AndroidKeyStore";
    private const string WrapAlias = "inferno-device-key-wrap";
    private const string Transformation = "AES/GCM/NoPadding";
    private const int IvLength = 12;

    public string Name => "Android Keystore";

    public byte[]? GetOrCreateKey(string name)
    {
        var path = Path.Combine(directory, $"{name}.keystore");
        try
        {
            var wrapKey = WrapKey();
            if (File.Exists(path))
            {
                var stored = File.ReadAllBytes(path);
                if (stored.Length <= IvLength)
                {
                    return null;
                }

                var cipher = Cipher.GetInstance(Transformation)!;
                cipher.Init(CipherMode.DecryptMode, wrapKey, new GCMParameterSpec(128, stored[..IvLength]));
                var key = cipher.DoFinal(stored[IvLength..]);
                return key is { Length: 32 } ? key : null;
            }

            var created = DeviceKeyProtector.NewKey();
            var encrypt = Cipher.GetInstance(Transformation)!;
            encrypt.Init(CipherMode.EncryptMode, wrapKey);
            var iv = encrypt.GetIV()!;
            var sealedKey = encrypt.DoFinal(created)!;
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(path + ".tmp", [.. iv, .. sealedKey]);
            File.Move(path + ".tmp", path, overwrite: false);
            return created;
        }
        catch (Exception exception) when (exception is GeneralSecurityException or IOException or Java.Lang.Exception)
        {
            ClientLog.Warning(exception, "The Android Keystore could not read or create the device key {Name}.", name);
            return null;
        }
    }

    public void DeleteKey(string name)
    {
        try
        {
            File.Delete(Path.Combine(directory, $"{name}.keystore"));
        }
        catch (IOException exception)
        {
            ClientLog.Warning(exception, "The sealed device key {Name} could not be removed.", name);
        }
    }

    /// <summary>The AES key in the Keystore, created on first use.</summary>
    private static IKey WrapKey()
    {
        var store = KeyStore.GetInstance(KeyStoreName)!;
        store.Load(null);
        if (store.GetKey(WrapAlias, null) is { } existing)
        {
            return existing;
        }

        var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, KeyStoreName)!;
        generator.Init(new KeyGenParameterSpec.Builder(WrapAlias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
            .SetKeySize(256)
            .Build());
        return generator.GenerateKey()!;
    }
}
