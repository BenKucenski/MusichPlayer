namespace Musich.App.Audio;

/// <summary>
/// The separated stems of the song that is playing, decoded to the song's own format. They are always
/// followed along with the song so the visualizer can listen to each one; when <see cref="Audible"/> they
/// are what is heard, mixed at their own levels.
/// </summary>
public sealed class StemMixer
{
    private sealed class Lane(string name, short[] data)
    {
        public readonly string Name = name;
        public readonly short[] Data = data;
        public readonly TapBuffer Tap = new();
        public volatile float Gain = 1f;
    }

    private volatile Lane[] _lanes = [];
    private float[] _scratch = new float[8192];
    private long _frame;
    private int _channels = 2;

    public bool Loaded => _lanes.Length > 0;
    public bool Audible { get; set; }
    /// <summary>The song's length in frames: stems that run longer are cut there, so the song ends when it should.</summary>
    public long Limit { get; set; } = long.MaxValue;
    public string? Hash { get; private set; }
    public int Channels => _channels;
    public int SampleRate { get; private set; } = 44100;

    public long Frame
    {
        get => Interlocked.Read(ref _frame);
        set => Interlocked.Exchange(ref _frame, Math.Max(0, value));
    }

    public IReadOnlyList<string> Names => _lanes.Select(l => l.Name).ToArray();
    public TapBuffer? TapOf(string name) => _lanes.FirstOrDefault(l => l.Name == name)?.Tap;
    public IReadOnlyDictionary<string, TapBuffer> Taps => _lanes.ToDictionary(l => l.Name, l => l.Tap);

    /// <summary>Whole frames in the longest stem.</summary>
    public long Length => _lanes.Length == 0 ? 0 : _lanes.Max(l => l.Data.Length) / _channels;

    public void Set(string hash, Dictionary<string, short[]> data, int sampleRate, int channels, IReadOnlyDictionary<string, double> levels)
    {
        _channels = Math.Max(1, channels);
        SampleRate = sampleRate;
        var lanes = data.OrderBy(d => d.Key, StringComparer.Ordinal).Select(d =>
        {
            var lane = new Lane(d.Key, d.Value) { Gain = (float)levels.GetValueOrDefault(d.Key, 1) };
            lane.Tap.Configure(_channels);
            return lane;
        }).ToArray();
        Hash = hash;
        _lanes = lanes;
    }

    public void Clear()
    {
        _lanes = [];
        Hash = null;
        Audible = false;
    }

    public void SetGain(string name, double gain)
    {
        foreach (var lane in _lanes.Where(l => l.Name == name)) lane.Gain = (float)Math.Clamp(gain, 0, 1.5);
    }

    /// <summary>
    /// Plays the next <paramref name="count"/> samples of every stem. With a <paramref name="mix"/> buffer they are
    /// summed into it (the stems are what is heard); without, they only feed the visualizer's taps.
    /// Returns how many samples were available.
    /// </summary>
    public int Render(float[]? mix, int offset, int count)
    {
        var lanes = _lanes;
        var channels = _channels;
        var start = Frame * channels;
        var longest = lanes.Length == 0 ? 0 : (int)Math.Min(lanes.Max(l => l.Data.Length), Limit * channels);
        var available = (int)Math.Clamp(longest - start, 0, count);
        available -= available % channels;
        if (mix is not null) Array.Clear(mix, offset, available);
        if (_scratch.Length < available) _scratch = new float[available];
        var heard = mix is not null;

        foreach (var lane in lanes)
        {
            var from = (int)Math.Min(start, lane.Data.Length);
            var have = Math.Min(available, lane.Data.Length - from);
            var gain = heard ? lane.Gain : 1f;
            for (var i = 0; i < have; i++) _scratch[i] = lane.Data[from + i] / 32768f * gain;
            Array.Clear(_scratch, have, available - have);
            lane.Tap.Push(_scratch, 0, available);
            if (!heard) continue;
            for (var i = 0; i < available; i++) mix![offset + i] += _scratch[i];
        }
        Frame += available / channels;
        return available;
    }
}
