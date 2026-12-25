using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Provider;
using AndroidX.Core.Content;
using Inferno.Client.Localization;
using Inferno.Client.Mobile.Services;

namespace Inferno.Client.Android;

/// <summary>
/// Reads a QR code with the camera: the camera app of the device takes one
/// photo into the app's own cache, which is read and deleted right away.
/// The app itself needs no camera permission for that.
/// </summary>
internal static class AndroidQrScanner
{
    public const int RequestCode = 7612;

    /// <summary>Longest side of the photo as it is read; a 12 megapixel photo is sampled down to it.</summary>
    private const int LongestSide = 2000;

    private static TaskCompletionSource<bool>? _pending;

    public static bool IsAvailable(Context context) =>
        context.PackageManager?.HasSystemFeature(PackageManager.FeatureCameraAny) == true;

    /// <summary>The text of the code in the photo the user takes, or null if there is none in it.</summary>
    public static async Task<string?> ScanAsync()
    {
        var activity = MainActivity.Current
                       ?? throw new InvalidOperationException(AppLocalization.Translate("Die Kamera ließ sich nicht öffnen."));
        if (_pending is not null)
        {
            throw new OperationCanceledException();
        }

        var directory = new Java.IO.File(activity.CacheDir, "scan");
        directory.Mkdirs();
        var photo = new Java.IO.File(directory, "code.jpg");
        photo.Delete();
        try
        {
            var uri = FileProvider.GetUriForFile(activity, $"{activity.PackageName}.scan", photo)
                      ?? throw new InvalidOperationException(AppLocalization.Translate("Die Kamera ließ sich nicht öffnen."));
            var intent = new Intent(MediaStore.ActionImageCapture);
            intent.PutExtra(MediaStore.ExtraOutput, uri);
            intent.ClipData = ClipData.NewRawUri(string.Empty, uri);
            intent.AddFlags(ActivityFlags.GrantWriteUriPermission | ActivityFlags.GrantReadUriPermission);
            var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending = pending;
            try
            {
                activity.StartActivityForResult(intent, RequestCode);
            }
            catch (Exception exception) when (exception is ActivityNotFoundException or Java.Lang.SecurityException)
            {
                _pending = null;
                throw new InvalidOperationException(AppLocalization.Translate("Die Kamera ließ sich nicht öffnen."), exception);
            }

            if (!await pending.Task)
            {
                throw new OperationCanceledException();
            }

            var path = photo.AbsolutePath;
            return await Task.Run(() => Decode(path));
        }
        finally
        {
            photo.Delete();
        }
    }

    public static void Complete(int requestCode, Result resultCode)
    {
        if (requestCode != RequestCode)
        {
            return;
        }

        var pending = _pending;
        _pending = null;
        pending?.TrySetResult(resultCode == Result.Ok);
    }

    private static string? Decode(string path)
    {
        var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
        BitmapFactory.DecodeFile(path, bounds);
        if (bounds.OutWidth <= 0 || bounds.OutHeight <= 0)
        {
            return null;
        }

        var sample = 1;
        while (Math.Max(bounds.OutWidth, bounds.OutHeight) / sample > LongestSide)
        {
            sample *= 2;
        }

        using var bitmap = BitmapFactory.DecodeFile(path, new BitmapFactory.Options { InSampleSize = sample });
        if (bitmap is null)
        {
            return null;
        }

        var width = bitmap.Width;
        var height = bitmap.Height;
        var pixels = new int[width * height];
        bitmap.GetPixels(pixels, 0, width, 0, 0, width, height);
        bitmap.Recycle();
        return QrImageDecoder.Decode(pixels, width, height);
    }
}
