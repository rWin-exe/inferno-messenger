using AVFoundation;
using Inferno.Client.Services;

namespace Inferno.Client.iOS;

/// <summary>
/// Configures the shared AVAudioSession before voice starts. The audio
/// background mode in Info.plist keeps an active voice session alive when the
/// app is suspended by iOS.
/// </summary>
internal static class iOSAudioSession
{
    private static bool _configured;
    private static bool _permissionRequested;

    public static void Configure()
    {
        if (_configured)
        {
            return;
        }

        _configured = true;
        var session = AVAudioSession.SharedInstance();
        var categoryError = session.SetCategory(
            AVAudioSessionCategory.PlayAndRecord,
            AVAudioSessionMode.VoiceChat,
            AVAudioSessionCategoryOptions.AllowBluetooth |
            AVAudioSessionCategoryOptions.DefaultToSpeaker);
        if (categoryError is not null)
        {
            ClientLog.Warning("Could not configure the iOS audio session: {Error}", categoryError.LocalizedDescription);
        }

        var activationError = session.SetActive(true);
        if (activationError is not null)
        {
            ClientLog.Warning("Could not activate the iOS audio session: {Error}", activationError.LocalizedDescription);
        }

        if (_permissionRequested)
        {
            return;
        }

        _permissionRequested = true;
        session.RequestRecordPermission(granted =>
        {
            if (!granted)
            {
                ClientLog.Warning("The user denied microphone access on iOS.");
            }
        });
    }
}
