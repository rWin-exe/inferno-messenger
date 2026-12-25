namespace Inferno.Client.Services;

[Flags]
public enum AudioDeviceKind
{
    None = 0,
    Capture = 1,
    Playback = 2
}

/// <summary>
/// Notices an audio device that stopped working during a call. The audio
/// backend does not report a lost device (a headset pulled out, a USB
/// interface switched off): its callbacks simply stop, and the call stayed
/// "connected" but silent until the user rejoined. Both devices call back
/// every few milliseconds while they run, so a gap of
/// <see cref="StallMilliseconds"/> means the device is gone and should be
/// opened again. Attempts back off while a device stays unavailable.
/// </summary>
/// <remarks>
/// Times are monotonic milliseconds (Environment.TickCount64). The alive
/// marks are written from the audio threads, everything else from the
/// watchdog loop.
/// </remarks>
public sealed class AudioWatchdog
{
    /// <summary>No callback for this long: the device is gone.</summary>
    public const long StallMilliseconds = 3_000;

    /// <summary>Wait before the second attempt; doubles up to <see cref="MaxRetryMilliseconds"/>.</summary>
    public const long FirstRetryMilliseconds = 1_000;

    public const long MaxRetryMilliseconds = 15_000;

    private readonly DeviceState _capture = new();
    private readonly DeviceState _playback = new();

    /// <summary>Both devices were just opened.</summary>
    public void Reset(long now)
    {
        _capture.Reset(now);
        _playback.Reset(now);
    }

    public void CaptureAlive(long now) => Volatile.Write(ref _capture.LastAlive, now);

    public void PlaybackAlive(long now) => Volatile.Write(ref _playback.LastAlive, now);

    /// <summary>The devices to open again now.</summary>
    public AudioDeviceKind Due(long now)
    {
        var due = AudioDeviceKind.None;
        if (_capture.IsDue(now))
        {
            due |= AudioDeviceKind.Capture;
        }

        if (_playback.IsDue(now))
        {
            due |= AudioDeviceKind.Playback;
        }

        return due;
    }

    /// <summary>
    /// The device was opened again (or could not be). It gets the stall
    /// period to call back before it counts as lost once more, and the next
    /// attempt waits longer each time until a callback arrives.
    /// </summary>
    public void Attempted(AudioDeviceKind device, long now)
    {
        if (device.HasFlag(AudioDeviceKind.Capture))
        {
            _capture.Attempted(now);
        }

        if (device.HasFlag(AudioDeviceKind.Playback))
        {
            _playback.Attempted(now);
        }
    }

    /// <summary>Failed attempts in a row, for tests and logs.</summary>
    public int Failures(AudioDeviceKind device) =>
        device == AudioDeviceKind.Capture ? _capture.Failures : _playback.Failures;

    private sealed class DeviceState
    {
        public long LastAlive;
        public long LastAttempt = long.MinValue;
        public long NextAttempt;
        public int Failures;

        public void Reset(long now)
        {
            Volatile.Write(ref LastAlive, now);
            LastAttempt = long.MinValue;
            NextAttempt = 0;
            Failures = 0;
        }

        public bool IsDue(long now)
        {
            var lastAlive = Volatile.Read(ref LastAlive);
            if (LastAttempt != long.MinValue && lastAlive > LastAttempt)
            {
                // The device called back after the last attempt: it works,
                // and a later loss is handled without the earlier back-off.
                Failures = 0;
                LastAttempt = long.MinValue;
                NextAttempt = 0;
            }

            return now - lastAlive > StallMilliseconds && now >= NextAttempt;
        }

        public void Attempted(long now)
        {
            Failures++;
            LastAttempt = now;
            Volatile.Write(ref LastAlive, now);
            var delay = FirstRetryMilliseconds << Math.Min(Failures - 1, 4);
            NextAttempt = now + StallMilliseconds + Math.Min(delay, MaxRetryMilliseconds);
        }
    }
}

/// <param name="Device">The device that stopped.</param>
/// <param name="Available">Opened again; false: not available for now.</param>
/// <param name="DeviceName">Name of the device now in use; null for the system default.</param>
public sealed record AudioDeviceNotice(AudioDeviceKind Device, bool Available, string? DeviceName);
