using System.Collections.Concurrent;

namespace Inferno.Server.Services;

/// <summary>
/// Bounds how many message searches run at once.
/// </summary>
/// <remarks>
/// A search compares the lower-cased text of every unencrypted message of a
/// room with the query: a scan through a managed callback, synchronous on
/// the request thread (SQLite) and not interruptible when the caller gives
/// up. One that matches nothing reads the whole history of the room. The
/// request rate limit admits over a hundred of them at once per address,
/// enough to occupy the thread pool and with it chat and voice signalling.
/// A few at a time, and one per account, keeps a search what it is meant to
/// be: an occasional, cheap request.
/// </remarks>
public sealed class SearchGate
{
    internal const int MaxConcurrentSearches = 2;

    /// <summary>How long a search waits for its turn before it is turned away.</summary>
    internal static readonly TimeSpan MaxQueueTime = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _slots = new(MaxConcurrentSearches, MaxConcurrentSearches);
    private readonly ConcurrentDictionary<Guid, byte> _searching = new();
    private readonly TimeSpan _queueTime;

    public SearchGate()
        : this(MaxQueueTime)
    {
    }

    internal SearchGate(TimeSpan queueTime) => _queueTime = queueTime;

    /// <summary>
    /// Waits for a slot; dispose the result when the search is done. Throws
    /// <c>rate_limited</c> (429) when the account already searches or no slot
    /// frees up in time.
    /// </summary>
    public async Task<IDisposable> EnterAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (!_searching.TryAdd(userId, 0))
        {
            throw Busy();
        }

        try
        {
            if (!await _slots.WaitAsync(_queueTime, cancellationToken))
            {
                throw Busy();
            }
        }
        catch
        {
            _searching.TryRemove(userId, out _);
            throw;
        }

        return new Lease(this, userId);
    }

    private static ChatException Busy() =>
        new("rate_limited", "A search is already running. Try again in a moment.", StatusCodes.Status429TooManyRequests);

    private sealed class Lease(SearchGate gate, Guid userId) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            gate._slots.Release();
            gate._searching.TryRemove(userId, out _);
        }
    }
}
