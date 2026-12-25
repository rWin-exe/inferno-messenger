using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Services;

/// <summary>
/// What the server's background jobs did in this run of the server: per job
/// the last success, the last failure with a short reason, how many failed
/// in a row and since when. The jobs used to only log their failures, and an
/// administrator learned of a failed backup by reading the server log.
/// </summary>
/// <remarks>
/// Kept in memory, because it describes this run. The one fact that must
/// survive a restart, the newest database snapshot, the backup service reads
/// from its folder at start (<see cref="ServerJob.SucceededBefore"/>).
/// </remarks>
public sealed class ServerJobStatus(TimeProvider timeProvider)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _jobs = new(StringComparer.Ordinal);

    /// <summary>
    /// A job started failing or works again; not raised for every failure,
    /// so that a job failing each minute does not flood the administrators.
    /// Raised outside the lock, on the thread of the job that reported.
    /// </summary>
    public event Action<ServerJobStatusDto>? Changed;

    /// <summary>
    /// The handle a job reports through, created on first use. A job takes
    /// it when it is created, so that it is listed (as pending) before its
    /// first run.
    /// </summary>
    public ServerJob Job(string id)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(id, out var entry))
            {
                entry = new Entry(id, _jobs.Count);
                _jobs[id] = entry;
            }

            return entry.Handle ??= new ServerJob(this, id);
        }
    }

    /// <summary>Every job, in the order they were first named.</summary>
    public IReadOnlyList<ServerJobStatusDto> Snapshot()
    {
        lock (_gate)
        {
            return _jobs.Values
                .OrderBy(entry => entry.Order)
                .Select(entry => entry.ToDto())
                .ToArray();
        }
    }

    /// <param name="at">When the work was done; null for now.</param>
    /// <param name="beforeThisRun">
    /// A success from before the server started (the newest snapshot on
    /// disk): it says nothing about a failure now.
    /// </param>
    internal void ReportSuccess(string id, DateTimeOffset? at, bool beforeThisRun)
    {
        ServerJobStatusDto? changed = null;
        lock (_gate)
        {
            var entry = _jobs[id];
            var when = at ?? timeProvider.GetUtcNow();
            if (entry.LastSuccessAt is not { } last || when > last)
            {
                entry.LastSuccessAt = when;
            }

            if (!beforeThisRun && entry.ConsecutiveFailures > 0)
            {
                entry.ConsecutiveFailures = 0;
                entry.FailingSince = null;
                changed = entry.ToDto();
            }
        }

        if (changed is not null)
        {
            Changed?.Invoke(changed);
        }
    }

    internal void ReportFailure(string id, string code)
    {
        ServerJobStatusDto? changed = null;
        lock (_gate)
        {
            var entry = _jobs[id];
            var now = timeProvider.GetUtcNow();
            entry.LastFailureAt = now;
            entry.FailureCode = code;
            if (entry.ConsecutiveFailures++ == 0)
            {
                entry.FailingSince = now;
                changed = entry.ToDto();
            }
        }

        if (changed is not null)
        {
            Changed?.Invoke(changed);
        }
    }

    internal void SwitchOff(string id)
    {
        lock (_gate)
        {
            _jobs[id].Off = true;
        }
    }

    /// <summary>
    /// The reason an administrator can act on, from the exception a job
    /// failed with. Only the kind of failure leaves the server; the text of
    /// the exception (paths, SQL, values) stays in the log.
    /// </summary>
    internal static string Classify(Exception exception) => exception switch
    {
        AggregateException { InnerExceptions.Count: 1 } aggregate => Classify(aggregate.InnerExceptions[0]),
        SqliteException sqlite => ClassifySqlite(sqlite.SqliteErrorCode),
        UnauthorizedAccessException => ServerJobFailures.NoPermission,
        IOException io when IsDiskFull(io) => ServerJobFailures.DiskFull,
        IOException => ServerJobFailures.IoError,
        TimeoutException => ServerJobFailures.Timeout,
        CryptographicException => ServerJobFailures.CryptoError,
        { InnerException: { } inner } => Classify(inner),
        _ => ServerJobFailures.Unexpected
    };

    /// <summary>A short English sentence for <paramref name="code"/>, for whoever reads the API.</summary>
    internal static string Describe(string code) => code switch
    {
        ServerJobFailures.DiskFull => "No space left on the device.",
        ServerJobFailures.NoPermission => "The server may not write there (permissions).",
        ServerJobFailures.DatabaseBusy => "The database was locked.",
        ServerJobFailures.DatabaseDamaged => "The database is damaged.",
        ServerJobFailures.IoError => "Reading or writing on the disk failed.",
        ServerJobFailures.Timeout => "The operation timed out.",
        ServerJobFailures.CryptoError => "A key or certificate could not be processed.",
        ServerJobFailures.ScannerUnreachable => "The malware scanner could not be reached.",
        ServerJobFailures.ScannerError => "The malware scanner answered with an error.",
        ServerJobFailures.ScannerMissing => "Scanning is required, but no malware scanner is configured.",
        ServerJobFailures.DiskLow => "Less free space than uploads must leave; uploads are refused.",
        ServerJobFailures.RotationIncomplete => "Some attachment files could not be re-encrypted.",
        ServerJobFailures.VoiceSocket => "The voice relay's socket keeps failing.",
        _ => "Unexpected error; see the server log."
    };

    // https://www.sqlite.org/rescode.html, primary result codes.
    private static string ClassifySqlite(int code) => code switch
    {
        13 => ServerJobFailures.DiskFull, // SQLITE_FULL
        5 or 6 => ServerJobFailures.DatabaseBusy, // SQLITE_BUSY, SQLITE_LOCKED
        11 or 26 => ServerJobFailures.DatabaseDamaged, // SQLITE_CORRUPT, SQLITE_NOTADB
        3 or 8 or 23 => ServerJobFailures.NoPermission, // SQLITE_PERM, SQLITE_READONLY, SQLITE_AUTH
        10 or 14 => ServerJobFailures.IoError, // SQLITE_IOERR, SQLITE_CANTOPEN
        _ => ServerJobFailures.Unexpected
    };

    /// <summary>
    /// "No space left": on Unix the exception carries the errno (ENOSPC 28,
    /// EDQUOT 122 on Linux and 69 on macOS and the BSDs), on Windows the
    /// HRESULT of ERROR_DISK_FULL or ERROR_HANDLE_DISK_FULL.
    /// </summary>
    private static bool IsDiskFull(IOException exception) => OperatingSystem.IsWindows()
        ? exception.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027)
        : exception.HResult == 28 || exception.HResult == (OperatingSystem.IsLinux() ? 122 : 69);

    private sealed class Entry(string id, int order)
    {
        public string Id { get; } = id;
        public int Order { get; } = order;
        public ServerJob? Handle { get; set; }
        public bool Off { get; set; }
        public DateTimeOffset? LastSuccessAt { get; set; }
        public DateTimeOffset? LastFailureAt { get; set; }
        public string? FailureCode { get; set; }
        public int ConsecutiveFailures { get; set; }
        public DateTimeOffset? FailingSince { get; set; }

        private string State =>
            ConsecutiveFailures > 0 ? ServerJobStates.Failing
            : Off ? ServerJobStates.Off
            : LastSuccessAt is not null ? ServerJobStates.Ok
            : ServerJobStates.Pending;

        public ServerJobStatusDto ToDto() => new(
            Id,
            State,
            LastSuccessAt,
            LastFailureAt,
            FailureCode,
            FailureCode is null ? null : Describe(FailureCode),
            ConsecutiveFailures,
            FailingSince);
    }
}

/// <summary>A job's handle to <see cref="ServerJobStatus"/>.</summary>
public sealed class ServerJob
{
    private readonly ServerJobStatus _status;

    internal ServerJob(ServerJobStatus status, string id)
    {
        _status = status;
        Id = id;
    }

    public string Id { get; }

    /// <summary>The job ran and did what it should.</summary>
    /// <param name="at">
    /// When the work was done, if that is what an administrator should see
    /// (a snapshot's time, as its file name keeps it); null for now.
    /// </param>
    public void Succeeded(DateTimeOffset? at = null) => _status.ReportSuccess(Id, at, beforeThisRun: false);

    /// <summary>
    /// The job last worked at <paramref name="at"/>, before this run of the
    /// server (the newest snapshot in the backup folder). It does not end a
    /// failure.
    /// </summary>
    public void SucceededBefore(DateTimeOffset at) => _status.ReportSuccess(Id, at, beforeThisRun: true);

    /// <summary>The job failed with <paramref name="exception"/>; only its kind is kept.</summary>
    public void Failed(Exception exception) => Failed(ServerJobStatus.Classify(exception));

    /// <summary>The job failed for a reason of <see cref="ServerJobFailures"/>.</summary>
    public void Failed(string code) => _status.ReportFailure(Id, code);

    /// <summary>The job does not run because the configuration switched it off.</summary>
    public void SwitchedOff() => _status.SwitchOff(Id);
}
