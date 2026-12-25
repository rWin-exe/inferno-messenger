using Android.App;
using Android.Content;
using Android.Media.Projection;
using Inferno.Client.Localization;

namespace Inferno.Client.Android;

internal static class AndroidScreenCapturePermission
{
    public const int RequestCode = 7611;
    private static TaskCompletionSource<(int ResultCode, Intent? Data)>? _pending;

    public static Task<(int ResultCode, Intent? Data)> RequestAsync(Activity activity)
    {
        if (_pending is not null)
        {
            return _pending.Task;
        }

        _pending = new TaskCompletionSource<(int ResultCode, Intent? Data)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = (MediaProjectionManager?)activity.GetSystemService(Context.MediaProjectionService);
        if (manager is null)
        {
            _pending.TrySetException(new InvalidOperationException(
                AppLocalization.Translate("MediaProjection ist auf diesem Gerät nicht verfügbar.")));
            return _pending.Task;
        }

        activity.StartActivityForResult(manager.CreateScreenCaptureIntent(), RequestCode);
        return _pending.Task;
    }

    public static void Complete(int requestCode, Result resultCode, Intent? data)
    {
        if (requestCode != RequestCode)
        {
            return;
        }

        var pending = _pending;
        _pending = null;
        pending?.TrySetResult(((int)resultCode, data));
    }
}
