using Inferno.Client.Localization;
using System.Diagnostics;
using SoundFlow.Abstracts.Devices;
using SoundFlow.Components;
using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Metadata.Models;
using SoundFlow.Structs;

namespace Inferno.Client.Services;

public sealed class AudioSelfTestService(AudioDeviceService audioDevices) : IAsyncDisposable
{
    private static readonly AudioFormat Format = new()
    {
        Format = SampleFormat.F32,
        Channels = 1,
        Layout = ChannelLayout.Mono,
        SampleRate = 48_000
    };

    public async Task<AudioLatencyResult> MeasureAsync(
        string inputDevice,
        string outputDevice,
        CancellationToken cancellationToken = default)
    {
        if (!audioDevices.TryRefreshDevices(out var error))
        {
            throw new InvalidOperationException(error ?? AppLocalization.Translate("Audio ist nicht verfügbar."));
        }

        if (audioDevices.InputDevices.Count == 0 || audioDevices.OutputDevices.Count == 0)
        {
            throw new InvalidOperationException(AppLocalization.Translate("Mikrofon oder Ausgabegerät fehlt."));
        }

        var capture = audioDevices.Engine.InitializeCaptureDevice(
            audioDevices.ResolveInput(inputDevice),
            Format);
        AudioPlaybackDevice? playback = null;
        SoundPlayer? player = null;
        var gate = new Lock();
        var samples = new List<float>(Format.SampleRate * 2);
        long onsetTimestamp = 0;
        var playbackStarted = false;
        capture.OnAudioProcessed += (span, capability) =>
        {
            if (capability != Capability.Record)
            {
                return;
            }

            lock (gate)
            {
                samples.AddRange(span.ToArray());
            }

            if (span.Length == 0)
            {
                return;
            }

            double sum = 0;
            foreach (var sample in span)
            {
                sum += sample * sample;
            }

            var rms = Math.Sqrt(sum / span.Length);
            if (!Volatile.Read(ref playbackStarted))
            {
                return;
            }

            if (Volatile.Read(ref onsetTimestamp) != 0)
            {
                return;
            }

            const double threshold = 0.05;
            if (rms >= threshold)
            {
                Interlocked.CompareExchange(ref onsetTimestamp, Stopwatch.GetTimestamp(), 0);
            }
        };

        try
        {
            capture.Start();
            await Task.Delay(300, cancellationToken);

            playback = audioDevices.Engine.InitializePlaybackDevice(
                audioDevices.ResolveOutput(outputDevice),
                Format);
            playback.Start();
            var provider = new ToneProvider(Format.SampleRate);
            player = new SoundPlayer(audioDevices.Engine, Format, provider)
            {
                Name = "Inferno Audio Self-Test",
                Volume = 1.0f
            };
            playback.MasterMixer.AddComponent(player);

            var playbackStart = Stopwatch.GetTimestamp();
            Volatile.Write(ref playbackStarted, true);
            player.Play();
            await Task.Delay(1000, cancellationToken);

            float[] captured;
            lock (gate)
            {
                captured = samples.ToArray();
            }

            var peak = 0d;
            foreach (var sample in captured)
            {
                peak = Math.Max(peak, Math.Abs(sample));
            }

            var measuredOnset = Volatile.Read(ref onsetTimestamp);
            if (measuredOnset == 0)
            {
                return new AudioLatencyResult(
                    false,
                    null,
                    peak,
                    AppLocalization.Translate("Kein Testton erkannt. Prüfe Lautsprecher, Mikrofon und die Lautstärke."));
            }

            var latencyMs = (measuredOnset - playbackStart) / (double)Stopwatch.Frequency * 1000d;
            if (latencyMs < 0 || latencyMs > 5000)
            {
                return new AudioLatencyResult(
                    false,
                    null,
                    peak,
                    AppLocalization.Translate("Die Messung war nicht plausibel. Prüfe die Geräteauswahl und den Mikrofonpegel."));
            }

            return new AudioLatencyResult(
                true,
                latencyMs,
                peak,
                AppLocalization.Format("Lokale Audio-Latenz: {0:0} ms", latencyMs));
        }
        finally
        {
            try
            {
                player?.Stop();
                playback?.MasterMixer.RemoveComponent(player!);
                player?.Dispose();
            }
            catch (Exception)
            {
            }

            try
            {
                playback?.Stop();
                playback?.Dispose();
            }
            catch (Exception)
            {
            }

            try
            {
                capture.Stop();
                capture.Dispose();
            }
            catch (Exception)
            {
            }
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class ToneProvider(int sampleRate) : ISoundDataProvider
    {
        private readonly float[] _samples = BuildTone(sampleRate);
        private int _position;

        public int Position => Volatile.Read(ref _position);
        public int Length => -1;
        public bool CanSeek => false;
        public SampleFormat SampleFormat => SampleFormat.F32;
        public int SampleRate => sampleRate;
        public bool IsDisposed => false;
        public SoundFormatInfo? FormatInfo => null;

        public event EventHandler<EventArgs>? EndOfStreamReached
        {
            add { }
            remove { }
        }

        public event EventHandler<PositionChangedEventArgs>? PositionChanged;

        public int ReadBytes(Span<float> buffer)
        {
            for (var index = 0; index < buffer.Length; index++)
            {
                buffer[index] = _position < _samples.Length
                    ? _samples[_position]
                    : 0;
                _position++;
            }

            PositionChanged?.Invoke(this, new PositionChangedEventArgs(_position));
            return buffer.Length;
        }

        public void Seek(int offset) => throw new NotSupportedException();

        public void Dispose()
        {
        }

        private static float[] BuildTone(int rate)
        {
            var samples = new float[rate * 4 / 10];
            for (var index = 0; index < samples.Length; index++)
            {
                var time = index / (double)rate;
                var fadeIn = Math.Min(1d, index / (rate * 0.01));
                var fadeOut = Math.Min(1d, (samples.Length - index) / (rate * 0.01));
                samples[index] = (float)(Math.Sin(2 * Math.PI * 1000 * time) * 0.45 * fadeIn * fadeOut);
            }

            return samples;
        }
    }
}
