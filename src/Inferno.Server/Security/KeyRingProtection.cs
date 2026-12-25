using Microsoft.AspNetCore.DataProtection;

namespace Inferno.Server.Security;

public static class KeyRingProtection
{
    /// <summary>
    /// Data Protection with the key ring in <c>&lt;data&gt;/keys</c>, protected
    /// by the key ring certificate in <c>&lt;data&gt;/secrets</c> rather than by
    /// the TLS certificate (see <see cref="SecretFiles.EnsureKeyRingCertificate"/>).
    /// </summary>
    public static IDataProtectionBuilder AddInfernoDataProtection(
        this IServiceCollection services,
        string dataDirectory)
    {
        var keysDirectory = Path.Combine(dataDirectory, "keys");
        Directory.CreateDirectory(keysDirectory);
        FileSystemSecurity.RestrictDirectory(keysDirectory);

        var keyRingCertificate = SecretFiles.LoadCertificate(
            SecretFiles.EnsureKeyRingCertificate(dataDirectory));

        return services.AddDataProtection()
            .SetApplicationName("Inferno")
            .PersistKeysToFileSystem(new DirectoryInfo(keysDirectory))
            .ProtectKeysWithCertificate(keyRingCertificate);
    }
}
