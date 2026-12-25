using Microsoft.Extensions.DependencyInjection;
using Inferno.Client.iOS;
using Inferno.Client.Services;

namespace Inferno.Client.Mobile;

/// <summary>
/// iOS side of the platform hooks the shared mobile UI in
/// <c>src/Inferno.Client.Mobile</c> calls. The Android head defines the same
/// members; keep both in sync.
/// </summary>
public static class MobilePlatform
{
    public const string Name = "iOS";

    public static bool IsAndroid => false;

    public static bool IsIos => true;

    /// <summary>iOS offers no global hardware-key hook for push-to-talk.</summary>
    public static bool SupportsGlobalPushToTalk => false;

    /// <summary>
    /// iOS has no back button: a swipe from the left edge closes the topmost
    /// overlay, like a navigation controller.
    /// </summary>
    public static bool EdgeSwipeClosesOverlays => true;

    public static bool UsesSafeAreaPadding => true;

    /// <summary>
    /// No camera scanner on iOS yet: the invitation is pasted and the digits
    /// of a new device are compared.
    /// </summary>
    public static Func<Task<string?>>? QrScanner => null;

    private static readonly Lock PathGate = new();
    private static global::Network.NWPathMonitor? _pathMonitor;

    /// <summary>0 while unknown, 1 on an inexpensive network, 2 on cellular, a hotspot or in Low Data Mode.</summary>
    private static volatile int _pathCost;

    /// <summary>
    /// Whether the network costs per megabyte, as iOS says: cellular, a
    /// personal hotspot (expensive) or Low Data Mode (constrained); null until
    /// the first answer. Images are then not loaded on their own.
    /// </summary>
    public static bool? IsMeteredConnection
    {
        get
        {
            lock (PathGate)
            {
                if (_pathMonitor is null)
                {
                    var monitor = new global::Network.NWPathMonitor();
                    monitor.SnapshotHandler = path => _pathCost =
                        path.Status != global::Network.NWPathStatus.Satisfied ? 0
                        : path.IsExpensive || path.IsConstrained ? 2
                        : 1;
                    monitor.SetQueue(global::CoreFoundation.DispatchQueue.DefaultGlobalQueue);
                    monitor.Start();
                    _pathMonitor = monitor;
                }
            }

            return _pathCost switch
            {
                1 => false,
                2 => true,
                _ => null
            };
        }
    }

    public static void OnServicesReady(IServiceProvider services) =>
        // Install the UNUserNotificationCenter delegate before a notification
        // action can launch or wake the app.
        _ = services.GetRequiredService<DesktopNotificationService>();

    public static void OnShellStarting(IServiceProvider services, Inferno.Client.ViewModels.ShellViewModel shell)
    {
        iOSAudioSession.Configure();
        services.GetRequiredService<DesktopNotificationService>().EnsureAuthorization();
    }

    public static void KeepFolderAccess(string location)
    {
    }
}
