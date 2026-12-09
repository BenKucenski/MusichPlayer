using Musich.App.Audio;
using NAudio.Dsp;

namespace Musich.App.Visuals;

/// <summary>
/// What the browser's AnalyserNode gives the web visualizer: 1024 frequency bytes and 2048 waveform bytes,
/// with the same decibel range and smoothing, so the ported drawings behave the same.
/// </summary>
public sealed class Spectrum
{
    public const int FftSize = 2048;
    private const double MinDb = -100;
    private const double MaxDb = -30;
    private const double Smoothing = 0.8;

    private readonly float[] _samples = new float[FftSize];
    private readonly Complex[] _fft = new Complex[FftSize];
    private readonly double[] _smoothed = new double[FftSize / 2];
    private readonly float[] _window = Enumerable.Range(0, FftSize)
        .Select(i => (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / FftSize))).ToArray();

    public byte[] Frequencies { get; } = new byte[FftSize / 2];
    public byte[] Wave { get; } = new byte[FftSize];
    public int SampleRate { get; private set; } = 44100;
    public double HzPerBin => SampleRate / (double)FftSize;

    public void Update(AudioEngine engine) => Update(engine.Tap, engine.SampleRate);

    public void Update(TapBuffer tap, int sampleRate)
    {
        SampleRate = sampleRate;
        tap.Latest(_samples);
        for (var i = 0; i < FftSize; i++)
        {
            Wave[i] = (byte)Math.Clamp(Math.Round(128 + _samples[i] * 128), 0, 255);
            _fft[i].X = _samples[i] * _window[i];
            _fft[i].Y = 0;
        }
        FastFourierTransform.FFT(true, (int)Math.Log2(FftSize), _fft);
        for (var i = 0; i < Frequencies.Length; i++)
        {
            var magnitude = Math.Sqrt(_fft[i].X * _fft[i].X + _fft[i].Y * _fft[i].Y);
            _smoothed[i] = Smoothing * _smoothed[i] + (1 - Smoothing) * magnitude;
            var db = 20 * Math.Log10(Math.Max(_smoothed[i], 1e-12));
            Frequencies[i] = (byte)Math.Clamp(Math.Floor(255 * (db - MinDb) / (MaxDb - MinDb)), 0, 255);
        }
    }

    /// <summary>0 to 1 loudness of the wave, to pick out an instrument's hits.</summary>
    public double Loudness()
    {
        double sum = 0;
        foreach (var sample in Wave) sum += (sample - 128.0) * (sample - 128.0);
        return Math.Min(1, Math.Sqrt(sum / Wave.Length) / 40);
    }

    /// <summary>0 to 1 for part of the spectrum.</summary>
    public double Band(double from, double to)
    {
        var first = (int)Math.Floor(from / HzPerBin);
        var last = Math.Min(Frequencies.Length, Math.Max(first + 1, (int)Math.Ceiling(to / HzPerBin)));
        if (first >= last) return 0;
        double sum = 0;
        for (var i = first; i < last; i++) sum += Frequencies[i];
        return sum / (last - first) / 255;
    }

    /// <summary>Logarithmic bars, so the low end doesn't crowd into the first few.</summary>
    public double[] Levels(int count)
    {
        var result = new double[count];
        for (var i = 0; i < count; i++)
        {
            var from = (int)Math.Floor(40 * Math.Pow(400, i / (double)count) / HzPerBin);
            var to = Math.Max(from + 1, (int)Math.Floor(40 * Math.Pow(400, (i + 1) / (double)count) / HzPerBin));
            byte top = 0;
            for (var bin = from; bin < to && bin < Frequencies.Length; bin++) top = Math.Max(top, Frequencies[bin]);
            result[i] = top / 255.0;
        }
        return result;
    }
}
