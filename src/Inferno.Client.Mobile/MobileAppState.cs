namespace Inferno.Client.Mobile;

public static class MobileAppState
{
    /// <summary>
    /// False until the platform reports the app in front (Android OnResume,
    /// iOS DidBecomeActive). The process also starts in the background (boot
    /// with the push-to-talk service on, a notification reply); treating
    /// that as foreground suppressed notifications and marked messages read
    /// on every device.
    /// </summary>
    public static bool IsForeground { get; private set; }

    public static event Action<bool>? ForegroundChanged;

    public static void SetForeground(bool isForeground)
    {
        if (IsForeground == isForeground)
        {
            return;
        }

        IsForeground = isForeground;
        ForegroundChanged?.Invoke(isForeground);
    }
}
