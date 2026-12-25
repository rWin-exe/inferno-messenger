using Android.AccessibilityServices;
using Android.App;
using Android.Content;
using Android.Views.Accessibility;
using Android.Views;
using Inferno.Client.Services;

namespace Inferno.Client.Android;

[Service(
    Label = "Inferno PTT",
    Exported = true,
    Permission = "android.permission.BIND_ACCESSIBILITY_SERVICE")]
[IntentFilter(new[] { "android.accessibilityservice.AccessibilityService" })]
[MetaData("android.accessibilityservice", Resource = "@xml/accessibility_service_config")]
public sealed class PttAccessibilityService : AccessibilityService
{
    public static event System.Action<bool>? PushToTalkChanged;
    public static event System.Action? Connected;
    public static bool IsConnected { get; private set; }

    /// <summary>
    /// Set while push-to-talk is in use. Only then is Volume-Down taken; at
    /// all other times the key keeps changing the volume as usual (it used
    /// to be swallowed system-wide for as long as the service was enabled).
    /// </summary>
    public static volatile bool IsArmed;

    private static volatile bool s_pressed;

    public override void OnAccessibilityEvent(AccessibilityEvent? e)
    {
    }

    public override void OnInterrupt()
    {
    }

    protected override void OnServiceConnected()
    {
        base.OnServiceConnected();
        IsConnected = true;
        Connected?.Invoke();
    }

    protected override bool OnKeyEvent(KeyEvent? e)
    {
        if (e?.KeyCode != Keycode.VolumeDown)
        {
            return false;
        }

        if (e.Action == KeyEventActions.Down)
        {
            if (!IsArmed)
            {
                return false;
            }

            // Held keys repeat; one press is one transmission.
            if (e.RepeatCount == 0 && !s_pressed)
            {
                s_pressed = true;
                ClientLog.Information("Android PTT pressed.");
                PushToTalkChanged?.Invoke(true);
            }

            return true;
        }

        if (e.Action == KeyEventActions.Up && s_pressed)
        {
            // Also when push-to-talk was disarmed while the key was held:
            // the press was ours, so is the release.
            s_pressed = false;
            ClientLog.Information("Android PTT released.");
            PushToTalkChanged?.Invoke(false);
            return true;
        }

        return false;
    }

    public override void OnDestroy()
    {
        IsConnected = false;
        s_pressed = false;
        PushToTalkChanged?.Invoke(false);
        base.OnDestroy();
    }
}
