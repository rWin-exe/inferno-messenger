using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Configuration;
using Inferno.Server.Security;
using Inferno.Server.Services;
using Xunit;

namespace Inferno.Tests;

public sealed class ServerCertificateRenewalTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"inferno-cert-{Guid.NewGuid():N}");

    public ServerCertificateRenewalTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public void A_new_server_gets_its_own_self_signed_certificate_for_three_years()
    {
        var material = SecretFiles.EnsureServerCertificate(_directory, "chat.example.com");
        using var certificate = Load(material);

        Assert.True(SecretFiles.IsOwnSelfSigned(certificate));
        Assert.InRange(
            certificate.NotAfter.ToUniversalTime() - DateTime.UtcNow,
            SecretFiles.SelfSignedLifetime - TimeSpan.FromDays(2),
            SecretFiles.SelfSignedLifetime);
        Assert.False(SecretFiles.RenewSelfSignedIfDue(material, "chat.example.com", DateTimeOffset.UtcNow));
    }

    [Fact]
    public void A_certificate_that_expires_soon_is_renewed_with_the_same_key()
    {
        var material = SecretFiles.EnsureServerCertificate(_directory, "chat.example.com");
        ReissueOwn(material, expiresIn: TimeSpan.FromDays(30));
        using var before = Load(material);
        var now = DateTimeOffset.UtcNow;

        Assert.True(SecretFiles.RenewSelfSignedIfDue(material, "chat.example.com", now));

        using var after = Load(material);
        Assert.True(SecretFiles.IsOwnSelfSigned(after));
        Assert.Equal(SecretFiles.PublicKeyHash(before), SecretFiles.PublicKeyHash(after));
        Assert.NotEqual(before.GetCertHash(HashAlgorithmName.SHA256), after.GetCertHash(HashAlgorithmName.SHA256));
        Assert.True(after.NotAfter.ToUniversalTime() > now.UtcDateTime.AddDays(1_000));
        Assert.Contains("chat.example.com", SubjectAlternativeNames(after));

        // Loaded with its key, as Kestrel needs it.
        using var withKey = SecretFiles.LoadCertificate(material);
        Assert.True(withKey.HasPrivateKey);

        // Renewed once; the next check leaves it alone.
        Assert.False(SecretFiles.RenewSelfSignedIfDue(material, "chat.example.com", now));
    }

    [Fact]
    public void An_expired_certificate_is_renewed_as_well()
    {
        var material = SecretFiles.EnsureServerCertificate(_directory, null);
        ReissueOwn(material, expiresIn: TimeSpan.FromDays(-10));

        Assert.True(SecretFiles.RenewSelfSignedIfDue(material, null, DateTimeOffset.UtcNow));
        using var after = Load(material);
        Assert.True(after.NotAfter.ToUniversalTime() > DateTime.UtcNow);
    }

    [Fact]
    public void A_certificate_the_operator_put_in_place_is_never_renewed()
    {
        var material = SecretFiles.EnsureServerCertificate(_directory, null);
        using (var key = RSA.Create(2048))
        {
            var request = new CertificateRequest("CN=chat.example.com", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var now = DateTimeOffset.UtcNow;
            using var foreign = request.CreateSelfSigned(now.AddDays(-80), now.AddDays(10));
            File.WriteAllText(material.KeyPath, key.ExportPkcs8PrivateKeyPem());
            File.WriteAllText(material.CertificatePath, foreign.ExportCertificatePem());
        }

        var before = File.ReadAllText(material.CertificatePath);
        Assert.False(SecretFiles.RenewSelfSignedIfDue(material, null, DateTimeOffset.UtcNow));
        Assert.Equal(before, File.ReadAllText(material.CertificatePath));
    }

    [Fact]
    public void A_key_file_of_another_certificate_is_not_used_for_a_renewal()
    {
        var material = SecretFiles.EnsureServerCertificate(_directory, null);
        ReissueOwn(material, expiresIn: TimeSpan.FromDays(5));
        using (var other = RSA.Create(3072))
        {
            File.WriteAllText(material.KeyPath, other.ExportPkcs8PrivateKeyPem());
        }

        var before = File.ReadAllText(material.CertificatePath);
        Assert.False(SecretFiles.RenewSelfSignedIfDue(material, null, DateTimeOffset.UtcNow));
        Assert.Equal(before, File.ReadAllText(material.CertificatePath));
    }

    [Fact]
    public void The_running_server_presents_the_renewed_certificate()
    {
        var material = SecretFiles.EnsureServerCertificate(_directory, null);
        ReissueOwn(material, expiresIn: TimeSpan.FromDays(20));
        using var initial = SecretFiles.LoadCertificate(material);
        var holder = new ServerCertificateHolder(initial);
        var service = new ServerCertificateRenewalService(
            holder,
            material,
            new InfernoOptions(),
            TimeProvider.System,
            new ServerJobStatus(TimeProvider.System),
            NullLogger<ServerCertificateRenewalService>.Instance);

        Assert.True(service.RenewIfDue());

        Assert.NotSame(initial, holder.Current);
        Assert.True(holder.Current.HasPrivateKey);
        Assert.Equal(SecretFiles.PublicKeyHash(initial), SecretFiles.PublicKeyHash(holder.Current));
        Assert.True(holder.Current.NotAfter > initial.NotAfter);
        Assert.False(service.RenewIfDue());
    }

    /// <summary>Rewrites the generated certificate with the same key and another expiry.</summary>
    private static void ReissueOwn(ServerCertificateMaterial material, TimeSpan expiresIn)
    {
        using var key = RSA.Create();
        key.ImportFromPem(File.ReadAllText(material.KeyPath));
        var request = new CertificateRequest(SecretFiles.SelfSignedSubject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.Add(expiresIn).AddDays(-1_000), now.Add(expiresIn));
        File.WriteAllText(material.CertificatePath, certificate.ExportCertificatePem());
    }

    private static X509Certificate2 Load(ServerCertificateMaterial material) =>
        X509Certificate2.CreateFromPem(File.ReadAllText(material.CertificatePath));

    private static IEnumerable<string> SubjectAlternativeNames(X509Certificate2 certificate) =>
        certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>()
            .SelectMany(extension => extension.EnumerateDnsNames());

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch
        {
        }
    }
}
