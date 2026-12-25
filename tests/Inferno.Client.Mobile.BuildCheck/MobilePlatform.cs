namespace Inferno.Client.Mobile;

/// <summary>
/// Stand-in for the per-head MobilePlatform (src/Inferno.Client.Android and
/// src/Inferno.Client.iOS, Platform/MobilePlatform.cs). Keep the members in
/// sync with those two files.
/// </summary>
public static class MobilePlatform
{
    public const string Name = "BuildCheck";

    public static bool IsAndroid => true;

    public static bool IsIos => false;

    public static bool SupportsGlobalPushToTalk => true;

    public static bool EdgeSwipeClosesOverlays => false;

    public static bool UsesSafeAreaPadding => false;

    public static Func<Task<string?>>? QrScanner => null;

    public static bool? IsMeteredConnection => false;

    public static void OnServicesReady(IServiceProvider services)
    {
    }

    public static void OnShellStarting(IServiceProvider services, Inferno.Client.ViewModels.ShellViewModel shell)
    {
    }

    public static void KeepFolderAccess(string location)
    {
    }
}
