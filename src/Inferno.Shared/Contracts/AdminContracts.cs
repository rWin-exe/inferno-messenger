namespace Inferno.Shared.Contracts;

public sealed record AdminUserDto(
    Guid Id,
    string Username,
    string DisplayName,
    string Role,
    string Accent,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastSeenAt,
    bool IsOnline,
    DateTimeOffset? MutedUntil,
    bool IsBanned,
    string? BanReason);

public sealed record CreateInviteRequest(int ExpiresInDays, int MaxUses);

public sealed record InviteDto(
    Guid Id,
    string? Code,
    string CreatedByName,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    int MaxUses,
    int Uses,
    bool IsActive);

/// <param name="ResetTwoFactor">Also remove two-factor authentication (lost authenticator).</param>
public sealed record ResetPasswordRequest(bool ResetTwoFactor = false);

/// <param name="TemporaryPassword">Shown once; the user has to choose a new password after signing in.</param>
public sealed record ResetPasswordResponse(string TemporaryPassword);

/// <summary>A database snapshot in the server's backup directory.</summary>
public sealed record DatabaseBackupDto(string FileName, long SizeBytes, DateTimeOffset CreatedAt);

/// <summary>
/// The server's state for administrators (<c>GET /api/admin/status</c>): what
/// its background jobs last did in this run of the server, and a few facts
/// about the host.
/// </summary>
/// <param name="DataFreeBytes">Free space on the volume of the data directory; null when the server cannot tell.</param>
/// <param name="LastBackupAt">
/// The newest database snapshot, also one from before the server started;
/// null when there is none.
/// </param>
public sealed record ServerStatusDto(
    string Version,
    DateTimeOffset StartedAt,
    TimeSpan Uptime,
    long? DataFreeBytes,
    DateTimeOffset? LastBackupAt,
    IReadOnlyList<ServerJobStatusDto> Jobs);

/// <summary>One background job of the server, as this run of the server saw it.</summary>
/// <param name="Id">Stable id, one of <see cref="ServerJobIds"/>.</param>
/// <param name="State">One of <see cref="ServerJobStates"/>.</param>
/// <param name="LastFailureAt">The last failure, kept after the job works again.</param>
/// <param name="FailureCode">
/// Why the last failure happened, one of <see cref="ServerJobFailures"/>. The
/// server never passes on an exception's text: it can hold paths, values or
/// other data that are not for the app.
/// </param>
/// <param name="FailureMessage">The same as a short English sentence, for whoever reads the API.</param>
/// <param name="ConsecutiveFailures">Failures since the last success; 0 while the job works.</param>
/// <param name="FailingSince">The first of these failures; null while the job works.</param>
public sealed record ServerJobStatusDto(
    string Id,
    string State,
    DateTimeOffset? LastSuccessAt,
    DateTimeOffset? LastFailureAt,
    string? FailureCode,
    string? FailureMessage,
    int ConsecutiveFailures,
    DateTimeOffset? FailingSince);

/// <summary>Stable ids of the server's background jobs (<see cref="ServerJobStatusDto.Id"/>).</summary>
public static class ServerJobIds
{
    /// <summary>Database snapshots, automatic and taken by an administrator.</summary>
    public const string Backup = "backup";

    /// <summary>Deleting old messages, expired invites and sessions, and leftover files.</summary>
    public const string Retention = "retention";

    /// <summary>Deleting messages whose time is up and the keys nothing needs any more.</summary>
    public const string DisappearingMessages = "disappearing_messages";

    /// <summary>Rotating the at-rest key of the attachments, or finishing an interrupted rotation.</summary>
    public const string AttachmentKeyRotation = "attachment_key_rotation";

    /// <summary>Renewing the server's own self-signed TLS certificate (only with HTTPS).</summary>
    public const string CertificateRenewal = "certificate_renewal";

    /// <summary>The malware scanner for uploads (only when one is configured or required).</summary>
    public const string MalwareScanner = "malware_scanner";

    /// <summary>Free space on the data volume against the floor uploads must leave.</summary>
    public const string DiskSpace = "disk_space";

    /// <summary>The voice relay's UDP socket.</summary>
    public const string VoiceRelay = "voice_relay";
}

/// <summary>Values of <see cref="ServerJobStatusDto.State"/>.</summary>
public static class ServerJobStates
{
    /// <summary>The last run worked.</summary>
    public const string Ok = "ok";

    /// <summary>The last run failed; <see cref="ServerJobStatusDto.FailingSince"/> says since when.</summary>
    public const string Failing = "failing";

    /// <summary>Not run yet since the server started.</summary>
    public const string Pending = "pending";

    /// <summary>Switched off by configuration (automatic backups with <c>IntervalHours=0</c>).</summary>
    public const string Off = "off";
}

/// <summary>Values of <see cref="ServerJobStatusDto.FailureCode"/>.</summary>
public static class ServerJobFailures
{
    public const string DiskFull = "disk_full";
    public const string NoPermission = "no_permission";
    public const string DatabaseBusy = "database_busy";
    public const string DatabaseDamaged = "database_damaged";
    public const string IoError = "io_error";
    public const string Timeout = "timeout";
    public const string CryptoError = "crypto_error";

    /// <summary>clamd could not be reached or did not answer in time.</summary>
    public const string ScannerUnreachable = "scanner_unreachable";

    /// <summary>clamd answered with an error instead of a verdict.</summary>
    public const string ScannerError = "scanner_error";

    /// <summary>Scanning is required, but no scanner is configured.</summary>
    public const string ScannerMissing = "scanner_missing";

    /// <summary>Less free space than uploads must leave (<c>Inferno:Attachments:MinFreeDiskMegabytes</c>).</summary>
    public const string DiskLow = "disk_low";

    /// <summary>Some attachment files could not be re-encrypted; the rotation stays pending.</summary>
    public const string RotationIncomplete = "rotation_incomplete";

    /// <summary>The voice relay's socket keeps failing.</summary>
    public const string VoiceSocket = "voice_socket";

    public const string Unexpected = "unexpected";
}
