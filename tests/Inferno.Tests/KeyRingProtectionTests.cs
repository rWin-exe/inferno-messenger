using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Server.Security;
using Xunit;

namespace Inferno.Tests;

public sealed class KeyRingProtectionTests : IDisposable
{
    private const string Purpose = "Inferno.TwoFactor.v1";
    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), $"inferno-keyring-{Guid.NewGuid():N}");

    public KeyRingProtectionTests() => Directory.CreateDirectory(_dataDirectory);

    [Fact]
    public void Protected_Secrets_Survive_A_New_Tls_Certificate()
    {
        SecretFiles.EnsureServerCertificate(_dataDirectory, "old.example.com");
        var stored = Protect("totp-secret");

        // What the deployment guide tells operators to do for a new host
        // name or a CA certificate.
        ReplaceTlsCertificate("new.example.com");

        Assert.Equal("totp-secret", Unprotect(stored));
    }

    [Fact]
    public void The_Key_Ring_Certificate_Is_Created_Once_And_Is_Not_The_Tls_Certificate()
    {
        var tls = SecretFiles.EnsureServerCertificate(_dataDirectory, "localhost");
        var first = SecretFiles.EnsureKeyRingCertificate(_dataDirectory);
        var second = SecretFiles.EnsureKeyRingCertificate(_dataDirectory);

        using var firstCertificate = SecretFiles.LoadCertificate(first);
        using var secondCertificate = SecretFiles.LoadCertificate(second);
        using var tlsCertificate = SecretFiles.LoadCertificate(tls);
        Assert.Equal(firstCertificate.Thumbprint, secondCertificate.Thumbprint);
        Assert.NotEqual(tlsCertificate.Thumbprint, firstCertificate.Thumbprint);
        Assert.True(firstCertificate.HasPrivateKey);

        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Assert.Equal(ownerOnly, File.GetUnixFileMode(first.KeyPath));
            Assert.Equal(ownerOnly, File.GetUnixFileMode(first.CertificatePath));
        }
    }

    [Fact]
    public void The_Key_Ring_Works_Without_Any_Tls_Certificate()
    {
        // HTTPS disabled behind a reverse proxy: there is no certificates folder.
        var stored = Protect("proxy-secret");

        Assert.Equal("proxy-secret", Unprotect(stored));
        Assert.False(Directory.Exists(Path.Combine(_dataDirectory, "certificates")));
    }

    [Fact]
    public async Task The_Loaded_Server_Certificate_Can_Serve_A_Tls_Handshake()
    {
        // Runs on every CI platform: on Windows the TLS stack rejects a
        // certificate whose private key only exists in memory.
        var material = SecretFiles.EnsureServerCertificate(_dataDirectory, "localhost");
        using var certificate = SecretFiles.LoadCertificate(material);
        Assert.True(certificate.HasPrivateKey);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var server = Task.Run(async () =>
        {
            using var accepted = await listener.AcceptTcpClientAsync(timeout.Token);
            await using var stream = new SslStream(accepted.GetStream());
            await stream.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions { ServerCertificate = certificate },
                timeout.Token);
            await stream.WriteAsync(new byte[] { 42 }, timeout.Token);
            await stream.FlushAsync(timeout.Token);
        });

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
        string? presentedThumbprint = null;
        await using var clientStream = new SslStream(
            client.GetStream(),
            leaveInnerStreamOpen: false,
            (_, presented, _, _) =>
            {
                // Self-signed: the test pins the certificate like the client does.
                presentedThumbprint = presented is null ? null : new X509Certificate2(presented).Thumbprint;
                return true;
            });
        await clientStream.AuthenticateAsClientAsync(
            new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.None
            },
            timeout.Token);

        var buffer = new byte[1];
        Assert.Equal(1, await clientStream.ReadAsync(buffer, timeout.Token));
        Assert.Equal(42, buffer[0]);
        Assert.Equal(certificate.Thumbprint, presentedThumbprint);
        await server;
    }

    private void ReplaceTlsCertificate(string publicHost)
    {
        Directory.Delete(Path.Combine(_dataDirectory, "certificates"), recursive: true);
        SecretFiles.EnsureServerCertificate(_dataDirectory, publicHost);
    }

    private string Protect(string value)
    {
        using var provider = BuildProvider();
        return provider.GetDataProtector(Purpose).Protect(value);
    }

    private string Unprotect(string value)
    {
        using var provider = BuildProvider();
        return provider.GetDataProtector(Purpose).Unprotect(value);
    }

    /// <summary>A fresh provider per call stands for a server restart.</summary>
    private ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddInfernoDataProtection(_dataDirectory);
        return services.BuildServiceProvider();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
        catch
        {
        }
    }
}
