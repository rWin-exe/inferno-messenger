using Inferno.Client.Services;
using Xunit;

namespace Inferno.Tests;

public sealed class LatestFrameUploaderTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Frames_offered_during_an_upload_collapse_into_the_newest()
    {
        var sent = new List<byte>();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var uploader = new LatestFrameUploader(
            async (frame, _) =>
            {
                lock (sent)
                {
                    sent.Add(frame[0]);
                }

                if (frame[0] == 1)
                {
                    firstStarted.TrySetResult();
                    await releaseFirst.Task;
                }
                else
                {
                    secondSent.TrySetResult();
                }
            },
            maxConsecutiveFailures: 5);

        Assert.True(uploader.Offer([1]));
        await firstStarted.Task.WaitAsync(Wait);

        // A slow upload: three more frames arrive meanwhile.
        uploader.Offer([2]);
        uploader.Offer([3]);
        uploader.Offer([4]);
        releaseFirst.SetResult();
        await secondSent.Task.WaitAsync(Wait);

        lock (sent)
        {
            Assert.Equal([1, 4], sent);
        }

        Assert.Equal(2, uploader.Replaced);
    }

    [Fact]
    public async Task Uploads_never_overlap()
    {
        var active = 0;
        var maxActive = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        await using var uploader = new LatestFrameUploader(
            async (_, _) =>
            {
                var now = Interlocked.Increment(ref active);
                InterlockedMax(ref maxActive, now);
                await Task.Delay(5);
                Interlocked.Decrement(ref active);
                if (Interlocked.Increment(ref count) >= 5)
                {
                    done.TrySetResult();
                }
            },
            maxConsecutiveFailures: 5);

        for (var index = 0; index < 200 && !done.Task.IsCompleted; index++)
        {
            uploader.Offer([(byte)index]);
            await Task.Delay(1);
        }

        await done.Task.WaitAsync(Wait);
        Assert.Equal(1, Volatile.Read(ref maxActive));
    }

    [Fact]
    public async Task A_single_failure_is_skipped_and_the_next_frame_is_sent()
    {
        var attempts = 0;
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gaveUp = false;
        await using var uploader = new LatestFrameUploader(
            (frame, _) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    throw new HttpRequestException("blip");
                }

                delivered.TrySetResult();
                return Task.CompletedTask;
            },
            maxConsecutiveFailures: 3,
            onGaveUp: _ => gaveUp = true);

        uploader.Offer([1]);
        while (Volatile.Read(ref attempts) == 0)
        {
            await Task.Delay(5);
        }

        // The uploader pauses briefly after a failure; offer until it takes one.
        while (!delivered.Task.IsCompleted)
        {
            uploader.Offer([2]);
            await Task.Delay(20);
        }

        while (uploader.Sent == 0)
        {
            await Task.Delay(5);
        }

        Assert.False(gaveUp);
        Assert.Null(uploader.Failure);

        // An offer can land while the second frame is on its way and is then
        // sent as well. What must hold: the failed attempt is never counted.
        var sent = uploader.Sent;
        Assert.InRange(sent, 1, Volatile.Read(ref attempts) - 1);
    }

    [Fact]
    public async Task Repeated_failures_stop_the_uploader_once()
    {
        var gaveUp = 0;
        var stopped = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var uploader = new LatestFrameUploader(
            (_, _) => throw new HttpRequestException("down"),
            maxConsecutiveFailures: 2,
            onGaveUp: exception =>
            {
                Interlocked.Increment(ref gaveUp);
                stopped.TrySetResult(exception);
            });

        while (!stopped.Task.IsCompleted)
        {
            uploader.Offer([1]);
            await Task.Delay(20);
        }

        var failure = await stopped.Task.WaitAsync(Wait);
        Assert.IsType<HttpRequestException>(failure);
        Assert.Same(failure, uploader.Failure);
        Assert.False(uploader.Offer([2]));
        Assert.Equal(1, gaveUp);
    }

    [Fact]
    public async Task Disposing_cancels_a_running_upload_without_reporting_a_failure()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gaveUp = false;
        var uploader = new LatestFrameUploader(
            async (_, token) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            },
            maxConsecutiveFailures: 1,
            onGaveUp: _ => gaveUp = true);

        uploader.Offer([1]);
        await started.Task.WaitAsync(Wait);
        await uploader.DisposeAsync().AsTask().WaitAsync(Wait);

        Assert.False(gaveUp);
        Assert.Null(uploader.Failure);
        Assert.False(uploader.Offer([2]));
    }

    [Fact]
    public void Backoff_grows_and_is_capped()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(250), LatestFrameUploader.Backoff(1));
        Assert.Equal(TimeSpan.FromMilliseconds(1000), LatestFrameUploader.Backoff(4));
        Assert.Equal(TimeSpan.FromSeconds(2), LatestFrameUploader.Backoff(50));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value &&
               Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}
