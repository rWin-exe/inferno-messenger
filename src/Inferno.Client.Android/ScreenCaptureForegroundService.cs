using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Hardware.Display;
using Android.Media;
using Android.Media.Projection;
using Android.OS;
using Android.Views;
using AndroidX.Core.App;
using Inferno.Client.Services;
using Inferno.Client.Localization;

namespace Inferno.Client.Android;

[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMediaProjection)]
public sealed class ScreenCaptureForegroundService : Service
{
    private const string ChannelId = "inferno_screen_share";
    private const int NotificationId = 4701;
    private const int MaxWidth = 1280;
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(120);

    public static Action<byte[]>? FrameAvailable { get; set; }
    public static Action<string>? Ended { get; set; }

    private MediaProjection? _projection;
    private VirtualDisplay? _virtualDisplay;
    private ImageReader? _imageReader;
    private HandlerThread? _imageThread;
    private DateTime _lastFrameAt;
    private int _frameBusy;
    private bool _stopping;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent is null)
        {
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        StartInForeground();
        try
        {
            var resultCode = intent.GetIntExtra("resultCode", 0);
            Intent? data;
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                data = intent.GetParcelableExtra(
                    "data",
                    Java.Lang.Class.FromType(typeof(Intent))) as Intent;
            }
            else
            {
                data = intent.GetParcelableExtra("data") as Intent;
            }
            if (data is null)
            {
                throw new ScreenCaptureException(AppLocalization.Translate("Die Bildschirmfreigabe wurde nicht bestätigt."));
            }

            var manager = (MediaProjectionManager?)GetSystemService(MediaProjectionService);
            if (manager is null)
            {
                throw new ScreenCaptureException(AppLocalization.Translate("MediaProjection ist auf diesem Gerät nicht verfügbar."));
            }

            _projection = manager.GetMediaProjection(resultCode, data)
                ?? throw new ScreenCaptureException(AppLocalization.Translate("Die Bildschirmfreigabe konnte nicht gestartet werden."));
            _projection.RegisterCallback(new ProjectionCallback(this), new Handler(Looper.MainLooper!));
            StartVirtualDisplay(_projection);
            ClientLog.Information("Android screen sharing started.");
            return StartCommandResult.NotSticky;
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Android screen sharing failed to start.");
            Ended?.Invoke(exception.Message);
            StopSelf();
            return StartCommandResult.NotSticky;
        }
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnDestroy()
    {
        StopCapture();
        base.OnDestroy();
    }

    private void StartInForeground()
    {
        var manager = (NotificationManager?)GetSystemService(NotificationService);
        if (OperatingSystem.IsAndroidVersionAtLeast(26) && manager is not null)
        {
            var channel = new NotificationChannel(
                ChannelId,
                AppLocalization.Translate("Inferno-Bildschirmfreigabe"),
                NotificationImportance.Low);
            manager.CreateNotificationChannel(channel);
        }

        var openIntent = new Intent(this, typeof(MainActivity));
        openIntent.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        var pending = PendingIntent.GetActivity(
            this, 0, openIntent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

#pragma warning disable CS8602 // Android Java bindings lose fluent builder nullability.
        var notification = (new NotificationCompat.Builder(this, ChannelId)
            .SetSmallIcon(Resource.Drawable.ic_notification)
            .SetContentTitle(AppLocalization.Translate("Inferno teilt deinen Bildschirm"))
            .SetContentText(AppLocalization.Translate("Tippe, um Inferno zu öffnen."))
            .SetContentIntent(pending)
            .SetOngoing(true)
            .Build())!;
#pragma warning restore CS8602

        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            StartForeground(NotificationId, notification, ForegroundService.TypeMediaProjection);
        }
        else
        {
            StartForeground(NotificationId, notification);
        }
    }

    private void StartVirtualDisplay(MediaProjection projection)
    {
        var metrics = Resources?.DisplayMetrics;
        if (metrics is null || metrics.WidthPixels <= 0 || metrics.HeightPixels <= 0)
        {
            throw new ScreenCaptureException(AppLocalization.Translate("Die Bildschirmgröße ist nicht verfügbar."));
        }

        var width = metrics.WidthPixels;
        var height = metrics.HeightPixels;
        _imageReader = ImageReader.NewInstance(
            width,
            height,
            (ImageFormatType)Format.Rgba8888,
            2);
        // Copying, scaling and JPEG-encoding a frame takes tens of
        // milliseconds; on the main looper that held up the app's UI.
        _imageThread = new HandlerThread("InfernoScreenCapture");
        _imageThread.Start();
        _imageReader.SetOnImageAvailableListener(
            new ImageListener(this),
            new Handler(_imageThread.Looper!));
        _virtualDisplay = projection.CreateVirtualDisplay(
            "InfernoScreenShare",
            width,
            height,
            (int)metrics.DensityDpi,
            (DisplayFlags)16,
            _imageReader.Surface,
            null,
            null);
    }

    private void OnImageAvailable(ImageReader reader)
    {
        if (Interlocked.Exchange(ref _frameBusy, 1) != 0)
        {
            return;
        }

        Image? image = null;
        try
        {
            image = reader.AcquireLatestImage();
            if (image is null || image.GetPlanes() is not { Length: > 0 } planes)
            {
                return;
            }

            var now = DateTime.UtcNow;
            if (now - _lastFrameAt < FrameInterval)
            {
                return;
            }

            _lastFrameAt = now;

            var plane = planes[0];
            var width = image.Width;
            var height = image.Height;
            var pixelStride = plane.PixelStride;
            var rowStride = plane.RowStride;
            var rowPadding = rowStride - pixelStride * width;
            var paddedWidth = width + rowPadding / Math.Max(1, pixelStride);
            using var padded = Bitmap.CreateBitmap(paddedWidth, height, Bitmap.Config.Argb8888!);
            var buffer = plane.Buffer
                ?? throw new InvalidOperationException("The screen image has no pixel buffer.");
            buffer.Rewind();
            padded.CopyPixelsFromBuffer(buffer);

            using var cropped = Bitmap.CreateBitmap(padded, 0, 0, width, height);
            Bitmap frameBitmap = cropped;
            Bitmap? scaled = null;
            if (width > MaxWidth)
            {
                scaled = Bitmap.CreateScaledBitmap(
                    cropped,
                    MaxWidth,
                    Math.Max(2, height * MaxWidth / width),
                    true);
                frameBitmap = scaled;
            }

            using var jpeg = new MemoryStream();
            frameBitmap.Compress(Bitmap.CompressFormat.Jpeg!, 55, jpeg);
            scaled?.Dispose();
            if (jpeg.Length > 0 && jpeg.Length <= 2 * 1024 * 1024)
            {
                FrameAvailable?.Invoke(jpeg.ToArray());
            }
        }
        catch (Exception exception)
        {
            ClientLog.WarningThrottled("android-screen-frame", exception, "Could not encode an Android screen frame.");
        }
        finally
        {
            try
            {
                image?.Close();
                image?.Dispose();
            }
            catch (Exception)
            {
            }

            Interlocked.Exchange(ref _frameBusy, 0);
        }
    }

    private void StopCapture()
    {
        if (_stopping)
        {
            return;
        }

        _stopping = true;

        try
        {
            _imageReader?.SetOnImageAvailableListener(null, null);
            _imageReader?.Close();
        }
        catch (Exception)
        {
        }
        _imageReader = null;

        try
        {
            _imageThread?.QuitSafely();
        }
        catch (Exception)
        {
        }
        _imageThread = null;

        try
        {
            _virtualDisplay?.Release();
        }
        catch (Exception)
        {
        }
        _virtualDisplay = null;

        try
        {
            _projection?.Stop();
            _projection = null;
        }
        catch (Exception)
        {
        }

        FrameAvailable = null;
        Ended?.Invoke(AppLocalization.Translate("Bildschirmfreigabe beendet."));
    }

    private sealed class ImageListener(ScreenCaptureForegroundService owner) : Java.Lang.Object, ImageReader.IOnImageAvailableListener
    {
        public void OnImageAvailable(ImageReader? reader)
        {
            if (reader is not null)
            {
                owner.OnImageAvailable(reader);
            }
        }
    }

    private sealed class ProjectionCallback(ScreenCaptureForegroundService owner) : MediaProjection.Callback
    {
        public override void OnStop()
        {
            owner.StopCapture();
            owner.StopSelf();
        }
    }
}
