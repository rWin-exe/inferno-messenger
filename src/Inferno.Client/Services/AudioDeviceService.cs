using SoundFlow.Abstracts;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Structs;
using Inferno.Client.Localization;

namespace Inferno.Client.Services;

public sealed record AudioDeviceOption(string Name, bool IsDefault, IntPtr Id)
{
    public override string ToString() => IsDefault
        ? AppLocalization.Format("{0} (Standard)", Name)
        : Name;
}

public sealed class AudioDeviceService : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Func<AudioEngine> _createEngine;
    private AudioEngine? _engine;
    private string? _initializationError;

    public AudioDeviceService()
        : this(() => new MiniAudioEngine())
    {
    }

    /// <param name="createEngine">
    /// Creates the audio backend on first use. A seam for the tests, which
    /// run a call against devices in memory instead of the sound card.
    /// </param>
    internal AudioDeviceService(Func<AudioEngine> createEngine) => _createEngine = createEngine;

    public bool IsAvailable { get; private set; }
    public string? InitializationError => _initializationError;
    public IReadOnlyList<AudioDeviceOption> InputDevices { get; private set; } = [];
    public IReadOnlyList<AudioDeviceOption> OutputDevices { get; private set; } = [];

    public AudioEngine Engine
    {
        get
        {
            lock (_gate)
            {
                return _engine ?? throw new InvalidOperationException(
                    _initializationError ?? "The audio engine is not available.");
            }
        }
    }

    public bool TryRefreshDevices(out string? error)
    {
        error = null;

        lock (_gate)
        {
            try
            {
                _engine ??= _createEngine();
                _engine.UpdateAudioDevicesInfo();

                InputDevices = _engine.CaptureDevices
                    .Select(device => new AudioDeviceOption(device.Name, device.IsDefault, device.Id))
                    .OrderByDescending(device => device.IsDefault)
                    .ThenBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToArray();

                OutputDevices = _engine.PlaybackDevices
                    .Select(device => new AudioDeviceOption(device.Name, device.IsDefault, device.Id))
                    .OrderByDescending(device => device.IsDefault)
                    .ThenBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToArray();

                IsAvailable = InputDevices.Count > 0 && OutputDevices.Count > 0;
                _initializationError = null;
                return true;
            }
            catch (Exception exception)
            {
                IsAvailable = false;
                _initializationError = exception.Message;
                error = AppLocalization.Translate("Audio konnte nicht initialisiert werden. Prüfe, ob ein Aufnahme- und Wiedergabegerät verfügbar ist.");
                return false;
            }
        }
    }

    public DeviceInfo? ResolveInput(string? preferredName)
    {
        EnsureDevices();
        return Resolve(InputDevices, preferredName);
    }

    public DeviceInfo? ResolveOutput(string? preferredName)
    {
        EnsureDevices();
        return Resolve(OutputDevices, preferredName);
    }

    private void EnsureDevices()
    {
        if (InputDevices.Count > 0 && OutputDevices.Count > 0)
        {
            return;
        }

        if (!TryRefreshDevices(out var error))
        {
            throw new InvalidOperationException(error);
        }
    }

    /// <summary>
    /// The chosen device, or null for the system default: when nothing was
    /// chosen or the chosen device is gone (a headset that is not plugged
    /// in). Opened as "no device", the backend uses whatever is the default
    /// at the time and, where it can (WASAPI, Core Audio, PulseAudio and
    /// PipeWire), follows a change of the default during a call instead of
    /// staying on the device that was the default when it was opened.
    /// </summary>
    internal static DeviceInfo? Resolve(IReadOnlyList<AudioDeviceOption> options, string? preferredName)
    {
        if (options.Count == 0 || string.IsNullOrWhiteSpace(preferredName))
        {
            return null;
        }

        var chosen = options.FirstOrDefault(option =>
            option.Name.Equals(preferredName, StringComparison.CurrentCultureIgnoreCase));
        if (chosen is null)
        {
            return null;
        }

        return new DeviceInfo
        {
            Name = chosen.Name,
            Id = chosen.Id,
            IsDefault = chosen.IsDefault,
            SupportedDataFormats = []
        };
    }

    public void Dispose()
    {
        lock (_gate)
        {
            try
            {
                _engine?.Dispose();
            }
            catch (Exception exception)
            {
                // Without a working audio backend (no sound card, a server
                // without ALSA) the engine's cleanup throws; closing the app
                // must not end in a crash because of it.
                ClientLog.Warning(exception, "The audio engine could not be shut down cleanly.");
            }

            _engine = null;
            IsAvailable = false;
        }
    }
}
