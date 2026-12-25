using Inferno.Server.Configuration;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Services;

/// <summary>
/// Finishes an interrupted attachment key rotation after a restart and, when
/// <see cref="AttachmentsOptions.KeyRotationDays"/> is set, rotates the key
/// once it is older than that. Rotation is safe while the server is in use.
/// Each check and each rotation, also one an administrator starts, reports
/// to <see cref="ServerJobIds.AttachmentKeyRotation"/>.
/// </summary>
public sealed class AttachmentKeyRotationService(
    AttachmentService attachments,
    InfernoOptions options,
    TimeProvider timeProvider,
    ServerJobStatus status,
    ILogger<AttachmentKeyRotationService> logger) : BackgroundService
{
    internal static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);

    private readonly ServerJob _job = status.Job(ServerJobIds.AttachmentKeyRotation);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Let startup work finish before touching every attachment file.
            await Task.Delay(StartupDelay, timeProvider, stoppingToken);
            await SafeRunDueAsync(stoppingToken);

            using var timer = new PeriodicTimer(CheckInterval, timeProvider);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await SafeRunDueAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task SafeRunDueAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RunIfDueAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // The .next key stays in place; the next check resumes the rotation.
            logger.LogError(exception, "Attachment key rotation failed; retrying on the next check.");
        }
    }

    /// <returns>Whether a rotation ran.</returns>
    internal async Task<bool> RunIfDueAsync(CancellationToken cancellationToken)
    {
        string reason;
        if (attachments.KeyRotationPending)
        {
            reason = "resuming an interrupted rotation";
        }
        else if (options.Attachments.KeyRotationDays > 0 &&
                 attachments.CurrentKeyWrittenAt is { } writtenAt &&
                 timeProvider.GetUtcNow() - writtenAt >= TimeSpan.FromDays(options.Attachments.KeyRotationDays))
        {
            reason = $"key older than {options.Attachments.KeyRotationDays} days";
        }
        else
        {
            // Nothing pending and nothing due: the check itself worked.
            _job.Succeeded();
            return false;
        }

        logger.LogInformation("Rotating the attachment key ({Reason}).", reason);
        await RotateNowAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Rotates the key now and reports how it went: a rotation that left
    /// files on the old key stays pending and counts as failed until a later
    /// run finishes it.
    /// </summary>
    public async Task<AttachmentKeyRotationResult> RotateNowAsync(CancellationToken cancellationToken)
    {
        AttachmentKeyRotationResult result;
        try
        {
            result = await attachments.RotateKeyAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _job.Failed(exception);
            throw;
        }

        if (result.Completed)
        {
            _job.Succeeded();
        }
        else
        {
            _job.Failed(ServerJobFailures.RotationIncomplete);
        }

        return result;
    }
}
