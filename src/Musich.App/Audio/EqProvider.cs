using NAudio.Dsp;
using NAudio.Wave;

namespace Musich.App.Audio;

/// <summary>
/// A preamp and 10 bands (low shelf, eight peaking, high shelf, Q 1.1), laid out like the web equalizer.
/// Does nothing but copy samples while it is off.
/// </summary>
public sealed class EqProvider : ISampleProvider
{
    public static readonly int[] Frequencies = [60, 170, 310, 600, 1000, 3000, 6000, 12000, 14000, 16000];

    private readonly object _gate = new();
    private BiQuadFilter[][] _filters = [];
    private int _rate = 44100;
    private int _channels = 2;
    private volatile bool _dirty = true;
    private bool _enabled;
    private double _preampDb;
    private double[] _bands = new double[Frequencies.Length];
    private float _preamp = 1f;

    public ISampleProvider? Source { get; set; }
    public WaveFormat WaveFormat => Source?.WaveFormat ?? WaveFormat.CreateIeeeFloatWaveFormat(_rate, _channels);

    public void Configure(int sampleRate, int channels)
    {
        lock (_gate)
        {
            _rate = sampleRate;
            _channels = channels;
            _dirty = true;
        }
    }

    public void Set(bool enabled, double preampDb, IReadOnlyList<double> bands)
    {
        lock (_gate)
        {
            _enabled = enabled;
            _preampDb = preampDb;
            _bands = [.. bands.Take(Frequencies.Length)];
            _dirty = true;
        }
    }

    private void Rebuild()
    {
        lock (_gate)
        {
            _preamp = _enabled ? (float)Math.Pow(10, _preampDb / 20) : 1f;
            _filters = Enumerable.Range(0, _channels).Select(_ => Frequencies.Select((frequency, i) =>
            {
                var gain = (float)(_enabled ? _bands[i] : 0);
                var hz = Math.Min(frequency, _rate / 2f - 100);
                return i == 0 ? BiQuadFilter.LowShelf(_rate, hz, 1f, gain)
                    : i == Frequencies.Length - 1 ? BiQuadFilter.HighShelf(_rate, hz, 1f, gain)
                    : BiQuadFilter.PeakingEQ(_rate, hz, 1.1f, gain);
            }).ToArray()).ToArray();
            _dirty = false;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        var read = Source?.Read(buffer, offset, count) ?? 0;
        if (_dirty) Rebuild();
        if (!_enabled) return read;

        var channels = _channels;
        for (var n = 0; n < read; n++)
        {
            var filters = _filters[n % channels];
            var sample = buffer[offset + n] * _preamp;
            foreach (var filter in filters) sample = filter.Transform(sample);
            buffer[offset + n] = Math.Clamp(sample, -1f, 1f);
        }
        return read;
    }
}
