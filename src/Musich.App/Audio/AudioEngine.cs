using System.IO;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NLayer.NAudioSupport;

namespace Musich.App.Audio;

/// <summary>Plays one decoded MP3 at a time through the equalizer and the analysis tap, optionally as its separate stems.</summary>
public sealed class AudioEngine : IDisposable
{
    private WaveOutEvent? _output;
    private Mp3FileReaderBase? _reader;
    private bool _stoppedByUs;
    private float _volume = 0.8f;

    public AudioEngine()
    {
        Eq = new EqProvider();
        Tap = new TapBuffer();
    }

    public EqProvider Eq { get; }
    public TapBuffer Tap { get; }
    public StemMixer Stems { get; } = new();
    public int SampleRate { get; private set; } = 44100;
    public int Channels { get; private set; } = 2;

    /// <summary>The song played all the way to its end.</summary>
    public event Action? Ended;

    public bool IsLoaded => _reader is not null;
    public bool IsPlaying => _output?.PlaybackState == PlaybackState.Playing;
    public TimeSpan Duration => _reader?.TotalTime ?? TimeSpan.Zero;

    private bool Mixing => Stems.Audible && Stems.Loaded;

    public TimeSpan Position
    {
        get => Mixing ? TimeSpan.FromSeconds(Stems.Frame / (double)SampleRate) : _reader?.CurrentTime ?? TimeSpan.Zero;
        set
        {
            if (_reader is null) return;
            var to = value < TimeSpan.Zero ? TimeSpan.Zero : value > _reader.TotalTime ? _reader.TotalTime : value;
            _reader.CurrentTime = to;
            Stems.Frame = (long)(to.TotalSeconds * SampleRate);
            Tap.Clear();
            foreach (var tap in Stems.Taps.Values) tap.Clear();
        }
    }

    public float Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0f, 1f);
            if (_gain is not null) _gain.Volume = _volume;
        }
    }

    private VolumeSampleProvider? _gain;

    public void Load(byte[] mp3, TimeSpan start)
    {
        Unload();
        var reader = new Mp3FileReaderBase(new MemoryStream(mp3, writable: false), wf => new Mp3FrameDecompressor(wf));
        SampleRate = reader.WaveFormat.SampleRate;
        Channels = reader.WaveFormat.Channels;
        Eq.Configure(SampleRate, Channels);
        Tap.Configure(Channels);
        Eq.Source = new Router(this, reader.ToSampleProvider());
        Tap.Source = Eq;
        _gain = new VolumeSampleProvider(Tap) { Volume = _volume };

        var output = new WaveOutEvent { DesiredLatency = 120, NumberOfBuffers = 3 };
        output.Init(_gain);
        output.PlaybackStopped += OnStopped;
        _reader = reader;
        _output = output;
        _stoppedByUs = false;
        if (start > TimeSpan.Zero) Position = start;
    }

    // ---- stems ---------------------------------------------------------------------------------

    /// <summary>Starts following the song with its separated stems. <paramref name="audible"/> plays them instead of the mix.</summary>
    public void AttachStems(string hash, Dictionary<string, short[]> stems, IReadOnlyDictionary<string, double> levels, bool audible)
    {
        if (_reader is null) return;
        Stems.Audible = false;
        Stems.Set(hash, stems, SampleRate, Channels, levels);
        Stems.Limit = (long)(_reader.TotalTime.TotalSeconds * SampleRate);
        Stems.Frame = (long)(_reader.CurrentTime.TotalSeconds * SampleRate);
        Stems.Audible = audible;
    }

    public void DetachStems()
    {
        SetStemsAudible(false);
        Stems.Clear();
    }

    /// <summary>Switches between hearing the song and hearing its stems, from the same place.</summary>
    public void SetStemsAudible(bool on)
    {
        if (on == Stems.Audible) return;
        if (on)
        {
            if (Stems.Loaded) Stems.Audible = true;
            return;
        }
        var at = TimeSpan.FromSeconds(Stems.Frame / (double)SampleRate);
        Stems.Audible = false;
        if (_reader is not null && Stems.Loaded) _reader.CurrentTime = at > _reader.TotalTime ? _reader.TotalTime : at;
    }

    /// <summary>Reads from the song, or from its stems when those are what is heard; the stems follow along either way.</summary>
    private sealed class Router(AudioEngine engine, ISampleProvider song) : ISampleProvider
    {
        public WaveFormat WaveFormat => song.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            var stems = engine.Stems;
            if (stems.Audible && stems.Loaded) return stems.Render(buffer, offset, count);
            var read = song.Read(buffer, offset, count);
            if (stems.Loaded && read > 0) stems.Render(null, 0, read);
            return read;
        }
    }

    public void Play() => _output?.Play();
    public void Pause() => _output?.Pause();

    public void Stop() => Unload();

    private void OnStopped(object? sender, StoppedEventArgs e)
    {
        if (_stoppedByUs || sender != _output) return;
        if (e.Exception is null) Ended?.Invoke();
    }

    private void Unload()
    {
        _stoppedByUs = true;
        var output = _output;
        var reader = _reader;
        _output = null;
        _reader = null;
        _gain = null;
        Stems.Clear();
        if (output is not null)
        {
            output.PlaybackStopped -= OnStopped;
            output.Dispose();
        }
        reader?.Dispose();
        Tap.Clear();
    }

    public void Dispose() => Unload();
}
