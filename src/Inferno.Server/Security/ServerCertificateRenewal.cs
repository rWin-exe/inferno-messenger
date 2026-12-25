using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Inferno.Server.Configuration;
using Inferno.Server.Services;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Security;

/// <summary>
/// The certificate Kestrel presents. A renewal swaps it without a restart:
/// the HTTPS endpoint asks for it on every handshake.
/// </summary>
public sealed class ServerCertificateHolder(X509Certificate2 certificate)
{
    private X509Certificate2 _current = certificate;

    public X509Certificate2 Current => Volatile.Read(ref _current);

    /// <summary>Presents <paramref name="renewed"/> from the next handshake on.</summary>
    public void Replace(X509Certificate2 renewed) => Volatile.Write(ref _current, renewed);
}

/// <summary>
/// Renews the server's own self-signed certificate with the same key before
/// it expires (see <see cref="SecretFiles.RenewSelfSignedIfDue"/>): at the
/// start and then twice a day, so a server that runs for months without a
/// restart does not run out either. Each check reports to
/// <see cref="ServerJobIds.CertificateRenewal"/>.
/// </summary>
public sealed class ServerCertificateRenewalService(
    ServerCertificateHolder holder,
    ServerCertificateMaterial material,
    InfernoOptions options,
    TimeProvider timeProvider,
    ServerJobStatus status,
    ILogger<ServerCertificateRenewalService> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromHours(12);

    private readonly ServerJob _job = status.Job(ServerJobIds.CertificateRenewal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, timeProvider);
        do
        {
            RenewIfDue();
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <returns>True when a new certificate is presented from now on.</returns>
    internal bool RenewIfDue()
    {
        try
        {
            if (!SecretFiles.RenewSelfSignedIfDue(material, options.PublicHost, timeProvider.GetUtcNow()))
            {
                _job.Succeeded();
                return false;
            }

            var renewed = SecretFiles.LoadCertificate(material);
            holder.Replace(renewed);
            logger.LogInformation(
                "Renewed the self-signed TLS certificate with the same key; valid until {NotAfter:yyyy-MM-dd}. Apps keep trusting it.",
                renewed.NotAfter);
            _job.Succeeded();
            return true;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Could not renew the self-signed TLS certificate.");
            _job.Failed(exception);
            return false;
        }
    }
}
