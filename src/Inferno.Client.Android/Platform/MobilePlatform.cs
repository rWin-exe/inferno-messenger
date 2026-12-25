using Android.Content;

namespace Inferno.Client.Mobile;

/// <summary>
/// Android side of the platform hooks the shared mobile UI in
/// <c>src/Inferno.Client.Mobile</c> calls. The iOS head defines the same
/// members; keep both in sync.
/// </summary>
public static class MobilePlatform
{
    public const string Name = "Android";

    public static bool IsAndroid => true;

    public static bool IsIos => false;

    /// <summary>Volume-down push-to-talk through the accessibility service.</summary>
    public static bool SupportsGlobalPushToTalk => true;

    /// <summary>
    /// Android has a system back gesture, so an edge swipe never closes an
    /// overlay inside the app; MainActivity routes it to
    /// <see cref="MobileBackNavigation"/>.
    /// </summary>
    public static bool EdgeSwipeClosesOverlays => false;

    public static bool UsesSafeAreaPadding => false;

    /// <summary>
    /// Reads a QR code with the camera (an invitation at sign-in, a new
    /// device of the account), or null on a device without a camera: then
    /// the invitation is pasted and the digits are compared.
    /// </summary>
    public static Func<Task<string?>>? QrScanner =>
        global::Inferno.Client.Android.MainActivity.Current is { } activity &&
        global::Inferno.Client.Android.AndroidQrScanner.IsAvailable(activity)
            ? global::Inferno.Client.Android.AndroidQrScanner.ScanAsync
            : null;

    /// <summary>
    /// Whether the active network costs per megabyte (mobile data, or a
    /// Wi-Fi the user marked as metered), as Android says; null without a
    /// network. Images are then not loaded on their own.
    /// </summary>
    public static bool? IsMeteredConnection =>
        global::Android.App.Application.Context.GetSystemService(Context.ConnectivityService) is
            global::Android.Net.ConnectivityManager manager && manager.ActiveNetwork is not null
            ? manager.IsActiveNetworkMetered
            : null;

    public static void OnServicesReady(IServiceProvider services)
    {
    }

    /// <summary>
    /// Keeps a voice call alive in the background (microphone foreground
    /// service) for as long as this shell is in one.
    /// </summary>
    public static void OnShellStarting(IServiceProvider services, Inferno.Client.ViewModels.ShellViewModel shell)
    {
        global::Inferno.Client.Android.VoiceCallNotification.Attach(shell);
    }

    /// <summary>
    /// The Storage Access Framework returns content:// tree URIs; without a
    /// persistable grant the folder is unusable after the app restarts.
    /// </summary>
    public static void KeepFolderAccess(string location)
    {
        if (!location.StartsWith("content://", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var uri = global::Android.Net.Uri.Parse(location);
            global::Inferno.Client.Android.MainActivity.Current?.ContentResolver?.TakePersistableUriPermission(
                uri!,
                ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
        }
        catch
        {
            // The selected folder remains usable for this session even if
            // the provider does not offer persistable permissions.
        }
    }
}
