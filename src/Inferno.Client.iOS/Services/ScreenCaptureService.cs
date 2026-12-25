using CoreGraphics;
using CoreImage;
using CoreMedia;
using CoreVideo;
using Foundation;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using ReplayKit;
using UIKit;

namespace Inferno.Client.Services;

public sealed class ScreenCaptureException(string message) : Exception(message);

/// <summary>
/// In-app screen capture via ReplayKit. This captures the screen while the
/// Inferno app is in the foreground; a ReplayKit broadcast extension would be
/// needed for capture while the app is backgrounded.
/// </summary>
public sealed class ScreenCaptureService : IAsyncDisposable
{
    private readonly RPScreenRecorder _recorder = RPScreenRecorder.SharedRecorder;
    private readonly CIContext _ciContext = CIContext.FromOptions(null);
    private CancellationTokenSource? _cts;
    private LatestFrameUploader? _uploader;
    private DateTime _lastFrameAt;
    private int _frameIntervalMs;
    private int _maxWidth;
    private bool _running;
    private bool _stopping;

    public bool IsRunning => _running;

    public event Action<string>? Ended;

    /// <summary>
    /// Never raised here: the system captures the whole screen. (On the
    /// desktop a shared window can be hidden for a while.)
    /// </summary>
    public event Action<string?>? Paused
    {
        add { }
        remove { }
    }

    public Task<ScreenCaptureOptions?> RequestAsync()
    {
        if (!_recorder.Available)
        {
            return Task.FromResult<ScreenCaptureOptions?>(null);
        }

        return Task.FromResult<ScreenCaptureOptions?>(new ScreenCaptureOptions(
            8,
            1280,
            null,
            AppLocalization.Translate("iOS-Bildschirm")));
    }

    public Task StartAsync(
        ScreenCaptureOptions options,
        Func<byte[], CancellationToken, Task> onFrame,
        CancellationToken cancellationToken = default)
    {
        if (_running)
        {
            throw new ScreenCaptureException(AppLocalization.Translate("Bildschirmfreigabe läuft bereits."));
        }

        if (!_recorder.Available)
        {
            throw new ScreenCaptureException(AppLocalization.Translate("ReplayKit ist auf diesem Gerät nicht verfügbar."));
        }

        _maxWidth = Math.Max(320, options.MaxWidth);
        _frameIntervalMs = Math.Max(40, 1000 / Math.Max(1, options.Fps));
        _lastFrameAt = DateTime.MinValue;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // One upload at a time, always the newest frame; each frame used to
        // start its own upload without waiting for the previous one.
        _uploader = new LatestFrameUploader(
            onFrame,
            LatestFrameUploader.DefaultMaxConsecutiveFailures,
            OnUploadsFailed,
            _cts.Token);
        _stopping = false;
        _recorder.MicrophoneEnabled = false;

        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _recorder.StartCapture(OnSampleBuffer, error =>
            {
                if (error is not null)
                {
                    _running = false;
                    var message = AppLocalization.Translate("Bildschirmfreigabe konnte nicht gestartet werden.");
                    started.TrySetException(new ScreenCaptureException(message));
                    ClientLog.Warning("ReplayKit could not start: {Error}", error.LocalizedDescription);
                    Ended?.Invoke(message);
                    return;
                }

                _running = true;
                started.TrySetResult(true);
            });
        }
        catch (Exception exception)
        {
            _running = false;
            _cts.Cancel();
            var uploader = _uploader;
            _uploader = null;
            _ = uploader?.DisposeAsync().AsTask();
            _cts.Dispose();
            _cts = null;
            return Task.FromException(new ScreenCaptureException(
                $"{AppLocalization.Translate("Bildschirmfreigabe konnte nicht gestartet werden.")} {exception.Message}"));
        }

        return started.Task;
    }

    public async Task StopAsync()
    {
        var uploader = Interlocked.Exchange(ref _uploader, null);
        if (!_running)
        {
            if (uploader is not null)
            {
                await uploader.DisposeAsync();
            }

            return;
        }

        _running = false;
        _stopping = true;
        _cts?.Cancel();
        try
        {
            _recorder.StopCapture(error =>
            {
                if (error is not null)
                {
                    ClientLog.Warning("ReplayKit could not stop cleanly: {Error}", error.LocalizedDescription);
                }
            });
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "ReplayKit stop failed.");
        }

        if (uploader is not null)
        {
            await uploader.DisposeAsync();
        }

        _cts?.Dispose();
        _cts = null;
    }

    /// <summary>Uploads kept failing: end the share like a stopped capture.</summary>
    private void OnUploadsFailed(Exception exception)
    {
        if (!_running)
        {
            return;
        }

        Ended?.Invoke(AppLocalization.Format("Bildschirmfreigabe beendet: {0}", ErrorMessages.For(exception)));
        _ = StopAsync();
    }

    private void OnSampleBuffer(CMSampleBuffer sampleBuffer, RPSampleBufferType sampleType, NSError error)
    {
        if (error is not null || sampleType != RPSampleBufferType.Video || !_running || _stopping)
        {
            return;
        }

        var now = DateTime.UtcNow;
        if ((now - _lastFrameAt).TotalMilliseconds < _frameIntervalMs)
        {
            return;
        }

        _lastFrameAt = now;

        try
        {
            using var imageBuffer = sampleBuffer.GetImageBuffer();
            if (imageBuffer is not CVPixelBuffer pixelBuffer)
            {
                return;
            }

            using var ciImage = CIImage.FromImageBuffer(pixelBuffer);
            var extent = ciImage.Extent;
            if (extent.Width <= 0 || extent.Height <= 0)
            {
                return;
            }

            CIImage outputImage = ciImage;
            var scale = Math.Min(1.0, _maxWidth / extent.Width);
            if (scale < 0.999)
            {
                outputImage = ciImage.ImageByApplyingTransform(
                    CGAffineTransform.MakeScale((nfloat)scale, (nfloat)scale),
                    true);
            }

            try
            {
                using var cgImage = _ciContext.CreateCGImage(outputImage, outputImage.Extent);
                if (cgImage is null)
                {
                    return;
                }

                using var uiImage = UIImage.FromImage(cgImage);
                using var data = uiImage.AsJPEG(0.7f);
                if (data is null)
                {
                    return;
                }

                _uploader?.Offer(data.ToArray());
            }
            finally
            {
                if (!ReferenceEquals(outputImage, ciImage))
                {
                    outputImage.Dispose();
                }
            }
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not convert a ReplayKit frame.");
        }
    }

    public ValueTask DisposeAsync()
    {
        return new ValueTask(StopAsync());
    }
}
