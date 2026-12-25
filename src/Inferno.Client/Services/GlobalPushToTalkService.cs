using Inferno.Client.Localization;
using SharpHook;
using SharpHook.Data;

namespace Inferno.Client.Services;

public sealed class GlobalPushToTalkService : IDisposable
{
    private readonly Lock _gate = new();
    private IGlobalHook? _hook;
    private Task? _hookTask;
    private KeyCode? _keyCode;
    private bool _pressed;
    private bool _disposed;

    public bool IsRunning { get; private set; }
    public string? LastError { get; private set; }

    public event Action<bool>? PushToTalkChanged;

    public bool TryStart(string keyName)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            if (IsRunning && _keyCode == Map(keyName))
            {
                return true;
            }

            StopCore();

            var keyCode = Map(keyName);
            if (keyCode is null)
            {
                LastError = AppLocalization.Translate(
                    "Diese Taste kann nicht global verwendet werden.");
                return false;
            }

            try
            {
                var hook = new SimpleGlobalHook();
                hook.KeyPressed += OnKeyPressed;
                hook.KeyReleased += OnKeyReleased;
                hook.HookDisabled += OnHookDisabled;
                _keyCode = keyCode;
                _hook = hook;
                _hookTask = hook.RunAsync(GlobalHookType.Keyboard);
                IsRunning = true;
                LastError = null;
                return true;
            }
            catch (Exception exception)
            {
                ClientLog.Warning(
                    exception,
                    "Global push-to-talk hook could not be started on {OS} ({SessionType}).",
                    Environment.OSVersion.VersionString,
                    Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") ?? "unknown");
                LastError = AppLocalization.Translate(
                    "Globales Push-to-Talk ist auf diesem System nicht verfügbar.");
                StopCore();
                return false;
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            StopCore();
        }
    }

    private void StopCore()
    {
        if (_pressed)
        {
            _pressed = false;
            PushToTalkChanged?.Invoke(false);
        }

        var hook = _hook;
        _hook = null;
        _keyCode = null;
        IsRunning = false;

        if (hook is not null)
        {
            try
            {
                hook.Stop();
                hook.Dispose();
            }
            catch (Exception)
            {
            }
        }

        _hookTask = null;
    }

    private void OnKeyPressed(object? sender, KeyboardHookEventArgs e)
    {
        if (e.IsEventSimulated || e.Data.KeyCode != _keyCode || _pressed)
        {
            return;
        }

        _pressed = true;
        PushToTalkChanged?.Invoke(true);
    }

    private void OnKeyReleased(object? sender, KeyboardHookEventArgs e)
    {
        if (e.Data.KeyCode != _keyCode || !_pressed)
        {
            return;
        }

        _pressed = false;
        PushToTalkChanged?.Invoke(false);
    }

    private void OnHookDisabled(object? sender, HookEventArgs e)
    {
        IsRunning = false;
        if (_pressed)
        {
            _pressed = false;
            PushToTalkChanged?.Invoke(false);
        }
    }

    private static KeyCode? Map(string keyName) => keyName switch
    {
        "LeftAlt" => KeyCode.VcLeftAlt,
        "RightAlt" => KeyCode.VcRightAlt,
        "LeftCtrl" => KeyCode.VcLeftControl,
        "RightCtrl" => KeyCode.VcRightControl,
        "LeftShift" => KeyCode.VcLeftShift,
        "RightShift" => KeyCode.VcRightShift,
        "CapsLock" => KeyCode.VcCapsLock,
        "Insert" => KeyCode.VcInsert,
        "Delete" => KeyCode.VcDelete,
        "Home" => KeyCode.VcHome,
        "End" => KeyCode.VcEnd,
        "PageUp" => KeyCode.VcPageUp,
        "PageDown" => KeyCode.VcPageDown,
        "F1" => KeyCode.VcF1,
        "F2" => KeyCode.VcF2,
        "F3" => KeyCode.VcF3,
        "F4" => KeyCode.VcF4,
        "F5" => KeyCode.VcF5,
        "F6" => KeyCode.VcF6,
        "F7" => KeyCode.VcF7,
        "F8" => KeyCode.VcF8,
        "F9" => KeyCode.VcF9,
        "F10" => KeyCode.VcF10,
        "F11" => KeyCode.VcF11,
        "F12" => KeyCode.VcF12,
        "F13" => KeyCode.VcF13,
        "F14" => KeyCode.VcF14,
        "F15" => KeyCode.VcF15,
        "F16" => KeyCode.VcF16,
        "F17" => KeyCode.VcF17,
        "F18" => KeyCode.VcF18,
        "F19" => KeyCode.VcF19,
        "F20" => KeyCode.VcF20,
        "F21" => KeyCode.VcF21,
        "F22" => KeyCode.VcF22,
        "F23" => KeyCode.VcF23,
        "F24" => KeyCode.VcF24,
        _ => null
    };

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopCore();
        }
    }
}
