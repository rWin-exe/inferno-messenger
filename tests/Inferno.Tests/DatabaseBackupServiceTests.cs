using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Tests;

public sealed class DatabaseBackupServiceTests : IDisposable
{
    private readonly SqliteTestFactory _factory = new();
    private readonly string _dataDirectory = Path.Combine(
        Path.GetTempPath(),
        $"inferno-backup-test-{Guid.NewGuid():N}");
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 11, 19, 12, 0, 0, TimeSpan.Zero));
    private readonly ServerJobStatus _jobs;

    public DatabaseBackupServiceTests()
    {
        _jobs = new ServerJobStatus(_clock);
        Directory.CreateDirectory(_dataDirectory);
        using var db = _factory.CreateDbContext();
        db.Users.Add(new User
        {
            Id = Guid.NewGuid(),
            Username = "alice",
            DisplayName = "Alice",
            PasswordHash = "hash",
            Role = InfernoRoles.Admin,
            Accent = "#ffffff",
            CreatedAt = _clock.Now,
            LastSeenAt = _clock.Now
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task A_snapshot_is_a_complete_private_copy_of_the_database()
    {
        using var service = CreateService();

        var backup = await service.CreateSnapshotAsync(CancellationToken.None);

        var path = Path.Combine(service.BackupDirectory, backup.FileName);
        Assert.True(File.Exists(path));
        Assert.Equal(new FileInfo(path).Length, backup.SizeBytes);
        Assert.Equal(_clock.Now, backup.CreatedAt);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }

        await using var copy = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await copy.OpenAsync();
        await using var command = copy.CreateCommand();
        command.CommandText = "SELECT Username FROM users";
        Assert.Equal("alice", await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Only_the_newest_snapshots_are_kept()
    {
        using var service = CreateService(retain: 2);

        var first = await service.CreateSnapshotAsync(CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(1));
        var second = await service.CreateSnapshotAsync(CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(1));
        var third = await service.CreateSnapshotAsync(CancellationToken.None);

        var names = service.List().Select(backup => backup.FileName).ToArray();
        Assert.Equal([third.FileName, second.FileName], names);
        Assert.False(File.Exists(Path.Combine(service.BackupDirectory, first.FileName)));
    }

    [Fact]
    public async Task Foreign_files_are_neither_listed_nor_pruned()
    {
        using var service = CreateService(retain: 1);
        Directory.CreateDirectory(service.BackupDirectory);
        var foreign = Path.Combine(service.BackupDirectory, "inferno-manual-copy.db");
        await File.WriteAllTextAsync(foreign, "x");

        await service.CreateSnapshotAsync(CancellationToken.None);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await service.CreateSnapshotAsync(CancellationToken.None);

        Assert.Single(service.List());
        Assert.True(File.Exists(foreign));
    }

    [Fact]
    public async Task What_an_interrupted_snapshot_left_behind_is_removed_with_the_next_one()
    {
        using var service = CreateService(retain: 1);
        Directory.CreateDirectory(service.BackupDirectory);
        // A crash or power loss during VACUUM INTO: a hidden file of up to
        // the size of the database that nothing lists or counts.
        var abandoned = Path.Combine(service.BackupDirectory, $".{Guid.NewGuid():N}.partial");
        await File.WriteAllTextAsync(abandoned, new string('x', 4096));
        Assert.Empty(service.List());

        await service.CreateSnapshotAsync(CancellationToken.None);

        Assert.False(File.Exists(abandoned));
        Assert.Single(service.List());
        Assert.Empty(Directory.EnumerateFiles(service.BackupDirectory, ".*.partial"));
    }

    [Fact]
    public async Task The_schedule_continues_from_the_newest_snapshot_after_a_restart()
    {
        var interval = TimeSpan.FromHours(24);
        using (var before = CreateService())
        {
            Assert.Equal(DatabaseBackupService.StartupDelay, before.FirstDelay(interval));
            await before.CreateSnapshotAsync(CancellationToken.None);
        }

        _clock.Advance(TimeSpan.FromHours(3));
        using var after = CreateService();
        Assert.Equal(TimeSpan.FromHours(21), after.FirstDelay(interval));

        _clock.Advance(TimeSpan.FromHours(30));
        Assert.Equal(DatabaseBackupService.StartupDelay, after.FirstDelay(interval));
    }

    [Fact]
    public async Task A_failed_snapshot_shows_in_the_server_status_until_one_works_again()
    {
        var changes = new List<ServerJobStatusDto>();
        _jobs.Changed += changes.Add;
        using var service = CreateService();
        // A file where the backup folder should be: nothing can be written.
        await File.WriteAllTextAsync(service.BackupDirectory, "in the way");

        await Assert.ThrowsAnyAsync<IOException>(() => service.CreateSnapshotAsync(CancellationToken.None));
        _clock.Advance(TimeSpan.FromHours(1));
        await Assert.ThrowsAnyAsync<IOException>(() => service.CreateSnapshotAsync(CancellationToken.None));

        var failing = BackupJob();
        Assert.Equal(ServerJobStates.Failing, failing.State);
        Assert.Equal(ServerJobFailures.IoError, failing.FailureCode);
        Assert.Equal(2, failing.ConsecutiveFailures);
        Assert.Equal(_clock.Now - TimeSpan.FromHours(1), failing.FailingSince);
        Assert.Null(failing.LastSuccessAt);
        Assert.DoesNotContain(service.BackupDirectory, failing.FailureMessage, StringComparison.Ordinal);

        File.Delete(service.BackupDirectory);
        _clock.Advance(TimeSpan.FromHours(1));
        var backup = await service.CreateSnapshotAsync(CancellationToken.None);

        var recovered = BackupJob();
        Assert.Equal(ServerJobStates.Ok, recovered.State);
        Assert.Equal(backup.CreatedAt, recovered.LastSuccessAt);
        Assert.Null(recovered.FailingSince);
        Assert.Equal(0, recovered.ConsecutiveFailures);
        Assert.Equal(_clock.Now - TimeSpan.FromHours(1), recovered.LastFailureAt);
        // Told when it started failing and when it worked again, not for the second failure.
        Assert.Equal([ServerJobStates.Failing, ServerJobStates.Ok], changes.Select(change => change.State));
    }

    [Fact]
    public async Task The_newest_snapshot_counts_as_the_last_backup_after_a_restart()
    {
        DatabaseBackupDto taken;
        using (var before = CreateService())
        {
            taken = await before.CreateSnapshotAsync(CancellationToken.None);
        }

        _clock.Advance(TimeSpan.FromDays(2));
        var restarted = new ServerJobStatus(_clock);
        using var after = CreateService(jobs: restarted, intervalHours: 0);
        Assert.Equal(ServerJobStates.Pending, Assert.Single(restarted.Snapshot()).State);

        // With automatic snapshots off the service is done once it has looked.
        await after.StartAsync(CancellationToken.None);
        await after.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));

        var job = Assert.Single(restarted.Snapshot());
        Assert.Equal(taken.CreatedAt, job.LastSuccessAt);
        // Automatic snapshots are off; that is not a failure.
        Assert.Equal(ServerJobStates.Off, job.State);
    }

    private ServerJobStatusDto BackupJob() =>
        Assert.Single(_jobs.Snapshot(), job => job.Id == ServerJobIds.Backup);

    private DatabaseBackupService CreateService(int retain = 7, ServerJobStatus? jobs = null, int intervalHours = 24)
    {
        var options = new InfernoOptions { DataDirectory = _dataDirectory };
        options.Backup.RetainCount = retain;
        options.Backup.IntervalHours = intervalHours;
        return new DatabaseBackupService(
            _factory,
            options,
            _clock,
            jobs ?? _jobs,
            NullLogger<DatabaseBackupService>.Instance);
    }

    public void Dispose()
    {
        _factory.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
