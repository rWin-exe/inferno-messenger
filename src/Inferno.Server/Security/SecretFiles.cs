using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Inferno.Server.Configuration;

namespace Inferno.Server.Security;

public sealed record ServerCertificateMaterial(string CertificatePath, string KeyPath);

public static class SecretFiles
{
    public static byte[] LoadOrCreateJwtKey(string dataDirectory, string? configuredKey)
    {
        if (!string.IsNullOrWhiteSpace(configuredKey))
        {
            byte[] configured;
            try
            {
                configured = Convert.FromBase64String(configuredKey);
            }
            catch (FormatException)
            {
                throw new InvalidOperationException("Inferno:Auth:JwtKey must be a base64 encoded 32+ byte secret.");
            }

            if (configured.Length < 32)
            {
                throw new InvalidOperationException("Inferno:Auth:JwtKey must contain at least 32 bytes.");
            }

            return configured;
        }

        var secretsDirectory = Path.Combine(dataDirectory, "secrets");
        Directory.CreateDirectory(secretsDirectory);
        FileSystemSecurity.RestrictDirectory(secretsDirectory);

        return LoadOrCreate(
            Path.Combine(secretsDirectory, "jwt.key"),
            minimumLength: 32,
            createLength: 64,
            consequence: "Deleting it signs every user out.");
    }

    /// <summary>
    /// Loads a random key from <c>secrets/<paramref name="fileName"/></c>, or
    /// creates it (mode 0600) on first start.
    /// </summary>
    public static byte[] LoadOrCreateSecret(string dataDirectory, string fileName, int length = 32)
    {
        var secretsDirectory = Path.Combine(dataDirectory, "secrets");
        Directory.CreateDirectory(secretsDirectory);
        FileSystemSecurity.RestrictDirectory(secretsDirectory);

        return LoadOrCreate(
            Path.Combine(secretsDirectory, fileName),
            minimumLength: length,
            createLength: length,
            consequence: "Deleting it invalidates everything this key protects (for recovery-codes.key: every 2FA recovery code).");
    }

    /// <summary>
    /// Reads a secret, or creates it on first start. A file that exists but
    /// is too short is damaged (power loss during an old non-atomic write, a
    /// partial restore) and stops the start: replacing it silently, as this
    /// used to, destroyed whatever it protected without a word.
    /// </summary>
    private static byte[] LoadOrCreate(string path, int minimumLength, int createLength, string consequence)
    {
        if (File.Exists(path))
        {
            var existing = File.ReadAllBytes(path);
            if (existing.Length >= minimumLength)
            {
                return existing;
            }

            throw new InvalidOperationException(
                $"The secret file '{path}' is damaged ({existing.Length} bytes, at least {minimumLength} expected). " +
                $"Restore it from a backup. {consequence}");
        }

        var key = RandomNumberGenerator.GetBytes(createLength);
        FileSystemSecurity.WritePrivateFile(path, key, overwrite: false);
        return key;
    }

    /// <summary>
    /// Loads a certificate with its private key from PEM files in a form the
    /// platform's TLS stack can use.
    /// </summary>
    /// <remarks>
    /// On Windows, SChannel cannot use a private key that only exists in
    /// memory (dotnet/runtime#23749), so the key has to be imported into a key
    /// container; Kestrel's own PEM loader does the same. Everywhere else the
    /// PEM certificate is used as it is. Importing with
    /// <see cref="X509KeyStorageFlags.EphemeralKeySet"/>, as this used to do
    /// on every platform, keeps the key in memory on Windows as well and is
    /// not supported on macOS at all.
    /// </remarks>
    public static X509Certificate2 LoadCertificate(ServerCertificateMaterial material)
    {
        var certificate = X509Certificate2.CreateFromPemFile(material.CertificatePath, material.KeyPath);
        if (!OperatingSystem.IsWindows())
        {
            return certificate;
        }

        using (certificate)
        {
            return X509CertificateLoader.LoadPkcs12(
                certificate.Export(X509ContentType.Pkcs12, string.Empty),
                string.Empty,
                X509KeyStorageFlags.DefaultKeySet);
        }
    }

    /// <summary>
    /// The certificate that protects the Data Protection key ring, which in
    /// turn protects the stored TOTP secrets. It is deliberately not the TLS
    /// certificate: the TLS certificate is replaced over a server's lifetime
    /// (new host name, CA certificate, expiry), and a key ring bound to it
    /// became unreadable at that moment, locking every account with
    /// two-factor authentication out.
    /// </summary>
    public static ServerCertificateMaterial EnsureKeyRingCertificate(string dataDirectory)
    {
        var secretsDirectory = Path.Combine(dataDirectory, "secrets");
        Directory.CreateDirectory(secretsDirectory);
        FileSystemSecurity.RestrictDirectory(secretsDirectory);

        var certPath = Path.Combine(secretsDirectory, "keyring-cert.pem");
        var keyPath = Path.Combine(secretsDirectory, "keyring-key.pem");
        if (File.Exists(certPath) && File.Exists(keyPath))
        {
            return new ServerCertificateMaterial(certPath, keyPath);
        }

        using var rsa = RSA.Create(3072);
        var request = new CertificateRequest(
            new X500DistinguishedName("CN=Inferno Key Ring"),
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.DataEncipherment,
                true));

        // Never presented to anyone and never checked for expiry: it only
        // wraps the key ring at rest, for as long as the data directory lives.
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(100));
        FileSystemSecurity.WritePrivateFile(keyPath, rsa.ExportPkcs8PrivateKeyPem());
        FileSystemSecurity.WritePrivateFile(certPath, certificate.ExportCertificatePem());
        return new ServerCertificateMaterial(certPath, keyPath);
    }

    public static ServerCertificateMaterial EnsureServerCertificate(string dataDirectory, string? publicHost)
    {
        var certDirectory = Path.Combine(dataDirectory, "certificates");
        Directory.CreateDirectory(certDirectory);
        FileSystemSecurity.RestrictDirectory(certDirectory);

        var certPath = Path.Combine(certDirectory, "server-cert.pem");
        var keyPath = Path.Combine(certDirectory, "server-key.pem");

        if (File.Exists(certPath) && File.Exists(keyPath))
        {
            return new ServerCertificateMaterial(certPath, keyPath);
        }

        GenerateSelfSignedCertificate(certPath, keyPath, publicHost);
        return new ServerCertificateMaterial(certPath, keyPath);
    }

    /// <summary>Subject of the certificates Inferno creates for itself; only those are renewed.</summary>
    public const string SelfSignedSubject = "CN=Inferno Server";

    /// <summary>Validity of a self-signed certificate.</summary>
    public static readonly TimeSpan SelfSignedLifetime = TimeSpan.FromDays(3 * 365);

    /// <summary>A self-signed certificate this close to its expiry is renewed.</summary>
    public static readonly TimeSpan RenewSelfSignedBefore = TimeSpan.FromDays(60);

    private static void GenerateSelfSignedCertificate(string certPath, string keyPath, string? publicHost)
    {
        using var rsa = RSA.Create(3072);
        using var certificate = BuildSelfSignedCertificate(rsa, publicHost, DateTimeOffset.UtcNow);
        var certPem = certificate.ExportCertificatePem();
        var keyPem = rsa.ExportPkcs8PrivateKeyPem();

        // Key first: a certificate without its key would look complete.
        FileSystemSecurity.WritePrivateFile(keyPath, keyPem);
        FileSystemSecurity.WritePrivateFile(certPath, certPem);
    }

    /// <summary>True for a certificate Inferno created for itself (not one an operator put in place).</summary>
    public static bool IsOwnSelfSigned(X509Certificate2 certificate) =>
        string.Equals(certificate.SubjectName.Name, SelfSignedSubject, StringComparison.Ordinal) &&
        string.Equals(certificate.IssuerName.Name, SelfSignedSubject, StringComparison.Ordinal);

    /// <summary>
    /// Replaces the server's own self-signed certificate with a new one for
    /// the same key when it expires within <see cref="RenewSelfSignedBefore"/>.
    /// Clients pin the public key, so they accept the new certificate without
    /// asking; before, the certificate simply ran out after three years and
    /// every client had to confirm a new fingerprint. A certificate an
    /// operator put in place (another subject, a CA as issuer) is left alone.
    /// </summary>
    /// <returns>True when the certificate file was replaced.</returns>
    public static bool RenewSelfSignedIfDue(ServerCertificateMaterial material, string? publicHost, DateTimeOffset now)
    {
        using var current = X509Certificate2.CreateFromPem(File.ReadAllText(material.CertificatePath));
        if (!IsOwnSelfSigned(current) ||
            current.NotAfter.ToUniversalTime() - now.UtcDateTime > RenewSelfSignedBefore)
        {
            return false;
        }

        using var rsa = RSA.Create();
        rsa.ImportFromPem(File.ReadAllText(material.KeyPath));
        if (!current.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(rsa.ExportSubjectPublicKeyInfo()))
        {
            // The key file belongs to another certificate: renewing would
            // present a key the clients never saw.
            return false;
        }

        using var renewed = BuildSelfSignedCertificate(rsa, publicHost, now);
        FileSystemSecurity.WritePrivateFile(material.CertificatePath, renewed.ExportCertificatePem());
        return true;
    }

    /// <summary>SHA-256 over the certificate's SubjectPublicKeyInfo: what clients pin.</summary>
    public static byte[] PublicKeyHash(X509Certificate2 certificate) =>
        SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo());

    private static X509Certificate2 BuildSelfSignedCertificate(RSA rsa, string? publicHost, DateTimeOffset now)
    {
        var subject = new X500DistinguishedName(SelfSignedSubject);
        var request = new CertificateRequest(
            subject,
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                true));
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                [new Oid("1.3.6.1.5.5.7.3.1")],
                false));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(System.Net.IPAddress.Loopback);
        san.AddIpAddress(System.Net.IPAddress.IPv6Loopback);

        try
        {
            san.AddDnsName(Environment.MachineName);
        }
        catch (Exception)
        {
        }

        if (!string.IsNullOrWhiteSpace(publicHost))
        {
            if (System.Net.IPAddress.TryParse(publicHost, out var publicAddress))
            {
                san.AddIpAddress(publicAddress);
            }
            else
            {
                san.AddDnsName(publicHost);
            }
        }

        foreach (var address in GetLocalAddresses())
        {
            if (address.AddressFamily is System.Net.Sockets.AddressFamily.InterNetwork or System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                san.AddIpAddress(address);
            }
        }

        request.CertificateExtensions.Add(san.Build());

        return request.CreateSelfSigned(now.AddDays(-1), now.Add(SelfSignedLifetime));
    }

    private static IEnumerable<System.Net.IPAddress> GetLocalAddresses()
    {
        System.Net.NetworkInformation.NetworkInterface[] interfaces;
        try
        {
            interfaces = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (Exception)
        {
            yield break;
        }

        foreach (var networkInterface in interfaces)
        {
            if (networkInterface.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
            {
                continue;
            }

            System.Net.NetworkInformation.UnicastIPAddressInformationCollection addresses;
            try
            {
                addresses = networkInterface.GetIPProperties().UnicastAddresses;
            }
            catch (Exception)
            {
                continue;
            }

            foreach (var address in addresses)
            {
                if (!System.Net.IPAddress.IsLoopback(address.Address))
                {
                    yield return address.Address;
                }
            }
        }
    }
}
