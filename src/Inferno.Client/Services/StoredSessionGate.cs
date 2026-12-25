namespace Inferno.Client.Services;

/// <summary>
/// One user of the stored session at a time within the process: loading it,
/// refreshing it and saving the result. A refresh replaces the refresh token,
/// so two that refresh with the same stored token at once leave one of them
/// holding a token the server has already replaced, and the server ends the
/// session. On a phone, a reply typed into a notification can run while the
/// app starts in the same process.
/// </summary>
public static class StoredSessionGate
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<IDisposable> EnterAsync(CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken);
        return new Lease();
    }

    private sealed class Lease : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                Gate.Release();
            }
        }
    }
}
