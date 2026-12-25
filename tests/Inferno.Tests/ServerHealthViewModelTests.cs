using System.Globalization;
using Inferno.Client.ViewModels;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// What the „Serverzustand“ section and the warning in the shell make of a
/// status. Other tests switch the language for a moment while these run, so
/// they look at times, dates and counts; the German sentences are checked in
/// the integration tests, which run one at a time.
/// </summary>
public sealed class ServerHealthViewModelTests
{
    // Local noon, so that "today" and "yesterday" hold in every time zone.
    private static readonly DateTimeOffset Now = new(new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Local));

    [Fact]
    public void Everything_working_is_one_line_with_the_last_backup()
    {
        var texts = ServerHealthViewModel.Describe(
            Status(lastBackup: At(hour: 3, minute: 12), Job(ServerJobIds.Backup, ServerJobStates.Ok), Job(ServerJobIds.Retention, ServerJobStates.Ok)),
            Now);

        Assert.Empty(texts.Problems);
        Assert.Empty(texts.ShellHint);
        Assert.Contains("03:12", texts.Summary, StringComparison.Ordinal);
        Assert.Contains("0.1.0", texts.Facts, StringComparison.Ordinal);
        Assert.Contains("12 GB", texts.Facts, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failing_job_says_since_when_and_is_also_the_hint_in_the_shell()
    {
        var since = At(hour: 22, minute: 10, daysAgo: 1);
        var texts = ServerHealthViewModel.Describe(
            Status(
                lastBackup: At(hour: 3, minute: 0, daysAgo: 5),
                Job(ServerJobIds.Backup, ServerJobStates.Failing, since, ServerJobFailures.DiskFull),
                Job(ServerJobIds.Retention, ServerJobStates.Ok)),
            Now);

        var problem = Assert.Single(texts.Problems);
        Assert.Contains("22:10", problem, StringComparison.Ordinal);
        Assert.Equal(problem, texts.ShellHint);
        Assert.Contains(At(hour: 3, minute: 0, daysAgo: 5).ToLocalTime().ToString("dd.MM.yyyy", CultureInfo.CurrentCulture), texts.LastBackup, StringComparison.Ordinal);
    }

    [Fact]
    public void Several_failing_jobs_are_each_listed_and_counted_in_the_shell()
    {
        var texts = ServerHealthViewModel.Describe(
            Status(
                lastBackup: null,
                Job(ServerJobIds.Backup, ServerJobStates.Failing, At(hour: 1, minute: 0), ServerJobFailures.NoPermission),
                Job(ServerJobIds.DiskSpace, ServerJobStates.Failing, At(hour: 2, minute: 0), ServerJobFailures.DiskLow),
                Job(ServerJobIds.VoiceRelay, ServerJobStates.Ok)),
            Now);

        Assert.Equal(2, texts.Problems.Count);
        Assert.Contains("01:00", texts.Problems[0], StringComparison.Ordinal);
        Assert.Contains("02:00", texts.Problems[1], StringComparison.Ordinal);
        Assert.StartsWith("2 ", texts.ShellHint, StringComparison.Ordinal);
    }

    [Fact]
    public void Times_read_as_today_yesterday_or_the_date()
    {
        var today = ServerHealthViewModel.When(At(hour: 3, minute: 12), Now);
        var yesterday = ServerHealthViewModel.When(At(hour: 22, minute: 10, daysAgo: 1), Now);
        var older = ServerHealthViewModel.When(At(hour: 9, minute: 0, daysAgo: 3), Now);

        Assert.EndsWith("03:12", today, StringComparison.Ordinal);
        Assert.EndsWith("22:10", yesterday, StringComparison.Ordinal);
        Assert.NotEqual(today[..^5], yesterday[..^5]);
        Assert.Equal(At(hour: 9, minute: 0, daysAgo: 3).ToLocalTime().ToString("dd.MM.yyyy", CultureInfo.CurrentCulture), older);
    }

    [Theory]
    [InlineData(45, "45 min")]
    [InlineData(192, "3 h 12 min")]
    public void Uptime_below_a_day_is_hours_and_minutes(int minutes, string expected) =>
        Assert.Equal(expected, ServerHealthViewModel.FormatUptime(TimeSpan.FromMinutes(minutes)));

    private static DateTimeOffset At(int hour, int minute, int daysAgo = 0) =>
        new(Now.Date.AddDays(-daysAgo).AddHours(hour).AddMinutes(minute), Now.Offset);

    private static ServerJobStatusDto Job(
        string id,
        string state,
        DateTimeOffset? failingSince = null,
        string? failureCode = null) => new(
        id,
        state,
        state == ServerJobStates.Ok ? Now.AddHours(-1) : null,
        failingSince,
        failureCode,
        failureCode,
        failingSince is null ? 0 : 1,
        failingSince);

    private static ServerStatusDto Status(DateTimeOffset? lastBackup, params ServerJobStatusDto[] jobs) => new(
        "0.1.0",
        Now - TimeSpan.FromHours(3),
        TimeSpan.FromMinutes(185),
        12L * 1024 * 1024 * 1024,
        lastBackup,
        jobs);
}
