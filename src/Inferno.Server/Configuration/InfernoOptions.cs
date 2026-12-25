using Serilog.Events;
using Inferno.Shared;

namespace Inferno.Server.Configuration;

public sealed class InfernoOptions
{
    public const string SectionName = "Inferno";

    public string Name { get; set; } = "Inferno";
    public string? Motd { get; set; } = "Willkommen in der Crew. Schnapp dir ein Headset und spring in den Voice.";
    public string DataDirectory { get; set; } = "data";
    public string? PublicHost { get; set; }

    public HttpOptions Http { get; set; } = new();
    public HttpsOptions Https { get; set; } = new();
    public VoiceOptions Voice { get; set; } = new();
    public AuthOptions Auth { get; set; } = new();
    public RegistrationOptions Registration { get; set; } = new();
    public RetentionOptions Retention { get; set; } = new();
    public PasskeyOptions Passkeys { get; set; } = new();
    public AttachmentsOptions Attachments { get; set; } = new();
    public InfernoLimits Limits { get; set; } = new();
    public ResourceOptions Resources { get; set; } = new();
    public RateLimitOptions RateLimits { get; set; } = new();
    public LoggingOptions Logging { get; set; } = new();
    public BackupOptions Backup { get; set; } = new();

    /// <summary>
    /// Clamps every configurable bound into a safe range. Runs once at startup
    /// so a hand-edited config cannot produce an unusable or unsafe server.
    /// </summary>
    public void Normalize()
    {
        Voice.Port = Math.Clamp(Voice.Port, 0, 65_535);
        Voice.MaxUsersPerChannel = Math.Clamp(Voice.MaxUsersPerChannel, 2, 64);
        Voice.Bitrate = Math.Clamp(Voice.Bitrate, 16_000, 64_000);
        Http.Port = Math.Clamp(Http.Port, 1, 65_535);
        Https.Port = Math.Clamp(Https.Port, 1, 65_535);
        Auth.AccessTokenMinutes = Math.Clamp(Auth.AccessTokenMinutes, 5, 120);
        Auth.RefreshTokenDays = Math.Clamp(Auth.RefreshTokenDays, 1, 90);
        Attachments.ClamAvPort = Math.Clamp(Attachments.ClamAvPort, 1, 65_535);
        Attachments.ScanTimeoutSeconds = Math.Clamp(Attachments.ScanTimeoutSeconds, 1, 120);
        Attachments.KeyRotationDays = Math.Clamp(Attachments.KeyRotationDays, 0, 3650);
        Attachments.MaxStoredMegabytesPerMember = Math.Clamp(Attachments.MaxStoredMegabytesPerMember, 0, 64 * 1024 * 1024);
        Attachments.MinFreeDiskMegabytes = Math.Clamp(Attachments.MinFreeDiskMegabytes, 0, 64 * 1024 * 1024);
        // 0 keeps messages forever; anything beyond a century is a typo, and
        // values near the date range made every retention sweep throw.
        Retention.ChatDays = Math.Clamp(Retention.ChatDays, 0, 36_500);
        Retention.WhisperDays = Math.Clamp(Retention.WhisperDays, 0, 36_500);
        Retention.SweepMinutes = Math.Clamp(Retention.SweepMinutes, 5, 1440);
        Limits.Normalize();

        Resources.MaxConcurrentConnections = Math.Clamp(Resources.MaxConcurrentConnections, 16, 100_000);
        Resources.MaxConnectionsPerNetwork = Math.Clamp(Resources.MaxConnectionsPerNetwork, 4, Resources.MaxConcurrentConnections);
        Resources.RequestHeadersTimeoutSeconds = Math.Clamp(Resources.RequestHeadersTimeoutSeconds, 5, 300);
        Resources.KeepAliveTimeoutSeconds = Math.Clamp(Resources.KeepAliveTimeoutSeconds, 30, 600);
        Resources.MaxSignalRReceiveBytes = Math.Clamp(Resources.MaxSignalRReceiveBytes, 4 * 1024, 4 * 1024 * 1024);
        Resources.PresenceGraceSeconds = Math.Clamp(Resources.PresenceGraceSeconds, 0, 120);

        RateLimits.AuthPermit = Math.Clamp(RateLimits.AuthPermit, 1, 10_000);
        RateLimits.AuthWindowSeconds = Math.Clamp(RateLimits.AuthWindowSeconds, 1, 3600);
        RateLimits.UploadPermit = Math.Clamp(RateLimits.UploadPermit, 1, 10_000);
        RateLimits.UploadWindowSeconds = Math.Clamp(RateLimits.UploadWindowSeconds, 1, 3600);
        RateLimits.ScreenTokenLimit = Math.Clamp(RateLimits.ScreenTokenLimit, 1, 100_000);
        RateLimits.ScreenTokensPerPeriod = Math.Clamp(RateLimits.ScreenTokensPerPeriod, 1, RateLimits.ScreenTokenLimit);
        RateLimits.PublicTokenLimit = Math.Clamp(RateLimits.PublicTokenLimit, 1, 100_000);
        RateLimits.PublicTokensPerPeriod = Math.Clamp(RateLimits.PublicTokensPerPeriod, 1, RateLimits.PublicTokenLimit);
        RateLimits.RealtimeTokenLimit = Math.Clamp(RateLimits.RealtimeTokenLimit, 2, 100_000);
        RateLimits.RealtimeTokensPerPeriod = Math.Clamp(RateLimits.RealtimeTokensPerPeriod, 1, RateLimits.RealtimeTokenLimit);

        Logging.RetainedFileCountLimit = Math.Clamp(Logging.RetainedFileCountLimit, 1, 365);
        Logging.Level = LoggingOptions.ParseLevel(Logging.Level).ToString();
        Backup.Normalize();
    }
}

public sealed class HttpOptions
{
    public int Port { get; set; } = 5080;
    public string BindAddress { get; set; } = "127.0.0.1";
}

public sealed class HttpsOptions
{
    public bool Enabled { get; set; } = true;
    public int Port { get; set; } = 5443;
    public string BindAddress { get; set; } = "0.0.0.0";
}

public sealed class VoiceOptions
{
    public int Port { get; set; } = 5444;
    public string BindAddress { get; set; } = "0.0.0.0";
    public string? AdvertisedHost { get; set; }
    public int MaxUsersPerChannel { get; set; } = 32;
    public int Bitrate { get; set; } = 32_000;
}

public sealed class AuthOptions
{
    public string? JwtKey { get; set; }
    public int AccessTokenMinutes { get; set; } = 15;
    public int RefreshTokenDays { get; set; } = 30;
}

public sealed class RegistrationOptions
{
    public bool Open { get; set; }
}

public sealed class AttachmentsOptions
{
    public string? ClamAvHost { get; set; }
    public int ClamAvPort { get; set; } = 3310;
    public bool RequireScan { get; set; }
    public int ScanTimeoutSeconds { get; set; } = 15;

    /// <summary>
    /// Megabytes of attachments one member may have stored on this server,
    /// sent ones included. 0 = no limit per member.
    /// </summary>
    public int MaxStoredMegabytesPerMember { get; set; } = 10_240;

    /// <summary>
    /// Uploads are refused while the data volume has less free space than
    /// this many megabytes, so attachments cannot use up the room the
    /// database, the logs and the snapshots need. 0 = not checked.
    /// </summary>
    public int MinFreeDiskMegabytes { get; set; } = 1024;

    /// <summary>
    /// Rotate the at-rest attachment key automatically once it is older than
    /// this many days. 0 turns scheduled rotation off; manual rotation and
    /// resuming an interrupted rotation work either way.
    /// </summary>
    public int KeyRotationDays { get; set; }

    /// <summary>
    /// With a passphrase, the server keeps a passphrase-protected copy of the
    /// attachment keys in <c>attachments/key-backup/</c> and restores the keys
    /// from it when <c>secrets/attachments.key*</c> is missing. At least
    /// <see cref="Security.AttachmentKeyBackup.MinPassphraseLength"/> characters.
    /// </summary>
    public string? KeyBackupPassphrase { get; set; }
}

public sealed class PasskeyOptions
{
    public bool Enabled { get; set; } = true;
    public string? RpId { get; set; }
    public string? Origin { get; set; }
}

/// <summary>
/// Server-local resource bounds. These are not published to clients because
/// they describe the host process, not the protocol.
/// </summary>
public sealed class ResourceOptions
{
    public int MaxConcurrentConnections { get; set; } = 512;

    /// <summary>
    /// Open connections per client network (IPv4 address or IPv6 /64);
    /// trusted proxies are not counted. A client uses two or three.
    /// </summary>
    public int MaxConnectionsPerNetwork { get; set; } = 64;

    public int RequestHeadersTimeoutSeconds { get; set; } = 20;
    public int KeepAliveTimeoutSeconds { get; set; } = 120;
    public int MaxSignalRReceiveBytes { get; set; } = 32 * 1024;

    /// <summary>
    /// Seconds a member stays listed as online after their last realtime
    /// connection broke (not: was closed). Clients reconnect within seconds;
    /// without the grace period every such flicker was an offline and an
    /// online notice to all clients. 0 turns it off.
    /// </summary>
    public int PresenceGraceSeconds { get; set; } = 12;
}

public sealed class RateLimitOptions
{
    public int AuthPermit { get; set; } = 12;
    public int AuthWindowSeconds { get; set; } = 60;
    public int UploadPermit { get; set; } = 10;
    public int UploadWindowSeconds { get; set; } = 60;
    public int ScreenTokenLimit { get; set; } = 120;
    public int ScreenTokensPerPeriod { get; set; } = 30;
    public int PublicTokenLimit { get; set; } = 120;
    public int PublicTokensPerPeriod { get; set; } = 60;

    /// <summary>
    /// The realtime hub per client network: negotiation and connection
    /// take one token each. Negotiation was exempt; every request reserved
    /// a connection on the server until it timed out unused.
    /// </summary>
    public int RealtimeTokenLimit { get; set; } = 120;

    public int RealtimeTokensPerPeriod { get; set; } = 60;

    /// <summary>
    /// Reverse proxies whose <c>X-Real-IP</c>/<c>X-Forwarded-For</c> headers
    /// name the real client, as IP addresses or CIDR networks (for example a
    /// Docker network such as <c>172.18.0.0/16</c> when the proxy runs in its
    /// own container). Loopback is always trusted; every other peer is
    /// partitioned by its socket address.
    /// </summary>
    public string[] TrustedProxies { get; set; } = [];
}

public sealed class LoggingOptions
{
    public string Level { get; set; } = "Information";
    public int RetainedFileCountLimit { get; set; } = 14;

    /// <summary>
    /// Parses the configured level and falls back to Information, so a typo in
    /// appsettings.json degrades logging instead of preventing startup.
    /// </summary>
    public static LogEventLevel ParseLevel(string? value) =>
        Enum.TryParse<LogEventLevel>(value?.Trim(), ignoreCase: true, out var level)
            ? level
            : LogEventLevel.Information;
}
