using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Inferno.Server.Configuration;
using Inferno.Server.Services;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Tests;

public sealed class ServerJobStatusTests
{
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 14, 3, 12, 0, TimeSpan.Zero));

    [Fact]
    public void A_job_is_pending_until_it_runs_and_tells_only_when_it_starts_failing_or_recovers()
    {
        var status = new ServerJobStatus(_clock);
        var changes = new List<ServerJobStatusDto>();
        status.Changed += changes.Add;
        var job = status.Job(ServerJobIds.Retention);
        Assert.Same(job, status.Job(ServerJobIds.Retention));
        Assert.Equal(ServerJobStates.Pending, Single(status).State);

        job.Succeeded();
        Assert.Equal(ServerJobStates.Ok, Single(status).State);
        Assert.Equal(_clock.Now, Single(status).LastSuccessAt);
        Assert.Empty(changes);

        _clock.Advance(TimeSpan.FromMinutes(30));
        var failedAt = _clock.Now;
        job.Failed(ServerJobFailures.DatabaseBusy);
        _clock.Advance(TimeSpan.FromMinutes(30));
        job.Failed(ServerJobFailures.DiskFull);

        var failing = Single(status);
        Assert.Equal(ServerJobStates.Failing, failing.State);
        Assert.Equal(2, failing.ConsecutiveFailures);
        Assert.Equal(failedAt, failing.FailingSince);
        Assert.Equal(_clock.Now, failing.LastFailureAt);
        Assert.Equal(ServerJobFailures.DiskFull, failing.FailureCode);
        Assert.Equal("No space left on the device.", failing.FailureMessage);
        Assert.Equal(_clock.Now - TimeSpan.FromHours(1), failing.LastSuccessAt);

        _clock.Advance(TimeSpan.FromMinutes(30));
        job.Succeeded();

        var recovered = Single(status);
        Assert.Equal(ServerJobStates.Ok, recovered.State);
        Assert.Equal(0, recovered.ConsecutiveFailures);
        Assert.Null(recovered.FailingSince);
        // The last failure stays for whoever looks later.
        Assert.Equal(ServerJobFailures.DiskFull, recovered.FailureCode);
        Assert.Equal(_clock.Now - TimeSpan.FromMinutes(30), recovered.LastFailureAt);
        Assert.Equal([ServerJobStates.Failing, ServerJobStates.Ok], changes.Select(change => change.State));
        Assert.Equal(failedAt, changes[0].FailingSince);
    }

    [Fact]
    public void A_success_from_before_the_start_neither_ends_a_failure_nor_hides_a_newer_success()
    {
        var status = new ServerJobStatus(_clock);
        var job = status.Job(ServerJobIds.Backup);
        job.Failed(ServerJobFailures.NoPermission);

        job.SucceededBefore(_clock.Now - TimeSpan.FromDays(1));
        Assert.Equal(ServerJobStates.Failing, Single(status).State);
        Assert.Equal(_clock.Now - TimeSpan.FromDays(1), Single(status).LastSuccessAt);

        job.Succeeded();
        job.SucceededBefore(_clock.Now - TimeSpan.FromDays(3));
        Assert.Equal(_clock.Now, Single(status).LastSuccessAt);
    }

    [Fact]
    public void A_job_switched_off_says_so_unless_it_fails()
    {
        var status = new ServerJobStatus(_clock);
        var job = status.Job(ServerJobIds.Backup);
        job.SwitchedOff();
        Assert.Equal(ServerJobStates.Off, Single(status).State);

        job.Succeeded();
        Assert.Equal(ServerJobStates.Off, Single(status).State);

        job.Failed(ServerJobFailures.DiskFull);
        Assert.Equal(ServerJobStates.Failing, Single(status).State);
    }

    [Fact]
    public void Jobs_are_listed_in_the_order_they_were_first_named()
    {
        var status = new ServerJobStatus(_clock);
        status.Job(ServerJobIds.Backup);
        status.Job(ServerJobIds.Retention);
        status.Job(ServerJobIds.Backup).Succeeded();
        status.Job(ServerJobIds.DiskSpace);

        Assert.Equal(
            [ServerJobIds.Backup, ServerJobIds.Retention, ServerJobIds.DiskSpace],
            status.Snapshot().Select(job => job.Id));
    }

    public static TheoryData<Exception, string> Failures => new()
    {
        { new SqliteException("database or disk is full", 13), ServerJobFailures.DiskFull },
        { new SqliteException("database is locked", 5), ServerJobFailures.DatabaseBusy },
        { new SqliteException("database disk image is malformed", 11), ServerJobFailures.DatabaseDamaged },
        { new SqliteException("attempt to write a readonly database", 8), ServerJobFailures.NoPermission },
        { new SqliteException("disk I/O error", 10), ServerJobFailures.IoError },
        { new DbUpdateException("wrapped", new SqliteException("database is locked", 5)), ServerJobFailures.DatabaseBusy },
        { new UnauthorizedAccessException("/srv/inferno/backups"), ServerJobFailures.NoPermission },
        { new IOException("No space left on device", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28), ServerJobFailures.DiskFull },
        { new IOException("The file exists"), ServerJobFailures.IoError },
        { new TimeoutException(), ServerJobFailures.Timeout },
        { new CryptographicException("bad key"), ServerJobFailures.CryptoError },
        { new AggregateException(new UnauthorizedAccessException()), ServerJobFailures.NoPermission },
        { new InvalidOperationException("something else"), ServerJobFailures.Unexpected }
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void Only_the_kind_of_failure_is_kept(Exception exception, string expected)
    {
        var status = new ServerJobStatus(_clock);
        status.Job(ServerJobIds.Backup).Failed(exception);

        var job = Single(status);
        Assert.Equal(expected, job.FailureCode);
        Assert.DoesNotContain(exception.Message, job.FailureMessage!, StringComparison.Ordinal);
    }

    [Fact]
    public void The_disk_check_fails_below_the_floor_uploads_need_and_recovers_above_it()
    {
        var status = new ServerJobStatus(_clock);
        var options = new InfernoOptions { DataDirectory = "/srv/inferno" };
        options.Attachments.MinFreeDiskMegabytes = 1024;
        long? free = 200L * 1024 * 1024;
        var monitor = new DiskSpaceMonitor(options, _clock, status) { FreeDiskProbe = _ => free };

        monitor.Check();
        Assert.Equal(ServerJobFailures.DiskLow, Single(status).FailureCode);
        Assert.Equal(ServerJobStates.Failing, Single(status).State);

        free = null;
        monitor.Check();
        Assert.Equal(1, Single(status).ConsecutiveFailures);

        free = 5L * 1024 * 1024 * 1024;
        monitor.Check();
        Assert.Equal(ServerJobStates.Ok, Single(status).State);

        // No floor: nothing is checked, as for the uploads.
        var notChecked = new ServerJobStatus(_clock);
        options.Attachments.MinFreeDiskMegabytes = 0;
        new DiskSpaceMonitor(options, _clock, notChecked) { FreeDiskProbe = _ => 0 }.Check();
        Assert.Empty(notChecked.Snapshot());
    }

    private static ServerJobStatusDto Single(ServerJobStatus status) => Assert.Single(status.Snapshot());
}
