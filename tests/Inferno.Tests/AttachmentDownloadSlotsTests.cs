using Inferno.Server.Services;
using Xunit;

namespace Inferno.Tests;

public sealed class AttachmentDownloadSlotsTests
{
    [Fact]
    public async Task A_member_runs_a_few_downloads_a_few_wait_and_more_are_refused()
    {
        var slots = new AttachmentDownloadSlots();
        var member = Guid.NewGuid();

        var running = new List<IDisposable>();
        for (var index = 0; index < AttachmentDownloadSlots.PerUser; index++)
        {
            running.Add(await slots.AcquireAsync(member, CancellationToken.None));
        }

        var waiting = Enumerable.Range(0, AttachmentDownloadSlots.QueuePerUser)
            .Select(_ => slots.AcquireAsync(member, CancellationToken.None).AsTask())
            .ToList();
        Assert.All(waiting, task => Assert.False(task.IsCompleted));

        var refused = await Assert.ThrowsAsync<ChatException>(() => slots.AcquireAsync(member, CancellationToken.None).AsTask());
        Assert.Equal("rate_limited", refused.Code);

        // Someone else is not affected.
        using (await slots.AcquireAsync(Guid.NewGuid(), CancellationToken.None))
        {
        }

        // A finished download lets the next one in.
        running[0].Dispose();
        var next = await waiting[0].WaitAsync(TimeSpan.FromSeconds(5));
        next.Dispose();

        // When the slots go away (the server stops), the ones still waiting
        // are refused; one may have taken the slot freed just before.
        // Observed here: left to fail unseen, they tripped the
        // unobserved-exception check of another test now and then.
        slots.Dispose();
        foreach (var task in waiting.Skip(1))
        {
            try
            {
                (await task).Dispose();
            }
            catch (ChatException late)
            {
                Assert.Equal("rate_limited", late.Code);
            }
        }
    }
}
