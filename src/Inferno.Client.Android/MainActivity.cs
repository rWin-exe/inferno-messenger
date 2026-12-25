using Android;
using Android.App;
using Android.Content.PM;
using Avalonia.Android;
using Android.Content;
using Android.Views;
using Android.Widget;
using Inferno.Client.Localization;
using Inferno.Client.Mobile;

namespace Inferno.Client.Android;

[Activity(Label = "@string/app_name", Theme = "@style/MyTheme.NoActionBar", MainLauncher = true,
    // Handled in place instead of recreating the activity: rotation, folding,
    // split screen and hardware keyboards.
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode |
                           ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize |
                           ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.Navigation,
    // One activity, in the app's own task: a link from the browser or the
    // camera app reaches the running app (OnNewIntent) instead of starting
    // a second activity in the caller's task, whose view could not show the
    // app's one main view. Notifications arrive in OnNewIntent as before.
    LaunchMode = LaunchMode.SingleTask,
    WindowSoftInputMode = SoftInput.AdjustResize)]
// inferno: links (invitations), tapped or read from a QR code by the camera
// app. Android matches the scheme case-sensitively, and the QR code carries
// it in capitals (INFERNO:J:…, alphanumeric mode); a scanner that passes the
// text on unchanged sends the capital one. Avalonia raises the link as an
// activation (IActivatableLifetime), handled in the shared App.
[IntentFilter(
    [Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataSchemes = ["inferno", "INFERNO"])]
public class MainActivity : AvaloniaMainActivity
{
    public static MainActivity? Current { get; private set; }
    private DateTimeOffset _lastBackPress = DateTimeOffset.MinValue;

    protected override void OnCreate(global::Android.OS.Bundle? savedInstanceState)
    {
        // Avalonia opens the link of the starting intent in base.OnCreate. An
        // activity the system recreates, or one reopened from the recent apps,
        // gets that same intent again: its link was opened the first time.
        if (savedInstanceState is not null ||
            (Intent?.Flags & ActivityFlags.LaunchedFromHistory) == ActivityFlags.LaunchedFromHistory)
        {
            Intent?.SetData(null);
        }

        base.OnCreate(savedInstanceState);
        Current = this;

        var permissions = new List<string>();
        if (global::Android.OS.Build.VERSION.SdkInt >= global::Android.OS.BuildVersionCodes.M &&
            CheckSelfPermission(Manifest.Permission.RecordAudio) != global::Android.Content.PM.Permission.Granted)
        {
            permissions.Add(Manifest.Permission.RecordAudio);
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
            CheckSelfPermission(Manifest.Permission.PostNotifications) != global::Android.Content.PM.Permission.Granted)
        {
            permissions.Add(Manifest.Permission.PostNotifications);
        }

        if (global::Android.OS.Build.VERSION.SdkInt <= global::Android.OS.BuildVersionCodes.P &&
            CheckSelfPermission(Manifest.Permission.WriteExternalStorage) != global::Android.Content.PM.Permission.Granted)
        {
            permissions.Add(Manifest.Permission.WriteExternalStorage);
        }

        if (permissions.Count > 0)
        {
            RequestPermissions([.. permissions], 1001);
        }

        OpenNotificationTarget(Intent);
    }

    /// <summary>
    /// A notification tapped or a link opened while the app was running (the
    /// activity is single-task, so the intent arrives here instead of a new
    /// activity). Avalonia raises the link in base.OnNewIntent.
    /// </summary>
    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        OpenNotificationTarget(intent);
    }

    /// <summary>
    /// Notifications carry their conversation; tapping one used to bring the
    /// app to the front wherever it was.
    /// </summary>
    private static void OpenNotificationTarget(Intent? intent)
    {
        var target = intent?.GetStringExtra(global::Inferno.Client.Services.QuickReplyReceiver.ExtraTarget);
        if (string.IsNullOrWhiteSpace(target))
        {
            return;
        }

        // Once: the activity keeps its intent across configuration changes.
        intent!.RemoveExtra(global::Inferno.Client.Services.QuickReplyReceiver.ExtraTarget);
        global::Inferno.Client.Services.DesktopNotificationService.Activate(target);
    }

    public override void OnBackPressed()
    {
        if (MobileBackNavigation.TryHandle())
        {
            _lastBackPress = DateTimeOffset.MinValue;
            return;
        }

        if (DateTimeOffset.UtcNow - _lastBackPress <= TimeSpan.FromSeconds(2))
        {
            _lastBackPress = DateTimeOffset.MinValue;
            MoveTaskToBack(true);
            return;
        }

        _lastBackPress = DateTimeOffset.UtcNow;
        Toast.MakeText(
            this,
            AppLocalization.Translate("Zum Minimieren erneut Zurück drücken"),
            ToastLength.Short)?.Show();
    }

    protected override void OnResume()
    {
        base.OnResume();
        MobileAppState.SetForeground(true);
    }

    protected override void OnPause()
    {
        MobileAppState.SetForeground(false);
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        if (ReferenceEquals(Current, this))
        {
            Current = null;
        }

        base.OnDestroy();
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        AndroidScreenCapturePermission.Complete(requestCode, resultCode, data);
        AndroidQrScanner.Complete(requestCode, resultCode);
    }
}
