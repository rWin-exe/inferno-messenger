using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Metadata.Models;
using Inferno.Shared.Voice;

namespace Inferno.Client.Services;

public sealed class MicMonitorProvider : ISoundDataProvider
{
    private readonly Lock _gate = new();
    private readonly float[] _ring = new float[VoiceProtocol.SampleRate];
    private int _read;
    private int _count;
    private int _position;
    private bool _disposed;

    public int Position => Volatile.Read(ref _position);
    public int Length => -1;
    public bool CanSeek => false;
    public SampleFormat SampleFormat => SampleFormat.F32;
    public int SampleRate => VoiceProtocol.SampleRate;
    public bool IsDisposed => _disposed;
    public SoundFormatInfo? FormatInfo => null;

    public event EventHandler<EventArgs>? EndOfStreamReached
    {
        add { }
        remove { }
    }

    public event EventHandler<PositionChangedEventArgs>? PositionChanged;

    public void Write(ReadOnlySpan<float> samples)
    {
        if (_disposed || samples.Length == 0)
        {
            return;
        }

        lock (_gate)
        {
            foreach (var sample in samples)
            {
                if (_count == _ring.Length)
                {
                    _read = (_read + 1) % _ring.Length;
                    _count--;
                }

                _ring[(_read + _count) % _ring.Length] = Math.Clamp(sample, -1f, 1f);
                _count++;
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _read = 0;
            _count = 0;
        }
    }

    public int ReadBytes(Span<float> buffer)
    {
        if (_disposed)
        {
            return 0;
        }

        lock (_gate)
        {
            var written = 0;
            while (written < buffer.Length && _count > 0)
            {
                buffer[written++] = _ring[_read];
                _read = (_read + 1) % _ring.Length;
                _count--;
            }

            if (written < buffer.Length)
            {
                buffer[written..].Clear();
            }

            _position += written;
            PositionChanged?.Invoke(this, new PositionChangedEventArgs(_position));
            return buffer.Length;
        }
    }

    public void Seek(int offset) => throw new NotSupportedException();

    public void Dispose()
    {
        _disposed = true;
        Clear();
    }
}
