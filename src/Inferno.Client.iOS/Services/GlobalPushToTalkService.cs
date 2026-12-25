using Inferno.Client.Localization;

namespace Inferno.Client.Services;

/// <summary>
/// Global keyboard hooks are not available to sandboxed iOS applications.
/// Voice activation/Push-to-Talk inside the app remains available.
/// </summary>
public sealed class GlobalPushToTalkService : IDisposable
{
    public bool IsRunning => false;
    public string? LastError { get; private set; }
    public event Action<bool>? PushToTalkChanged;

    public bool TryStart(string keyName)
    {
        LastError = AppLocalization.Translate("Globales Push-to-Talk ist unter iOS nicht verfügbar.");
        PushToTalkChanged?.Invoke(false);
        return false;
    }

    public void Stop() => PushToTalkChanged?.Invoke(false);
    public void Dispose() => Stop();
}
