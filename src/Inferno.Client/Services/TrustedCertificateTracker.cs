namespace Inferno.Client.Services;

/// <summary>
/// Remembers a renewed server certificate (see
/// <see cref="ServerTrust.CertificateRenewed"/>) in the session and in the
/// trusted fingerprints of the settings, so that the settings window shows the
/// certificate in use and the next start pins it directly.
/// </summary>
/// <remarks>
/// The session file is deliberately not rewritten here: it also carries the
/// refresh token, and a write racing a token rotation could put a spent token
/// on disk. The next rotation writes the new fingerprint with it, and a stale
/// fingerprint there is harmless because a certificate with a valid chain is
/// accepted and re-pinned anyway.
/// </remarks>
public sealed class TrustedCertificateTracker : IDisposable
{
    private readonly ServerTrust _trust;
    private readonly AppSession _session;
    private readonly SettingsStore _settings;
    private readonly Action<Action> _post;

    /// <param name="post">
    /// Runs the update on the thread that owns the settings (the UI thread);
    /// the event itself is raised on a TLS handshake thread.
    /// </param>
    public TrustedCertificateTracker(
        ServerTrust trust,
        AppSession session,
        SettingsStore settings,
        Action<Action> post)
    {
        _trust = trust;
        _session = session;
        _settings = settings;
        _post = post;
        _trust.CertificateRenewed += OnCertificateRenewed;
    }

    public void Dispose()
    {
        _trust.CertificateRenewed -= OnCertificateRenewed;
    }

    private void OnCertificateRenewed(string previous, string renewed) =>
        _post(() =>
        {
            ClientLog.Information("Server certificate renewed with a valid chain; pin moved from {Previous} to {Renewed}.",
                ServerTrust.FormatFingerprint(previous),
                ServerTrust.FormatFingerprint(renewed));
            Remember(renewed);
        });

    private void Remember(string renewed)
    {
        _session.UpdateCertificateFingerprint(renewed);
        if (_session.ServerUri is not { } serverUri)
        {
            return;
        }

        var settings = _settings.Current;
        if (settings.TrustedFingerprints.TryGetValue(serverUri.Authority, out var stored) &&
            string.Equals(stored, renewed, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        settings.TrustedFingerprints[serverUri.Authority] = renewed;
        _settings.Save(settings);
    }
}
