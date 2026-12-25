using SoundFlow.Abstracts;
using SoundFlow.Abstracts.Devices;
using SoundFlow.Enums;
using SoundFlow.Structs;
using Inferno.Shared.Voice;

namespace Inferno.Tests;

/// <summary>
/// An audio backend in memory, in place of the sound card
/// (<c>AudioDeviceService</c>'s engine seam). It lists one microphone and
/// one output, and once pumping calls every running device back every 20 ms
/// as a sound card does, without samples: the voice service's watchdog sees
/// working devices, and what the microphone hears comes only from
/// <see cref="Speak"/>.
/// </summary>
internal sealed class FakeAudioEngine : AudioEngine
{
    public const string MicrophoneName = "Test-Mikrofon";
    public const string SpeakerName = "Test-Lautsprecher";

    private readonly Lock _gate = new();
    private readonly List<FakeCaptureDevice> _captures = [];
    private readonly List<FakePlaybackDevice> _playbacks = [];
    private readonly Timer _pump;

    public FakeAudioEngine() => _pump = new Timer(_ => Pump(), null, TimeSpan.Zero, TimeSpan.FromMilliseconds(20));

    /// <summary>The system lists a microphone and an output; false: neither.</summary>
    public volatile bool HasDevices = true;

    /// <summary>The audio backend cannot start at all.</summary>
    public volatile bool FailRefresh;

    /// <summary>Opening a microphone fails, as while none is plugged in.</summary>
    public volatile bool FailCapture;

    public IReadOnlyList<FakeCaptureDevice> Captures
    {
        get
        {
            lock (_gate)
            {
                return [.. _captures];
            }
        }
    }

    public IReadOnlyList<FakePlaybackDevice> Playbacks
    {
        get
        {
            lock (_gate)
            {
                return [.. _playbacks];
            }
        }
    }

    /// <summary>The microphone in use: the newest one that runs.</summary>
    public FakeCaptureDevice Microphone => Captures.Last(device => device.IsRunning);

    /// <summary>A loud tone, one frame of the voice format.</summary>
    public static float[] Loud { get; } = Enumerable.Range(0, VoiceProtocol.FrameSamples)
        .Select(index => 0.5f * MathF.Sin(2 * MathF.PI * 300 * index / VoiceProtocol.SampleRate))
        .ToArray();

    public static float[] Quiet { get; } = new float[VoiceProtocol.FrameSamples];

    /// <summary>The microphone hears <paramref name="frame"/> <paramref name="times"/> times, at once.</summary>
    public void Speak(float[] frame, int times = 1)
    {
        var microphone = Microphone;
        for (var index = 0; index < times; index++)
        {
            microphone.Deliver(frame);
        }
    }

    public override void UpdateAudioDevicesInfo()
    {
        if (FailRefresh)
        {
            throw new InvalidOperationException("No audio backend on this machine.");
        }

        CaptureDevices = HasDevices ? [Device(MicrophoneName)] : [];
        PlaybackDevices = HasDevices ? [Device(SpeakerName)] : [];
    }

    public override AudioCaptureDevice InitializeCaptureDevice(DeviceInfo? deviceInfo, AudioFormat format, DeviceConfig? config = null)
    {
        if (FailCapture)
        {
            throw new InvalidOperationException("The microphone is gone.");
        }

        var device = new FakeCaptureDevice(this, format, deviceInfo ?? Device(MicrophoneName));
        lock (_gate)
        {
            _captures.Add(device);
        }

        return device;
    }

    public override AudioPlaybackDevice InitializePlaybackDevice(DeviceInfo? deviceInfo, AudioFormat format, DeviceConfig? config = null)
    {
        var device = new FakePlaybackDevice(this, format, deviceInfo ?? Device(SpeakerName));
        lock (_gate)
        {
            _playbacks.Add(device);
        }

        return device;
    }

    public override FullDuplexDevice InitializeFullDuplexDevice(DeviceInfo? playbackDeviceInfo, DeviceInfo? captureDeviceInfo, AudioFormat format, DeviceConfig? config = null) =>
        throw new NotSupportedException();

    public override AudioCaptureDevice InitializeLoopbackDevice(AudioFormat format, DeviceConfig? config = null) =>
        throw new NotSupportedException();

    public override AudioPlaybackDevice SwitchDevice(AudioPlaybackDevice oldDevice, DeviceInfo newDeviceInfo, DeviceConfig? config = null) =>
        throw new NotSupportedException();

    public override AudioCaptureDevice SwitchDevice(AudioCaptureDevice oldDevice, DeviceInfo newDeviceInfo, DeviceConfig? config = null) =>
        throw new NotSupportedException();

    public override FullDuplexDevice SwitchDevice(FullDuplexDevice oldDevice, DeviceInfo? newPlaybackInfo, DeviceInfo? newCaptureInfo, DeviceConfig? config = null) =>
        throw new NotSupportedException();

    protected override void CleanupBackend() => _pump.Dispose();

    private void Pump()
    {
        foreach (var capture in Captures)
        {
            if (capture.IsRunning && !capture.Unplugged)
            {
                capture.Deliver([]);
            }
        }

        foreach (var playback in Playbacks)
        {
            if (playback.IsRunning)
            {
                playback.Render();
            }
        }
    }

    private static DeviceInfo Device(string name) => new()
    {
        Name = name,
        Id = name.Length,
        IsDefault = true,
        SupportedDataFormats = []
    };
}

internal sealed class FakeDeviceConfig : DeviceConfig;

internal sealed class FakeCaptureDevice : AudioCaptureDevice
{
    public FakeCaptureDevice(AudioEngine engine, AudioFormat format, DeviceInfo info)
        : base(engine, format, new FakeDeviceConfig())
    {
        Info = info;
        Capability = Capability.Record;
    }

    /// <summary>Pulled out: the device stops calling back, as a lost device does.</summary>
    public volatile bool Unplugged;

    public void Deliver(float[] samples) => InvokeOnAudioProcessed(samples);

    public override void Start() => IsRunning = true;

    public override void Stop() => IsRunning = false;

    public override void Dispose()
    {
        IsRunning = false;
        IsDisposed = true;
    }
}

internal sealed class FakePlaybackDevice : AudioPlaybackDevice
{
    public FakePlaybackDevice(AudioEngine engine, AudioFormat format, DeviceInfo info)
        : base(engine, format, new FakeDeviceConfig())
    {
        Info = info;
        Capability = Capability.Playback;
    }

    /// <summary>One callback of the sound card, without samples.</summary>
    public void Render() => InvokeOnAudioProcessed([]);

    public override void Start() => IsRunning = true;

    public override void Stop() => IsRunning = false;

    public override void Dispose()
    {
        IsRunning = false;
        IsDisposed = true;
    }
}
