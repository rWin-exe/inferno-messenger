using System.Threading.RateLimiting;

namespace Inferno.Server.Services;

/// <summary>
/// Bounds the downloads one member has running at once. Each holds its
/// stored file open and its block buffers until the client has read it, and
/// a reader may take its time down to the minimum rate (see
/// <see cref="Endpoints.SteadyDownloadResult"/>). A handful wait for a slot,
/// more are refused.
/// </summary>
public sealed class AttachmentDownloadSlots : IDisposable
{
    internal const int PerUser = 4;
    internal const int QueuePerUser = 16;

    private readonly PartitionedRateLimiter<Guid> _perUser = PartitionedRateLimiter.Create<Guid, Guid>(userId =>
        RateLimitPartition.GetConcurrencyLimiter(userId, _ => new ConcurrencyLimiterOptions
        {
            PermitLimit = PerUser,
            QueueLimit = QueuePerUser,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        }));

    /// <summary>A slot for one download; dispose it once the response has been sent.</summary>
    public async ValueTask<IDisposable> AcquireAsync(Guid userId, CancellationToken cancellationToken)
    {
        var lease = await _perUser.AcquireAsync(userId, 1, cancellationToken);
        if (!lease.IsAcquired)
        {
            lease.Dispose();
            throw new ChatException("rate_limited", "Too many downloads at once.", StatusCodes.Status429TooManyRequests);
        }

        return lease;
    }

    public void Dispose() => _perUser.Dispose();
}
