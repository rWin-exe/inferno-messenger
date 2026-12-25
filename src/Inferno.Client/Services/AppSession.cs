using Inferno.Shared;
using Inferno.Shared.Contracts;

namespace Inferno.Client.Services;

public sealed class AppSession
{
    private readonly Lock _gate = new();
    private long _generation;
    private AuthResponse? _auth;
    private ServerInfoDto? _serverInfo;
    private Uri? _serverUri;
    private string? _certificateFingerprint;

    public event Action? Expired;

    /// <summary>
    /// False after a sign-in without "remember me": rotated refresh tokens
    /// must then stay in memory and never be written to the session file.
    /// </summary>
    public bool PersistAcrossRestarts { get; set; } = true;

    public bool IsAuthenticated
    {
        get
        {
            lock (_gate)
            {
                return _auth is not null;
            }
        }
    }

    public string? AccessToken
    {
        get
        {
            lock (_gate)
            {
                return _auth?.AccessToken;
            }
        }
    }

    public DateTimeOffset AccessTokenExpiresAt
    {
        get
        {
            lock (_gate)
            {
                return _auth?.AccessTokenExpiresAt ?? DateTimeOffset.MinValue;
            }
        }
    }

    public string? RefreshToken
    {
        get
        {
            lock (_gate)
            {
                return _auth?.RefreshToken;
            }
        }
    }

    public DateTimeOffset RefreshTokenExpiresAt
    {
        get
        {
            lock (_gate)
            {
                return _auth?.RefreshTokenExpiresAt ?? DateTimeOffset.MinValue;
            }
        }
    }

    /// <summary>
    /// Changes whenever the session is replaced or cleared. A refresh that
    /// started before a sign-out must not bring the session back afterwards.
    /// </summary>
    public long Generation
    {
        get
        {
            lock (_gate)
            {
                return _generation;
            }
        }
    }

    public UserDto? User
    {
        get
        {
            lock (_gate)
            {
                return _auth?.User;
            }
        }
    }

    /// <summary>
    /// The server's ID of this sign-in. It stays the same across refreshes;
    /// the device list marks it as this device, and notices it caused
    /// itself are not shown here.
    /// </summary>
    public Guid? SessionId
    {
        get
        {
            lock (_gate)
            {
                return _auth?.SessionId;
            }
        }
    }

    public ServerInfoDto? ServerInfo
    {
        get
        {
            lock (_gate)
            {
                return _serverInfo;
            }
        }
    }

    /// <summary>
    /// Limits published by the connected server, or the built-in defaults while
    /// no server info has arrived yet. Clients validate against these instead
    /// of a compiled-in copy so a server can raise or lower them.
    /// </summary>
    public InfernoLimits Limits
    {
        get
        {
            lock (_gate)
            {
                return _serverInfo?.Limits ?? InfernoLimits.Default;
            }
        }
    }

    public Uri? ServerUri
    {
        get
        {
            lock (_gate)
            {
                return _serverUri;
            }
        }
    }

    public string? CertificateFingerprint
    {
        get
        {
            lock (_gate)
            {
                return _certificateFingerprint;
            }
        }
    }

    public void Set(
        AuthResponse auth,
        ServerInfoDto serverInfo,
        Uri serverUri,
        string? certificateFingerprint)
    {
        lock (_gate)
        {
            _generation++;
            _auth = auth;
            // Re-clamp limits published by the server so a hand-edited or
            // out-of-date server cannot push an unsafe value into the client.
            serverInfo.Limits.Normalize();
            _serverInfo = serverInfo;
            _serverUri = serverUri;
            _certificateFingerprint = certificateFingerprint;
        }
    }

    /// <summary>
    /// Follows a renewed server certificate (see
    /// <see cref="ServerTrust.CertificateRenewed"/>). False when there is no
    /// session or nothing changed.
    /// </summary>
    public bool UpdateCertificateFingerprint(string fingerprint)
    {
        lock (_gate)
        {
            if (_auth is null ||
                string.Equals(_certificateFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            _certificateFingerprint = fingerprint;
            return true;
        }
    }

    public void UpdateAuth(AuthResponse auth)
    {
        lock (_gate)
        {
            _auth = auth;
        }
    }

    /// <summary>
    /// Applies refreshed tokens only to the session they were requested for:
    /// false when it was signed out or replaced in the meantime.
    /// </summary>
    public bool TryUpdateAuth(AuthResponse auth, long expectedGeneration)
    {
        lock (_gate)
        {
            if (_auth is null || _generation != expectedGeneration)
            {
                return false;
            }

            _auth = auth;
            return true;
        }
    }

    /// <summary>
    /// Takes over a refresh token another part of the app rotated and stored
    /// (see <see cref="PersistedSession.IsNewerThan"/>). The access token is
    /// left alone; the next refresh replaces both.
    /// </summary>
    public void AdoptRefreshToken(string refreshToken, DateTimeOffset expiresAt)
    {
        lock (_gate)
        {
            if (_auth is not null)
            {
                _auth = _auth with { RefreshToken = refreshToken, RefreshTokenExpiresAt = expiresAt };
            }
        }
    }

    public void UpdateUser(UserDto user)
    {
        lock (_gate)
        {
            if (_auth is not null)
            {
                _auth = _auth with { User = user };
            }
        }
    }

    public void UpdateServerInfo(ServerInfoDto serverInfo)
    {
        lock (_gate)
        {
            serverInfo.Limits.Normalize();
            _serverInfo = serverInfo;
        }
    }

    public PersistedSession CreatePersistedSession()
    {
        lock (_gate)
        {
            return new PersistedSession
            {
                ServerUrl = _serverUri?.GetLeftPart(UriPartial.Authority) ?? string.Empty,
                Username = _auth?.User.Username ?? string.Empty,
                DisplayName = _auth?.User.DisplayName ?? string.Empty,
                RefreshToken = _auth?.RefreshToken ?? string.Empty,
                RefreshTokenExpiresAt = _auth?.RefreshTokenExpiresAt ?? DateTimeOffset.MinValue,
                SessionId = _auth?.SessionId ?? Guid.Empty,
                CertificateFingerprint = _certificateFingerprint
            };
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _generation++;
            _auth = null;
            _serverInfo = null;
            _serverUri = null;
            _certificateFingerprint = null;
        }
    }

    public void NotifyExpired()
    {
        Expired?.Invoke();
    }
}
