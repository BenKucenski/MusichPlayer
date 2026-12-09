using NAudio.Wave;

namespace Musich.App.Audio;

/// <summary>Passes audio through unchanged while keeping the most recent mono samples for the visualizer.</summary>
public sealed class TapBuffer : ISampleProvider
{
    private const int Size = 16384;
    private readonly float[] _ring = new float[Size];
    private readonly object _gate = new();
    private long _written;
    private int _channels = 2;

    public ISampleProvider? Source { get; set; }
    public WaveFormat WaveFormat => Source!.WaveFormat;

    public void Configure(int channels)
    {
        lock (_gate) _channels = Math.Max(1, channels);
    }

    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_ring);
            _written = 0;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        var read = Source?.Read(buffer, offset, count) ?? 0;
        Push(buffer, offset, read);
        return read;
    }

    /// <summary>Notes interleaved samples as they go by (kept as mono).</summary>
    public void Push(float[] buffer, int offset, int count)
    {
        lock (_gate)
        {
            var channels = _channels;
            for (var i = 0; i + channels <= count; i += channels)
            {
                var sum = 0f;
                for (var c = 0; c < channels; c++) sum += buffer[offset + i + c];
                _ring[(int)(_written % Size)] = sum / channels;
                _written++;
            }
        }
    }

    /// <summary>Copies the newest <paramref name="destination"/>.Length samples, oldest first.</summary>
    public void Latest(float[] destination)
    {
        lock (_gate)
        {
            var start = _written - destination.Length;
            for (var i = 0; i < destination.Length; i++)
            {
                var at = start + i;
                destination[i] = at < 0 ? 0 : _ring[(int)(at % Size)];
            }
        }
    }
}
