using Android.Content;
using AndroidX.Core.Content;
using Inferno.Client.Models;
using Inferno.Client.Android;
using Inferno.Client.Localization;

namespace Inferno.Client.Services;

public sealed class ScreenCaptureException(string message) : Exception(message);

public sealed class ScreenCaptureService : IAsyncDisposable
{
    private (int ResultCode, Intent? Data)? _permission;
    private LatestFrameUploader? _uploader;
    private bool _running;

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

    public async Task<ScreenCaptureOptions?> RequestAsync()
    {
        var activity = MainActivity.Current
            ?? throw new ScreenCaptureException(AppLocalization.Translate("Die Android-Aktivität ist nicht verfügbar."));
        var result = await AndroidScreenCapturePermission.RequestAsync(activity);
        if (result.ResultCode != (int)global::Android.App.Result.Ok || result.Data is null)
        {
            return null;
        }

        _permission = result;
        return new ScreenCaptureOptions(8, 1280, null, AppLocalization.Translate("Android-Bildschirm"));
    }

    public Task StartAsync(
        ScreenCaptureOptions options,
        Func<byte[], CancellationToken, Task> onFrame,
        CancellationToken cancellationToken = default)
    {
        if (_permission is not { } permission)
        {
            throw new ScreenCaptureException(AppLocalization.Translate("Die Bildschirmfreigabe wurde nicht freigegeben."));
        }

        if (_running)
        {
            throw new ScreenCaptureException(AppLocalization.Translate("Eine Bildschirmfreigabe läuft bereits."));
        }

        var context = global::Android.App.Application.Context;

        // One upload at a time, always the newest frame; each frame used to
        // start its own upload without waiting for the previous one.
        var uploader = new LatestFrameUploader(
            onFrame,
            LatestFrameUploader.DefaultMaxConsecutiveFailures,
            OnUploadsFailed,
            cancellationToken);
        _uploader = uploader;
        ScreenCaptureForegroundService.FrameAvailable = frame => uploader.Offer(frame);
        ScreenCaptureForegroundService.Ended = reason =>
        {
            _running = false;
            DisposeUploader();
            Ended?.Invoke(reason);
        };

        var intent = new Intent(context, typeof(ScreenCaptureForegroundService));
        intent.PutExtra("resultCode", permission.ResultCode);
        intent.PutExtra("data", permission.Data);
        ContextCompat.StartForegroundService(context, intent);
        _running = true;
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        var context = global::Android.App.Application.Context;
        try
        {
            context.StopService(new Intent(context, typeof(ScreenCaptureForegroundService)));
        }
        catch (Exception)
        {
        }

        _running = false;
        ScreenCaptureForegroundService.FrameAvailable = null;
        if (Interlocked.Exchange(ref _uploader, null) is { } uploader)
        {
            await uploader.DisposeAsync();
        }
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

    private void DisposeUploader()
    {
        if (Interlocked.Exchange(ref _uploader, null) is { } uploader)
        {
            _ = uploader.DisposeAsync().AsTask();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }
}
