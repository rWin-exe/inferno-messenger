using Android.Content;
using Inferno.Client.Android;
using Inferno.Client.Localization;

namespace Inferno.Client.Services;

public sealed class GlobalPushToTalkService : IDisposable
{
    private bool _requested;
    private bool _subscribed;
    private bool _disposed;

    public bool IsRunning => PttAccessibilityService.IsConnected && _subscribed;
    public string? LastError { get; private set; }

    public event System.Action<bool>? PushToTalkChanged;

    public bool TryStart(string keyName)
    {
        if (_disposed)
        {
            return false;
        }

        _requested = true;
        LastError = null;
        if (PttAccessibilityService.IsConnected)
        {
            Subscribe();
            return true;
        }

        PttAccessibilityService.Connected -= OnServiceConnected;
        PttAccessibilityService.Connected += OnServiceConnected;
        OpenAccessibilitySettings();
        LastError = AppLocalization.Translate(
            "Aktiviere „Inferno PTT“ in den Android-Bedienungshilfen. Die Lautstärke-leiser-Taste spricht dann global.");
        return false;
    }

    public void Stop()
    {
        _requested = false;
        Unsubscribe();
        PttAccessibilityService.Connected -= OnServiceConnected;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }

    private void OnServiceConnected()
    {
        if (_requested && !_disposed)
        {
            Subscribe();
        }
    }

    private void Subscribe()
    {
        if (_subscribed)
        {
            return;
        }

        PttAccessibilityService.PushToTalkChanged += OnPushToTalkChanged;
        PttAccessibilityService.IsArmed = true;
        _subscribed = true;
    }

    private void Unsubscribe()
    {
        if (!_subscribed)
        {
            return;
        }

        PttAccessibilityService.PushToTalkChanged -= OnPushToTalkChanged;
        PttAccessibilityService.IsArmed = false;
        _subscribed = false;
    }

    private void OnPushToTalkChanged(bool held) =>
        PushToTalkChanged?.Invoke(held);

    private static void OpenAccessibilitySettings()
    {
        try
        {
            var context = global::Android.App.Application.Context;
            var intent = new Intent(global::Android.Provider.Settings.ActionAccessibilitySettings);
            intent.AddFlags(ActivityFlags.NewTask);
            context.StartActivity(intent);
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not open Android accessibility settings.");
        }
    }
}
