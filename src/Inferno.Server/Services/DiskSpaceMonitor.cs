using Inferno.Server.Configuration;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Services;

/// <summary>
/// Looks at the free space of the data volume every few minutes and reports
/// it to <see cref="ServerJobIds.DiskSpace"/>. Below
/// <see cref="AttachmentsOptions.MinFreeDiskMegabytes"/> uploads are refused,
/// and a little later the database and the snapshots cannot write: the
/// administrators should hear of it before the members do. With the floor at
/// 0 nothing is checked, as for the uploads.
/// </summary>
/// <remarks>
/// The change itself is logged once, where every job's is
/// (<see cref="ServerStatusNotifier"/>), not every five minutes.
/// </remarks>
public sealed class DiskSpaceMonitor(
    InfernoOptions options,
    TimeProvider timeProvider,
    ServerJobStatus status) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    private readonly ServerJob? _job = options.Attachments.MinFreeDiskMegabytes > 0
        ? status.Job(ServerJobIds.DiskSpace)
        : null;

    /// <summary>Free bytes on the volume of a directory, or null when unknown. Replaceable in tests.</summary>
    internal Func<string, long?> FreeDiskProbe { get; init; } = DataVolume.FreeBytes;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_job is null)
        {
            return;
        }

        using var timer = new PeriodicTimer(Interval, timeProvider);
        try
        {
            do
            {
                Check();
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One look at the free space; nothing is reported when it cannot be told.</summary>
    internal void Check()
    {
        if (_job is null || FreeDiskProbe(options.DataDirectory) is not { } free)
        {
            return;
        }

        if (free < options.Attachments.MinFreeDiskMegabytes * 1024L * 1024L)
        {
            _job.Failed(ServerJobFailures.DiskLow);
        }
        else
        {
            _job.Succeeded();
        }
    }
}
