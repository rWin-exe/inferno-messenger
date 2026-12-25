using SoundFlow.Abstracts;
using SoundFlow.Abstracts.Devices;
using SoundFlow.Structs;

namespace Inferno.Client.Mobile.Tests;

/// <summary>
/// An audio engine without devices, for the phone tests: the settings list
/// microphones and speakers, and the native engine behind them could take the
/// whole test process down on a machine without sound. Nothing here plays or
/// records; joining voice is tested elsewhere (Inferno.Tests, FakeAudioEngine).
/// </summary>
internal sealed class SilentAudioEngine : AudioEngine
{
    public override void UpdateAudioDevicesInfo()
    {
        CaptureDevices = [];
        PlaybackDevices = [];
    }

    public override AudioCaptureDevice InitializeCaptureDevice(DeviceInfo? deviceInfo, AudioFormat format, DeviceConfig? config = null) =>
        throw new NotSupportedException("No audio in the phone tests.");

    public override AudioPlaybackDevice InitializePlaybackDevice(DeviceInfo? deviceInfo, AudioFormat format, DeviceConfig? config = null) =>
        throw new NotSupportedException("No audio in the phone tests.");

    public override FullDuplexDevice InitializeFullDuplexDevice(DeviceInfo? playbackDeviceInfo, DeviceInfo? captureDeviceInfo, AudioFormat format, DeviceConfig? config = null) =>
        throw new NotSupportedException("No audio in the phone tests.");

    public override AudioCaptureDevice InitializeLoopbackDevice(AudioFormat format, DeviceConfig? config = null) =>
        throw new NotSupportedException("No audio in the phone tests.");

    public override AudioPlaybackDevice SwitchDevice(AudioPlaybackDevice oldDevice, DeviceInfo newDeviceInfo, DeviceConfig? config = null) =>
        throw new NotSupportedException("No audio in the phone tests.");

    public override AudioCaptureDevice SwitchDevice(AudioCaptureDevice oldDevice, DeviceInfo newDeviceInfo, DeviceConfig? config = null) =>
        throw new NotSupportedException("No audio in the phone tests.");

    public override FullDuplexDevice SwitchDevice(FullDuplexDevice oldDevice, DeviceInfo? newPlaybackInfo, DeviceInfo? newCaptureInfo, DeviceConfig? config = null) =>
        throw new NotSupportedException("No audio in the phone tests.");

    protected override void CleanupBackend()
    {
    }
}
