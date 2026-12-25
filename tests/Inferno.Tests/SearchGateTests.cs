using Inferno.Server.Services;
using Xunit;

namespace Inferno.Tests;

public sealed class SearchGateTests
{
    [Fact]
    public async Task An_account_runs_one_search_at_a_time()
    {
        var gate = new SearchGate(TimeSpan.FromMilliseconds(20));
        var user = Guid.NewGuid();

        var first = await gate.EnterAsync(user, CancellationToken.None);
        var second = await Assert.ThrowsAsync<ChatException>(() => gate.EnterAsync(user, CancellationToken.None));
        Assert.Equal("rate_limited", second.Code);
        Assert.Equal(429, second.StatusCode);

        first.Dispose();
        first.Dispose(); // Releasing twice must not free a second slot.
        using var again = await gate.EnterAsync(user, CancellationToken.None);
    }

    [Fact]
    public async Task Only_a_few_searches_run_at_once_and_the_rest_is_turned_away()
    {
        var gate = new SearchGate(TimeSpan.FromMilliseconds(20));
        var running = new List<IDisposable>();
        for (var index = 0; index < SearchGate.MaxConcurrentSearches; index++)
        {
            running.Add(await gate.EnterAsync(Guid.NewGuid(), CancellationToken.None));
        }

        // A search that matches nothing reads a room's whole history on the
        // request thread; unbounded, a burst of them stalled everything else.
        var waiting = Guid.NewGuid();
        var refused = await Assert.ThrowsAsync<ChatException>(() => gate.EnterAsync(waiting, CancellationToken.None));
        Assert.Equal("rate_limited", refused.Code);

        running[0].Dispose();
        using var admitted = await gate.EnterAsync(waiting, CancellationToken.None);
        foreach (var lease in running)
        {
            lease.Dispose();
        }
    }

    [Fact]
    public async Task A_cancelled_wait_does_not_leave_the_account_marked_as_searching()
    {
        var gate = new SearchGate(TimeSpan.FromSeconds(30));
        var holders = new List<IDisposable>();
        for (var index = 0; index < SearchGate.MaxConcurrentSearches; index++)
        {
            holders.Add(await gate.EnterAsync(Guid.NewGuid(), CancellationToken.None));
        }

        var user = Guid.NewGuid();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gate.EnterAsync(user, cancellation.Token));

        holders.ForEach(lease => lease.Dispose());
        using var afterwards = await gate.EnterAsync(user, CancellationToken.None);
    }
}
