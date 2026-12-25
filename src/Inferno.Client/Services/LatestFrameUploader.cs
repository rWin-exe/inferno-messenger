using System.Threading.Channels;

namespace Inferno.Client.Services;

/// <summary>
/// Sends screen frames one at a time, always the newest. While a frame is on
/// its way, a newer one replaces the one waiting behind it, so a slow
/// connection shows fewer but current frames instead of falling further
/// behind. Before, the desktop sent every frame in order (ffmpeg's pipe
/// filled up behind a slow upload and the viewers got old frames one after
/// another) and the mobile apps started an upload per frame without waiting,
/// all of them in parallel and none of them ever giving up.
/// </summary>
/// <remarks>
/// Frames are offered from any thread and sent from the thread pool. After
/// <c>maxConsecutiveFailures</c> failed uploads in a row the uploader stops,
/// records the last error in <see cref="Failure"/> and calls
/// <c>onGaveUp</c> once (on a pool thread).
/// </remarks>
public sealed class LatestFrameUploader : IAsyncDisposable
{
    /// <summary>Failed uploads in a row after which a screen share ends.</summary>
    public const int DefaultMaxConsecutiveFailures = 5;

    private readonly Channel<byte[]> _frames;
    private readonly Func<byte[], CancellationToken, Task> _upload;
    private readonly Action<Exception>? _onGaveUp;
    private readonly int _maxConsecutiveFailures;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stop;
    private readonly Task _loop;
    private long _sent;
    private long _replaced;
    private Exception? _failure;

    public LatestFrameUploader(
        Func<byte[], CancellationToken, Task> upload,
        int maxConsecutiveFailures,
        Action<Exception>? onGaveUp = null,
        CancellationToken cancellationToken = default,
        TimeProvider? timeProvider = null)
    {
        _upload = upload;
        _onGaveUp = onGaveUp;
        _maxConsecutiveFailures = Math.Max(1, maxConsecutiveFailures);
        _time = timeProvider ?? TimeProvider.System;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Room for one waiting frame; writing another drops the older one.
        _frames = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            },
            _ => Interlocked.Increment(ref _replaced));
        _loop = Task.Run(RunAsync);
    }

    /// <summary>Frames sent successfully.</summary>
    public long Sent => Interlocked.Read(ref _sent);

    /// <summary>Frames replaced by a newer one before they were sent.</summary>
    public long Replaced => Interlocked.Read(ref _replaced);

    /// <summary>The last upload error once the uploader gave up, otherwise null.</summary>
    public Exception? Failure => Volatile.Read(ref _failure);

    /// <summary>
    /// Queues <paramref name="frame"/> to be sent next, replacing a frame that
    /// is still waiting. False once the uploader has stopped.
    /// </summary>
    public bool Offer(byte[] frame) =>
        !_stop.IsCancellationRequested && _frames.Writer.TryWrite(frame);

    private async Task RunAsync()
    {
        var token = _stop.Token;
        var failures = 0;
        try
        {
            await foreach (var frame in _frames.Reader.ReadAllAsync(token))
            {
                try
                {
                    await _upload(frame, token);
                    Interlocked.Increment(ref _sent);
                    failures = 0;
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    failures++;
                    if (failures >= _maxConsecutiveFailures)
                    {
                        GiveUp(exception);
                        return;
                    }

                    // One lost frame (a network blip, a 429) is not worth
                    // ending the share; the next one replaces it anyway. A
                    // short pause keeps a struggling server from being hit
                    // with every frame.
                    ClientLog.WarningThrottled(
                        "screen-frame-upload",
                        exception,
                        "Screen frame upload failed ({Count} in a row); skipping the frame.",
                        failures);
                    await Task.Delay(Backoff(failures), _time, token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    internal static TimeSpan Backoff(int failures) =>
        TimeSpan.FromMilliseconds(Math.Min(2000, 250 * failures));

    private void GiveUp(Exception exception)
    {
        Volatile.Write(ref _failure, exception);
        _frames.Writer.TryComplete();
        _stop.Cancel();
        ClientLog.Warning(exception, "Screen frame uploads kept failing; the uploader stopped.");
        try
        {
            _onGaveUp?.Invoke(exception);
        }
        catch (Exception callbackException)
        {
            ClientLog.Warning(callbackException, "Ending the screen share after failed uploads failed.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _frames.Writer.TryComplete();
        _stop.Cancel();
        try
        {
            await _loop;
        }
        catch (Exception)
        {
        }

        _stop.Dispose();
    }
}
