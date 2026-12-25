namespace Inferno.Client.Mobile;

/// <summary>
/// Lets the shell consume Android back presses before the activity applies its
/// double-back-to-minimize fallback. The handler returns true when it closed an
/// in-app layer.
/// </summary>
public static class MobileBackNavigation
{
    public static Func<bool>? Handler { get; set; }

    public static bool TryHandle() => Handler?.Invoke() == true;
}
