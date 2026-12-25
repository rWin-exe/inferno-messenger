using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Services;

/// <summary>
/// Takes consistent snapshots of the SQLite database while the server keeps
/// running and keeps the newest <see cref="BackupOptions.RetainCount"/> of
/// them. <c>VACUUM INTO</c> reads one transaction-consistent state (writers
/// carry on in WAL mode) and writes a compacted copy, so no
/// <c>sqlite3</c> binary and no downtime are needed.
/// </summary>
/// <remarks>
/// A snapshot holds password hashes, encrypted 2FA secrets and every
/// non-E2EE message. It is created with mode 0600 in a 0700 directory and is
/// never offered for download through the API.
/// <para>
/// Every snapshot, automatic or taken by an administrator, reports to
/// <see cref="ServerJobIds.Backup"/>; the newest one in the folder counts as
/// the last success from before this run.
/// </para>
/// </remarks>
public sealed class DatabaseBackupService(
    IDbContextFactory<InfernoDbContext> dbFactory,
    InfernoOptions options,
    TimeProvider timeProvider,
    ServerJobStatus status,
    ILogger<DatabaseBackupService> logger) : BackgroundService
{
    private const string FilePrefix = "inferno-";
    private const string FileExtension = ".db";
    private const string TimestampFormat = "yyyyMMdd'T'HHmmssfff'Z'";

    /// <summary>
    /// The first automatic snapshot waits this long after start, so a server
    /// in a restart loop does not copy its database on every attempt.
    /// </summary>
    internal static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ServerJob _job = status.Job(ServerJobIds.Backup);

    public string BackupDirectory { get; } = options.Backup.ResolveDirectory(options.DataDirectory);

    /// <summary>Existing snapshots, newest first.</summary>
    public IReadOnlyList<DatabaseBackupDto> List()
    {
        if (!Directory.Exists(BackupDirectory))
        {
            return [];
        }

        List<DatabaseBackupDto> backups = [];
        foreach (var path in Directory.EnumerateFiles(BackupDirectory, $"{FilePrefix}*{FileExtension}"))
        {
            var name = Path.GetFileName(path);
            if (TryParseTimestamp(name, out var createdAt))
            {
                backups.Add(new DatabaseBackupDto(name, new FileInfo(path).Length, createdAt));
            }
        }

        backups.Sort((left, right) => right.CreatedAt.CompareTo(left.CreatedAt));
        return backups;
    }

    /// <summary>Writes a new snapshot, then removes those beyond the retention count.</summary>
    public async Task<DatabaseBackupDto> CreateSnapshotAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var snapshot = await WriteSnapshotAsync(cancellationToken);
            _job.Succeeded(snapshot.CreatedAt);
            return snapshot;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _job.Failed(exception);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Called under <see cref="_gate"/>.</summary>
    private async Task<DatabaseBackupDto> WriteSnapshotAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(BackupDirectory);
        FileSystemSecurity.RestrictDirectory(BackupDirectory);
        DeleteAbandonedPartials();

        var createdAt = timeProvider.GetUtcNow();
        var fileName = FilePrefix +
                       createdAt.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture) +
                       FileExtension;
        var target = Path.Combine(BackupDirectory, fileName);
        // VACUUM INTO refuses an existing file and leaves a partial one
        // behind on failure; a hidden temporary name keeps half-written
        // snapshots out of List() and the retention count.
        var partial = Path.Combine(BackupDirectory, $".{Guid.NewGuid():N}.partial");
        try
        {
            await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            {
                await db.Database.ExecuteSqlRawAsync("VACUUM INTO {0}", [partial], cancellationToken);
            }

            FileSystemSecurity.RestrictFile(partial);
            File.Move(partial, target, overwrite: true);
        }
        catch
        {
            TryDelete(partial);
            throw;
        }

        var size = new FileInfo(target).Length;
        logger.LogInformation(
            "Database snapshot {FileName} written ({Size} bytes).",
            fileName,
            size);
        Prune();
        return new DatabaseBackupDto(fileName, size, createdAt);
    }

    /// <summary>
    /// Removes what a snapshot interrupted by a crash, a kill or a power
    /// loss left behind. Such a file (hidden, up to the size of the
    /// database) is neither listed nor counted for the retention, so each
    /// interruption used to cost that much of the backup volume for good.
    /// Called under <see cref="_gate"/>: no snapshot is being written.
    /// </summary>
    private void DeleteAbandonedPartials()
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(BackupDirectory, ".*.partial"))
            {
                TryDelete(path);
                logger.LogWarning("Removed the unfinished database snapshot {File}.", Path.GetFileName(path));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not look for unfinished database snapshots.");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Newest() is { } newest)
        {
            _job.SucceededBefore(newest.CreatedAt);
        }

        if (options.Backup.IntervalHours <= 0)
        {
            _job.SwitchedOff();
            logger.LogInformation("Automatic database snapshots are off (Inferno:Backup:IntervalHours=0).");
            return;
        }

        var interval = TimeSpan.FromHours(options.Backup.IntervalHours);
        var delay = FirstDelay(interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, timeProvider, stoppingToken);
                await CreateSnapshotAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // A full disk or a locked file must not stop the schedule; the
                // next interval tries again.
                logger.LogError(exception, "Database snapshot failed; retrying on the next interval.");
            }

            delay = interval;
        }
    }

    public override void Dispose()
    {
        _gate.Dispose();
        base.Dispose();
    }

    /// <summary>
    /// Continues the schedule across restarts: the next snapshot is due one
    /// interval after the newest existing one, but never sooner than
    /// <see cref="StartupDelay"/>.
    /// </summary>
    internal TimeSpan FirstDelay(TimeSpan interval)
    {
        var newest = Newest();
        if (newest is null)
        {
            return StartupDelay;
        }

        var due = newest.CreatedAt + interval - timeProvider.GetUtcNow();
        return due > StartupDelay ? due : StartupDelay;
    }

    /// <summary>
    /// The newest snapshot, or null when there is none or the folder cannot
    /// be read. That is no reason to stop the server: the next snapshot fails
    /// on the same folder and reports why.
    /// </summary>
    private DatabaseBackupDto? Newest()
    {
        try
        {
            return List().FirstOrDefault();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not read the backup folder {Directory}.", BackupDirectory);
            return null;
        }
    }

    private void Prune()
    {
        foreach (var stale in List().Skip(options.Backup.RetainCount))
        {
            var path = Path.Combine(BackupDirectory, stale.FileName);
            if (TryDelete(path))
            {
                logger.LogInformation("Removed old database snapshot {FileName}.", stale.FileName);
            }
        }
    }

    private static bool TryParseTimestamp(string fileName, out DateTimeOffset createdAt)
    {
        createdAt = default;
        if (!fileName.StartsWith(FilePrefix, StringComparison.Ordinal) ||
            !fileName.EndsWith(FileExtension, StringComparison.Ordinal))
        {
            return false;
        }

        var stamp = fileName[FilePrefix.Length..^FileExtension.Length];
        if (!DateTime.TryParseExact(
                stamp,
                TimestampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out var parsed))
        {
            return false;
        }

        createdAt = new DateTimeOffset(parsed, TimeSpan.Zero);
        return true;
    }

    private bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not delete {Path}.", path);
            return false;
        }
    }
}
