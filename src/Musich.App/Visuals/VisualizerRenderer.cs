using SkiaSharp;

namespace Musich.App.Visuals;

/// <summary>
/// The web app's visualizations, drawn with Skia. Frames build on the last one (trails, tunnel feedback),
/// so this keeps drawing into the same surface.
/// </summary>
public sealed partial class VisualizerRenderer
{
    public static readonly (string Key, string Name)[] Modes =
    [
        ("bars", "Spectrum bars"),
        ("scope", "Oscilloscope"),
        ("tunnel", "Tunnel"),
        ("starburst", "Starburst"),
        ("starfield", "Starfield"),
        ("hippy", "Hippy mode"),
        ("stems", "Stems"),
        ("lava", "Lava lamps"),
    ];

    public static int IndexOf(string? key) => Math.Max(0, Array.FindIndex(Modes, m => m.Key == key));
    public static string NameOf(string key) => Modes[IndexOf(key)].Name;

    private readonly Random _random = new();
    private readonly List<double> _peaks = [];
    private (double X, double Y, double Z)[] _stars = [];
    private readonly List<Bloom> _blooms = [];
    private readonly List<Ring> _rings = [];
    private IReadOnlyDictionary<string, Spectrum> _stems = new Dictionary<string, Spectrum>();
    private double _usual;
    private double _lastHit;
    private double _voice;

    private sealed class Bloom { public double Angle, Distance, Size, Hue, Life; }
    private sealed class Ring { public double Radius, Hue; }

    private static readonly Dictionary<string, SKColor> StemColors = new()
    {
        ["vocals"] = SKColor.Parse("#ff7ac6"), ["drums"] = SKColor.Parse("#ffd166"), ["bass"] = SKColor.Parse("#6ea8ff"),
        ["other"] = SKColor.Parse("#7ee0a1"), ["guitar"] = SKColor.Parse("#ff9f5a"), ["piano"] = SKColor.Parse("#c9bcff"),
    };

    /// <summary>What the Hippy notice says when there are no stems to draw from.</summary>
    public string HippyHint { get; set; } = "";
    private SKCanvas _canvas = null!;
    private SKSurface _surface = null!;
    private Spectrum _spectrum = null!;
    private int _width;
    private int _height;
    private readonly SKPaint _fill = new() { IsAntialias = true, Style = SKPaintStyle.Fill };
    private readonly SKPaint _stroke = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeJoin = SKStrokeJoin.Round };

    public void Reset()
    {
        _peaks.Clear();
        _blooms.Clear();
        _rings.Clear();
    }

    public void Draw(SKSurface surface, Spectrum spectrum, IReadOnlyDictionary<string, Spectrum> stems, int modeIndex, bool picked)
    {
        _stems = stems;
        _surface = surface;
        _canvas = surface.Canvas;
        _spectrum = spectrum;
        _width = surface.Canvas.DeviceClipBounds.Width;
        _height = surface.Canvas.DeviceClipBounds.Height;

        // A playlist left running shows the tunnel instead of a notice while a song has no stems.
        var key = Modes[modeIndex].Key;
        if (key == "hippy" && !picked && stems.Count == 0) key = "tunnel";
        switch (key)
        {
            case "bars": Bars(); break;
            case "scope": Scope(); break;
            case "tunnel": Tunnel(); break;
            case "starburst": Starburst(); break;
            case "starfield": Starfield(); break;
            case "hippy": Hippy(); break;
            case "stems": Stems(); break;
            case "lava": Lava(); break;
        }
    }

    // ---- helpers ---------------------------------------------------------------------------

    private static SKColor Hsl(double hue, double saturation, double lightness, byte alpha = 255) =>
        SKColor.FromHsl((float)(((hue % 360) + 360) % 360), (float)saturation, (float)lightness, alpha);

    private void Fade(double alpha)
    {
        _fill.Shader = null;
        _fill.Color = new SKColor(0, 0, 0, (byte)Math.Clamp(alpha * 255, 0, 255));
        _canvas.DrawRect(0, 0, _width, _height, _fill);
    }

    private Spectrum Of(string stem) => _stems.TryGetValue(stem, out var s) ? s : _spectrum;

    /// <summary>Drums, bass and vocals as heard in their stems, or guessed from frequencies without them.</summary>
    private (double Drums, double Bass, double Vocals) Energy() =>
        (Of("drums").Band(40, 150), Of("bass").Band(40, 300), Of("vocals").Band(300, 3000));

    private void Line(double middle, double height, SKColor color, float width = 3, Spectrum? from = null)
    {
        var wave = (from ?? _spectrum).Wave;
        using var path = new SKPath();
        for (var i = 0; i < wave.Length; i += 4)
        {
            var x = (float)(i / (double)(wave.Length - 4) * _width);
            var y = (float)(middle + (wave[i] - 128) / 128.0 * height);
            if (i > 0) path.LineTo(x, y);
            else path.MoveTo(x, y);
        }
        _stroke.Color = color;
        _stroke.StrokeWidth = width;
        _canvas.DrawPath(path, _stroke);
    }

    /// <summary>Draws the last frame again, turned and stretched about the middle. This is what makes the swirls.</summary>
    private void Feedback(double rotate, double scale, float alpha = 1f)
    {
        using var snapshot = _surface.Snapshot();
        using var paint = new SKPaint { Color = SKColors.White.WithAlpha((byte)(alpha * 255)) };
        _canvas.Save();
        _canvas.Translate(_width / 2f, _height / 2f);
        _canvas.RotateRadians((float)rotate);
        _canvas.Scale((float)scale);
        _canvas.DrawImage(snapshot, -_width / 2f, -_height / 2f, paint);
        _canvas.Restore();
    }

    private void Text(string text, float x, float y, float size, SKColor color, SKTextAlign align = SKTextAlign.Left)
    {
        using var font = new SKFont(SKTypeface.Default, size);
        _fill.Shader = null;
        _fill.Color = color;
        _canvas.DrawText(text, x, y, align, font, _fill);
    }

    // ---- the modes -------------------------------------------------------------------------

    private void Bars()
    {
        var count = _width < 600 ? 24 : 48;
        Fade(1);
        using var gradient = SKShader.CreateLinearGradient(new SKPoint(0, _height), new SKPoint(0, 0),
            [SKColor.Parse("#00c853"), SKColor.Parse("#ffeb3b"), SKColor.Parse("#ff1744")], [0f, 0.6f, 1f], SKShaderTileMode.Clamp);
        var levels = _spectrum.Levels(count);
        var scale = _height / 1000f;
        var step = Math.Max(6f, 10f * Math.Max(1f, _height / 800f));
        var block = step - 2f * Math.Max(1f, _height / 800f);
        for (var i = 0; i < count; i++)
        {
            var x = (float)(i * (double)_width / count);
            var w = (float)((double)_width / count - 3 * Math.Max(1f, _width / 1200f));
            var tall = levels[i] * _height * .9;
            _fill.Shader = gradient;
            _fill.Color = SKColors.White;
            for (double y = 0; y < tall; y += step) _canvas.DrawRect(x, (float)(_height - y - block), w, block, _fill);
            while (_peaks.Count <= i) _peaks.Add(0);
            _peaks[i] = Math.Max(tall, _peaks[i] - _height / 200.0);
            _fill.Shader = null;
            _fill.Color = SKColor.Parse("#eeeeee");
            _canvas.DrawRect(x, (float)(_height - _peaks[i] - block - 2), w, 4f * Math.Max(1f, scale * 1.2f), _fill);
        }
    }

    private void Scope()
    {
        Fade(.35);
        Line(_height / 2.0, _height * .4, SKColor.Parse("#39ff6a"), 3 * Math.Max(1f, _height / 900f));
    }

    private void Tunnel()
    {
        var (drums, bass, vocals) = Energy();
        Feedback(.004 + bass * .03, 1.02 + drums * .06);
        Fade(.08);
        Line(_height / 2.0, _height * (.1 + vocals * .25),
            Hsl(Environment.TickCount64 / 40.0, 100, 65), 3 * Math.Max(1f, _height / 900f), Of("vocals"));
    }

    private void Starburst()
    {
        var (drums, bass, _) = Energy();
        var size = Math.Min(_width, _height);
        Fade(.4);
        _canvas.Save();
        _canvas.Translate(_width / 2f, _height / 2f);
        _canvas.RotateRadians((float)(Environment.TickCount64 / 6000.0));
        var bars = _spectrum.Levels(60);
        var all = bars.Concat(bars.Reverse()).ToArray();
        for (var i = 0; i < all.Length; i++)
        {
            _canvas.Save();
            _canvas.RotateRadians((float)(i / (double)all.Length * Math.PI * 2));
            _fill.Shader = null;
            _fill.Color = Hsl(i * 3 + bass * 120, 90, 60);
            _canvas.DrawRect((float)(size * (.12 + drums * .06)), -2, (float)(all[i] * size * .34), 4, _fill);
            _canvas.Restore();
        }
        _canvas.Restore();
    }

    private void Starfield()
    {
        var (drums, bass, vocals) = Energy();
        if (_stars.Length == 0)
        {
            _stars = Enumerable.Range(0, 400).Select(_ => (_random.NextDouble() - .5, _random.NextDouble() - .5, _random.NextDouble())).ToArray();
        }
        Fade(.45);
        for (var i = 0; i < _stars.Length; i++)
        {
            var (x, y, z) = _stars[i];
            z -= .002 + drums * .03;
            if (z <= .02) (x, y, z) = (_random.NextDouble() - .5, _random.NextDouble() - .5, 1);
            _stars[i] = (x, y, z);
            var size = (float)((1 - z) * (3 + bass * 6) * Math.Max(1f, _height / 800f));
            _fill.Shader = null;
            _fill.Color = Hsl(220 + vocals * 160, 90, Math.Min(100, 65 + vocals * 30));
            _canvas.DrawRect((float)(_width / 2.0 + x / z * _width / 2), (float)(_height / 2.0 + y / z * _height / 2), size, size, _fill);
        }
    }

    private void Flower(float x, float y, float size, double turn, double hue, int petals = 8)
    {
        _canvas.Save();
        _canvas.Translate(x, y);
        _canvas.RotateRadians((float)turn);
        _fill.Shader = null;
        _fill.Color = Hsl(hue, 100, 62);
        for (var i = 0; i < petals; i++)
        {
            _canvas.RotateRadians((float)(Math.PI * 2 / petals));
            _canvas.DrawOval(size * .58f, 0, size * .46f, size * .25f, _fill);
        }
        _fill.Color = Hsl(hue + 180, 100, 60);
        _canvas.DrawCircle(0, 0, size * .27f, _fill);
        _canvas.Restore();
    }

    /// <summary>
    /// Needs the stems: vocals grow the flowers, bass swirls everything already on screen, drums send out
    /// rainbow rings and the other instruments draw the kaleidoscope.
    /// </summary>
    private void Hippy()
    {
        if (_stems.Count == 0)
        {
            Fade(1);
            var text = Math.Min(_width / 24f, _height / 16f);
            using (var probe = new SKFont(SKTypeface.Default, text))
            {
                // Shrink the notice to fit the width on a narrow window.
                var widest = Math.Max(probe.MeasureText("Hippy mode needs stems."), probe.MeasureText(HippyHint));
                if (widest > _width * .92f) text *= _width * .92f / widest;
            }
            Text("Hippy mode needs stems.", _width / 2f, _height * .45f, text, SKColor.Parse("#eeeeee"), SKTextAlign.Center);
            Text(HippyHint, _width / 2f, _height * .55f, text, SKColor.Parse("#eeeeee"), SKTextAlign.Center);
            return;
        }
        var size = (float)Math.Min(_width, _height);
        var time = Environment.TickCount64 / 1000.0;
        var bass = _stems.TryGetValue("bass", out var b) ? b.Loudness() : 0;
        var drums = _stems.TryGetValue("drums", out var d) ? d.Loudness() : 0;
        _voice += ((_stems.TryGetValue("vocals", out var v) ? v.Loudness() : 0) - _voice) * .2;

        // Bass: the last frame comes back turned and stretched, which smears into swirls.
        Feedback(Math.Sin(time / 7) * (.006 + bass * .035), 1.008 + bass * .035, .93f);
        Fade(.09);

        // Drums: a ring on each hit, no more than a few a second.
        if (drums > .08 && drums > _usual * 1.25 && time - _lastHit > .25)
        {
            _rings.Add(new Ring { Radius = size * .08, Hue = time * 90 % 360 });
            _lastHit = time;
        }
        _usual += (drums - _usual) * .08;
        _rings.RemoveAll(r => r.Radius >= Math.Sqrt((double)_width * _width + (double)_height * _height) / 2);
        _stroke.StrokeWidth = size * .009f;
        foreach (var ring in _rings)
        {
            ring.Radius += size * .012;
            for (var i = 0; i < 5; i++)
            {
                _stroke.Color = Hsl(ring.Hue + i * 55, 100, 55, 178);
                _canvas.DrawCircle(_width / 2f, _height / 2f, (float)(ring.Radius + i * size * .012), _stroke);
            }
        }

        // Everything else: each instrument's wave, mirrored round the middle.
        var others = _stems.Where(s => s.Key is not ("vocals" or "drums" or "bass")).OrderBy(s => s.Key, StringComparer.Ordinal).ToList();
        for (var n = 0; n < others.Count; n++)
        {
            var wave = others[n].Value.Wave;
            for (var arm = 0; arm < 8; arm++)
            {
                _canvas.Save();
                _canvas.Translate(_width / 2f, _height / 2f);
                _canvas.RotateRadians((float)(arm * Math.PI / 4 + time * (n % 2 == 1 ? -.15 : .15)));
                if (arm % 2 == 1) _canvas.Scale(1, -1);
                using var path = new SKPath();
                var first = true;
                for (var i = 0; i < 512; i += 8)
                {
                    var x = size * (.12f + i / 1100f);
                    var y = (wave[i] - 128) / 128f * size * .25f;
                    if (first) path.MoveTo(x, y);
                    else path.LineTo(x, y);
                    first = false;
                }
                _stroke.Color = Hsl(time * 40 + n * 90 + arm * 12, 100, 65);
                _stroke.StrokeWidth = 2;
                _canvas.DrawPath(path, _stroke);
                _canvas.Restore();
            }
        }

        // Vocals: flower power. A big bloom in the middle, and small ones that float off while singing.
        if (_voice > .12 && _blooms.Count < 40 && _random.NextDouble() < _voice * .3)
        {
            _blooms.Add(new Bloom
            {
                Angle = _random.NextDouble() * Math.PI * 2, Distance = size * .18, Size = size * (.02 + _random.NextDouble() * .05),
                Hue = _random.NextDouble() * 360, Life = 1,
            });
        }
        _blooms.RemoveAll(b => (b.Life -= .006) <= 0);
        foreach (var bloom in _blooms)
        {
            bloom.Distance += size * .003;
            bloom.Angle += .004;
            Flower(_width / 2f + (float)(Math.Cos(bloom.Angle) * bloom.Distance), _height / 2f + (float)(Math.Sin(bloom.Angle) * bloom.Distance),
                (float)(bloom.Size * bloom.Life * (1 + _voice)), time + bloom.Angle, bloom.Hue, 6);
        }
        Flower(_width / 2f, _height / 2f, (float)(size * (.07 + _voice * .22)), time * .3, time * 30 % 360, 10);
        Flower(_width / 2f, _height / 2f, (float)(size * (.04 + _voice * .12)), -time * .5, (time * 30 + 120) % 360);
    }

    private void Stems()
    {
        Fade(.5);
        if (_stems.Count > 0)
        {
            // One wave per stem.
            var lanes = _stems.OrderBy(s => s.Key, StringComparer.Ordinal).ToList();
            var high = _height / (double)lanes.Count;
            for (var i = 0; i < lanes.Count; i++)
            {
                var color = StemColors.GetValueOrDefault(lanes[i].Key, SKColor.Parse("#c9bcff"));
                Line(high * (i + .5), high * .9, color, 3 * Math.Max(1f, _height / 900f), lanes[i].Value);
                Text(lanes[i].Key, 12, (float)(high * i + _height / 30f + 4), _height / 40f, color);
            }
            return;
        }
        // Without stems these are the low, middle and high parts of the mix.
        string[] names = ["low", "middle", "high"];
        double[][] ranges = [[40, 250], [300, 3000], [4000, 14000]];
        SKColor[] colors = [SKColor.Parse("#6ea8ff"), SKColor.Parse("#ff7ac6"), SKColor.Parse("#ffd166")];
        var tall = _height / 3f;
        for (var i = 0; i < 3; i++)
        {
            var level = (float)_spectrum.Band(ranges[i][0], ranges[i][1]);
            _fill.Shader = null;
            _fill.Color = colors[i];
            _canvas.DrawRect(0, tall * (i + .5f) - level * tall * .4f, _width * level, level * tall * .8f, _fill);
            Text(names[i], 12, tall * i + _height / 30f + 4, _height / 40f, colors[i]);
        }
    }
}
