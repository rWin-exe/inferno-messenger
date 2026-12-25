using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Inferno.Client.Services;

/// <summary>
/// TLS trust for the Inferno server.
/// <list type="bullet">
/// <item>A certificate the operating system validates for the server's host
/// name is accepted, as in a browser. When it differs from the pinned one the
/// pin follows it and <see cref="CertificateRenewed"/> is raised: a CA
/// certificate is replaced on every renewal (Let's Encrypt every 60-90 days),
/// and a strict leaf pin made every renewal look like an attack until the
/// user reset the server trust by hand.</item>
/// <item>A certificate the operating system does not validate (the server's
/// own self-signed one) is trusted only with its key pinned: from an
/// invitation (<see cref="InviteLink"/>) or after the user said yes to its
/// fingerprint. Until then the handshake fails and the key waits in
/// <see cref="UnconfirmedFingerprint"/>. A key other than the pinned one is
/// refused and kept in <see cref="LastMismatch"/> so the user can compare
/// both fingerprints with the operator.</item>
/// </list>
/// The pin is the SHA-256 of the server's public key (SubjectPublicKeyInfo);
/// people compare its first half (<see cref="Inferno.Shared.ServerKeyCode"/>,
/// logged as Server key code). The server renews its
/// self-signed certificate with the same key, so a renewal keeps the pin.
/// </summary>
/// <remarks>
/// <see cref="ValidateCertificate"/> runs on the threads doing TLS
/// handshakes, possibly several at once; the state is guarded by a lock.
/// </remarks>
public sealed class ServerTrust
{
    private readonly Lock _gate = new();
    private string? _pinnedFingerprint;
    private string? _observedFingerprint;
    private CertificateMismatch? _lastMismatch;
    private string? _unconfirmedFingerprint;

    /// <summary>
    /// The key of a server this device has not pinned yet, from the last
    /// handshake refused for it: the app asks whether to trust it.
    /// </summary>
    public string? UnconfirmedFingerprint
    {
        get
        {
            lock (_gate)
            {
                return _unconfirmedFingerprint;
            }
        }
    }

    public string? PinnedFingerprint
    {
        get
        {
            lock (_gate)
            {
                return _pinnedFingerprint;
            }
        }
        set
        {
            lock (_gate)
            {
                _pinnedFingerprint = value;
                _lastMismatch = null;
                _unconfirmedFingerprint = null;
            }
        }
    }

    public string? ObservedFingerprint
    {
        get
        {
            lock (_gate)
            {
                return _observedFingerprint;
            }
        }
        internal set
        {
            lock (_gate)
            {
                _observedFingerprint = value;
            }
        }
    }

    /// <summary>
    /// The last certificate that was refused because it did not match the
    /// pin, or null. Cleared when a new pin is set.
    /// </summary>
    public CertificateMismatch? LastMismatch
    {
        get
        {
            lock (_gate)
            {
                return _lastMismatch;
            }
        }
    }

    /// <summary>
    /// A certificate validated by the operating system replaced the pinned
    /// one (previous, new fingerprint). Raised on the handshake thread; the
    /// pin has already moved when it runs.
    /// </summary>
    public event Action<string, string>? CertificateRenewed;

    /// <summary>The pin for <paramref name="certificate"/>'s public key.</summary>
    public static string KeyPin(X509Certificate2 certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));

    public SocketsHttpHandler CreateHandler()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,

            // The API never redirects. Following one sent sign-in and token
            // requests (with their bodies, for 307/308) to whatever host the
            // answer named, and a redirect to a public HTTPS site replaced
            // the pin of a self-signed server with that site's certificate:
            // every later connection to the real server was then refused.
            AllowAutoRedirect = false
        };
        handler.SslOptions.RemoteCertificateValidationCallback = ValidateCertificate;
        return handler;
    }

    public bool ValidateCertificate(
        object sender,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors sslPolicyErrors)
    {
        if (certificate is not X509Certificate2 certificate2)
        {
            return false;
        }

        var keyPin = KeyPin(certificate2);
        string? renewedFrom = null;
        bool accepted;

        lock (_gate)
        {
            var pinned = string.IsNullOrWhiteSpace(_pinnedFingerprint) ? null : Normalize(_pinnedFingerprint);
            var matches = string.Equals(pinned, keyPin, StringComparison.Ordinal);
            if (sslPolicyErrors == SslPolicyErrors.None)
            {
                // Valid chain for this host name: accepted whatever the pin
                // says. The pin follows so that later handshakes of this
                // process and the next start remember the current one.
                if (pinned is not null && !matches)
                {
                    renewedFrom = pinned;
                }

                Pin(keyPin);
                accepted = true;
            }
            else if (pinned is not null)
            {
                accepted = matches;
                if (accepted)
                {
                    _observedFingerprint = keyPin;
                }
                else
                {
                    _lastMismatch = new CertificateMismatch(pinned, keyPin);
                }
            }
            else
            {
                // A key nobody has confirmed yet: refused, and kept for the
                // question to the user. Whatever name the certificate
                // carries does not matter, the key is what gets pinned.
                _unconfirmedFingerprint = keyPin;
                accepted = false;
            }
        }

        if (renewedFrom is not null)
        {
            CertificateRenewed?.Invoke(renewedFrom, keyPin);
        }

        return accepted;
    }

    private void Pin(string fingerprint)
    {
        _observedFingerprint = fingerprint;
        _pinnedFingerprint = fingerprint;
        _lastMismatch = null;
        _unconfirmedFingerprint = null;
    }

    /// <summary>The hex digits of a pin in pairs (for logs); people compare <see cref="Inferno.Shared.ServerKeyCode"/>.</summary>
    public static string FormatFingerprint(string fingerprint)
    {
        var hex = Normalize(fingerprint);
        return string.Join(':', Enumerable.Range(0, hex.Length / 2).Select(index => hex.Substring(index * 2, 2)));
    }

    private static string Normalize(string fingerprint) =>
        fingerprint.Replace(":", string.Empty, StringComparison.Ordinal).Trim().ToUpperInvariant();
}

/// <summary>A certificate refused because the server presented another one before.</summary>
public sealed record CertificateMismatch(string PinnedFingerprint, string PresentedFingerprint);
