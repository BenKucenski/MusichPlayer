using SkiaSharp;

namespace Musich.App.Visuals;

/// <summary>
/// Lava lamps: one lamp per stem, vocals in the middle. Wax warms at the bottom, rises, cools and sinks;
/// the louder a stem, the hotter its lamp runs, so busy parts boil and quiet ones drift. Without stems
/// the lamps are the low, middle (voice) and high parts of the mix.
/// </summary>
public sealed partial class VisualizerRenderer
{
    /// <summary>A blob of wax. Spray is the droplets a burst throws out: they fly, slow, and melt away.</summary>
    private sealed class Wax
    {
        public double X, Y, Radius, Rise, Heat, Phase;
        public double Size = 1;
        public bool Spray;
        public double SpeedX, SpeedY, Life;
    }

    private sealed class Lamp
    {
        public readonly List<Wax> Wax = [];
        public double Level;
        public double Glow;
        public double Usual;     // how loud this stem has been over the last second or so
        public double Recent;    // ... and over the last tenth of a second, to catch sudden jumps
        public double LastHit;
        public double Flash;
    }

    /// <summary>
    /// A hard hit shatters the biggest blob: it shrinks to a core and throws droplets out that slow down,
    /// melt back into the lamp and fade, while the core grows back.
    /// </summary>
    private void Burst(Lamp lamp, double strength)
    {
        var blob = lamp.Wax.Where(w => !w.Spray && w.Size > .7).MaxBy(w => w.Radius * w.Size);
        if (blob is null) return;
        var count = Math.Min(11, 5 + (int)(strength * 10));
        for (var i = 0; i < count; i++)
        {
            var angle = Math.PI * 2 * (i + _random.NextDouble() * .6) / count;
            var speed = .35 + strength * 1.1 + _random.NextDouble() * .35;
            lamp.Wax.Add(new Wax
            {
                Spray = true, X = blob.X, Y = blob.Y, Radius = blob.Radius * (.22 + _random.NextDouble() * .22), Life = 1,
                SpeedX = Math.Cos(angle) * speed * 2.4, SpeedY = Math.Sin(angle) * speed,
            });
        }
        var spray = lamp.Wax.Where(w => w.Spray).ToList();
        foreach (var old in spray.Take(Math.Max(0, spray.Count - 30))) lamp.Wax.Remove(old);
        blob.Size = .3;
        lamp.Flash = Math.Min(1.4, Math.Max(lamp.Flash, .6 + strength));
    }

    private readonly Dictionary<string, Lamp> _lamps = [];
    private long _lavaTicks;

    /// <summary>Where each stem stands: vocals in the middle, the rest shared out to either side.</summary>
    private static readonly string[] LampOrder = ["bass", "drums", "piano", "guitar", "other"];

    private static readonly SKColorFilter WaxEdge = SKColorFilter.CreateColorMatrix(
    [
        1, 0, 0, 0, 0,
        0, 1, 0, 0, 0,
        0, 0, 1, 0, 0,
        0, 0, 0, 24, -11,   // a sharp edge on the blurred wax, so nearby blobs melt together
    ]);

    private Lamp LampFor(string key)
    {
        if (_lamps.TryGetValue(key, out var lamp)) return lamp;
        lamp = new Lamp();
        for (var i = 0; i < 7; i++)
        {
            lamp.Wax.Add(new Wax
            {
                X = _random.NextDouble() * 1.2 - .6, Y = _random.NextDouble(), Radius = .09 + _random.NextDouble() * .09,
                Heat = _random.NextDouble() * 2 - 1, Phase = _random.NextDouble() * Math.PI * 2,
            });
        }
        return _lamps[key] = lamp;
    }

    private void Lava()
    {
        var now = Environment.TickCount64;
        var dt = Math.Clamp((now - _lavaTicks) / 1000.0, 0, .1);
        _lavaTicks = now;

        // Each lamp: a name, a colour and how loud it is now.
        var lamps = new List<(string Key, SKColor Color, double Level)>();
        if (_stems.Count > 0)
        {
            var others = _stems.Keys.Where(k => k != "vocals")
                .OrderBy(k => Array.IndexOf(LampOrder, k) is var i && i < 0 ? 99 : i).ThenBy(k => k, StringComparer.Ordinal).ToList();
            var order = others.Take((others.Count + 1) / 2).ToList();
            if (_stems.ContainsKey("vocals")) order.Add("vocals");
            order.AddRange(others.Skip((others.Count + 1) / 2));
            foreach (var key in order)
            {
                lamps.Add((key, StemColors.GetValueOrDefault(key, SKColor.Parse("#c9bcff")), _stems[key].Loudness()));
            }
        }
        else
        {
            lamps.Add(("low", SKColor.Parse("#6ea8ff"), _spectrum.Band(40, 250) * 1.3));
            lamps.Add(("middle", SKColor.Parse("#ff7ac6"), _spectrum.Band(300, 3000) * 1.6));
            lamps.Add(("high", SKColor.Parse("#ffd166"), _spectrum.Band(4000, 14000) * 2.2));
        }

        // A dark room, lit a little by the lamps.
        _fill.Shader = null;
        _fill.Color = new SKColor(10, 8, 18);
        _canvas.DrawRect(0, 0, _width, _height, _fill);

        // Each lamp gets a slot across the room. With vocals, their lamp stands in the very middle,
        // a little bigger, and the other stems share the space on either side.
        var voiceAt = lamps.FindIndex(l => l.Key == "vocals");
        var slots = new (double Middle, double Width)[lamps.Count];
        if (voiceAt < 0)
        {
            for (var i = 0; i < lamps.Count; i++) slots[i] = (_width * (i + .5) / lamps.Count, _width / (double)lamps.Count);
        }
        else
        {
            var voiceWidth = _width * 1.25 / (lamps.Count + .25);
            var side = (_width - voiceWidth) / 2;
            slots[voiceAt] = (_width / 2.0, voiceWidth);
            var left = voiceAt;
            var right = lamps.Count - voiceAt - 1;
            for (var i = 0; i < left; i++) slots[i] = (side * (i + .5) / left, side / left);
            for (var i = 0; i < right; i++) slots[voiceAt + 1 + i] = (_width - side + side * (i + .5) / right, side / right);
        }
        var narrowest = slots.Where((_, i) => i != voiceAt).Select(s => s.Width).DefaultIfEmpty(_width).Min();
        for (var i = 0; i < lamps.Count; i++)
        {
            var (key, color, level) = lamps[i];
            var lamp = LampFor(key);
            // A hard hit: a sudden jump (not a swell), well above how loud this stem has been, and not right after the last one.
            var loud = Math.Min(1, level);
            var seconds = now / 1000.0;
            if (loud - lamp.Recent > .14 && loud > lamp.Usual * 1.4 + .1 && loud > .2 && seconds - lamp.LastHit > .35)
            {
                lamp.LastHit = seconds;
                Burst(lamp, loud - lamp.Usual);
            }
            lamp.Recent += (loud - lamp.Recent) * Math.Min(1, dt * 10);
            lamp.Usual += (loud - lamp.Usual) * Math.Min(1, dt * 1.2);
            lamp.Flash *= Math.Exp(-dt * 5);
            lamp.Level += (loud - lamp.Level) * Math.Min(1, dt * 8);
            lamp.Glow += (lamp.Level - lamp.Glow) * Math.Min(1, dt * 2);
            var voice = i == voiceAt;
            var height = _height * .86 * (voiceAt < 0 || voice ? 1 : .88);
            // Side lamps all match the narrowest slot, so a lone lamp on one side is not oversized.
            var width = Math.Min((voice ? slots[i].Width : narrowest) * .62, height * .36);
            DrawLamp(lamp, (float)slots[i].Middle, (float)(_height * .96), (float)width, (float)height, color, key, dt);
        }
    }

    /// <summary>One lamp standing on <paramref name="floor"/>: base, glass with the wax inside, and cap.</summary>
    private void DrawLamp(Lamp lamp, float middle, float floor, float width, float height, SKColor color, string name, double dt)
    {
        var baseTall = height * .2f;
        var capTall = height * .1f;
        var glassTop = floor - height + capTall;
        var glassBottom = floor - baseTall;
        var glassTall = glassBottom - glassTop;

        // Light spilling onto the wall and table.
        using (var glow = SKShader.CreateRadialGradient(new SKPoint(middle, glassBottom - glassTall * .3f), width * (1.6f + (float)lamp.Glow),
                   [color.WithAlpha((byte)Math.Min(255, 40 + lamp.Glow * 90 + lamp.Flash * 70)), SKColors.Transparent], SKShaderTileMode.Clamp))
        {
            _fill.Shader = glow;
            _canvas.DrawRect(middle - width * 3, glassTop - width, width * 6, height + width * 2, _fill);
            _fill.Shader = null;
        }

        // The glass: narrow at the top, widest low down.
        var outline = new SKPathBuilder();
        float Half(float t) => width * (.24f + .26f * (float)Math.Sin(Math.Pow(t, .8) * Math.PI * .92));   // t: 0 top .. 1 bottom
        outline.MoveTo(middle - Half(0), glassTop);
        for (var i = 1; i <= 24; i++)
        {
            var t = i / 24f;
            outline.LineTo(middle - Half(t), glassTop + glassTall * t);
        }
        for (var i = 24; i >= 0; i--)
        {
            var t = i / 24f;
            outline.LineTo(middle + Half(t), glassTop + glassTall * t);
        }
        outline.Close();
        using var glass = outline.Detach();
        outline.Dispose();

        // Liquid, lit from below.
        using (var liquid = SKShader.CreateLinearGradient(new SKPoint(0, glassTop), new SKPoint(0, glassBottom),
                   [Shade(color, .12f + (float)lamp.Flash * .08f), Shade(color, .22f + (float)lamp.Glow * .25f + (float)lamp.Flash * .15f)], SKShaderTileMode.Clamp))
        {
            _fill.Shader = liquid;
            _canvas.DrawPath(glass, _fill);
            _fill.Shader = null;
        }

        // Wax: warmed at the bottom, it rises; at the top it cools and sinks. Louder means hotter.
        var heat = .25 + lamp.Level * 2.2;
        var time = Environment.TickCount64 / 1000.0;
        var drag = Math.Exp(-dt * 2.6);
        foreach (var drop in lamp.Wax.Where(w => w.Spray))
        {
            // Droplets fly out, slow in the thick liquid, sink a little as they cool, bounce off the glass, and melt away.
            drop.SpeedX *= drag;
            drop.SpeedY = drop.SpeedY * drag - dt * .12;
            drop.X += drop.SpeedX * dt;
            drop.Y += drop.SpeedY * dt;
            if (Math.Abs(drop.X) > 1.15)
            {
                drop.X = Math.Sign(drop.X) * 1.15;
                drop.SpeedX = -drop.SpeedX * .4;
            }
            if (drop.Y is < .02 or > .98)
            {
                drop.Y = Math.Clamp(drop.Y, .02, .98);
                drop.SpeedY = -drop.SpeedY * .4;
            }
            drop.Life -= dt * .65;
            drop.Size = Math.Max(0, drop.Life);
        }
        lamp.Wax.RemoveAll(w => w.Spray && w.Life <= 0);
        foreach (var wax in lamp.Wax.Where(w => !w.Spray))
        {
            wax.Size += (1 - wax.Size) * Math.Min(1, dt * .7);
            if (wax.Y < .18) wax.Heat += dt * heat * 1.6;
            else if (wax.Y > .8) wax.Heat -= dt * (.9 + heat * .3);
            else wax.Heat -= dt * .08;
            wax.Heat = Math.Clamp(wax.Heat, -1, 1);
            wax.Rise += (wax.Heat * (.12 + heat * .1) - wax.Rise) * Math.Min(1, dt * 1.5);
            wax.Y = Math.Clamp(wax.Y + wax.Rise * dt, .02, .98);
            wax.X = Math.Sin(time * (.15 + wax.Radius) + wax.Phase) * .55;
        }

        _canvas.Save();
        _canvas.ClipPath(glass, SKClipOperation.Intersect, true);
        var blur = width * .07f;
        using (var layer = new SKPaint { ImageFilter = SKImageFilter.CreateColorFilter(WaxEdge, SKImageFilter.CreateBlur(blur, blur)) })
        {
            _canvas.SaveLayer(layer);
            _fill.Color = Shade(color, .62f + (float)lamp.Level * .2f + (float)lamp.Flash * .1f);
            // A pool of wax always lies on the bottom; it swells with the music.
            _canvas.DrawOval(middle, glassBottom, Half(1) * 1.1f, glassTall * (.05f + (float)lamp.Level * .05f), _fill);
            foreach (var blob in lamp.Wax.Where(w => !w.Spray))
            {
                var y = glassBottom - (float)blob.Y * glassTall;
                var r = width * (float)(blob.Radius * blob.Size * (1 + lamp.Level * .45));
                var cx = middle + (float)blob.X * Half((y - glassTop) / glassTall) * .8f;
                _canvas.DrawOval(cx, y, r * .9f, r * (1.05f + (float)Math.Abs(blob.Rise) * 1.5f), _fill);
            }
            _canvas.Restore();
        }

        // Burst droplets are too small to survive the melting blur, so they are drawn on their own, softly edged.
        using (var soft = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, Math.Max(.6f, width * .006f)))
        {
            _fill.MaskFilter = soft;
            foreach (var drop in lamp.Wax.Where(w => w.Spray))
            {
                var y = glassBottom - (float)drop.Y * glassTall;
                var r = width * (float)(drop.Radius * (.35 + drop.Size * .65));
                var cx = middle + (float)drop.X * Half(Math.Clamp((y - glassTop) / glassTall, 0, 1)) * .8f;
                var speed = (float)Math.Min(1, Math.Sqrt(drop.SpeedX * drop.SpeedX + drop.SpeedY * drop.SpeedY));
                _fill.Color = Shade(color, .66f + (float)lamp.Flash * .1f).WithAlpha((byte)(255 * Math.Min(1, drop.Life * 2.5)));
                _canvas.DrawOval(cx, y, r * (1 + speed * .25f), r * (1 + speed * .25f), _fill);
            }
            _fill.MaskFilter = null;
        }

        // Glass shine.
        using (var shine = SKShader.CreateLinearGradient(new SKPoint(middle - width * .5f, 0), new SKPoint(middle + width * .5f, 0),
                   [SKColors.White.WithAlpha(0), SKColors.White.WithAlpha(46), SKColors.White.WithAlpha(0), SKColors.White.WithAlpha(0)],
                   [0, .22f, .4f, 1], SKShaderTileMode.Clamp))
        {
            _fill.Shader = shine;
            _canvas.DrawPath(glass, _fill);
            _fill.Shader = null;
        }
        _canvas.Restore();

        // Metal cap and base.
        Metal(middle, glassTop - capTall, Half(0) * .55f, Half(0) * 1.05f, capTall);
        Metal(middle, glassBottom, Half(1) * 1.05f, width * .62f, baseTall);
        Text(name, middle, floor - baseTall * .4f, Math.Max(11, width * .13f), Shade(color, .8f), SKTextAlign.Center);
    }

    /// <summary>A brushed-metal band from <paramref name="topHalf"/> to <paramref name="bottomHalf"/> wide.</summary>
    private void Metal(float middle, float top, float topHalf, float bottomHalf, float tall)
    {
        using var builder = new SKPathBuilder();
        builder.MoveTo(middle - topHalf, top);
        builder.LineTo(middle + topHalf, top);
        builder.LineTo(middle + bottomHalf, top + tall);
        builder.LineTo(middle - bottomHalf, top + tall);
        builder.Close();
        using var path = builder.Detach();
        using var metal = SKShader.CreateLinearGradient(new SKPoint(middle - bottomHalf, 0), new SKPoint(middle + bottomHalf, 0),
            [new SKColor(70, 70, 82), new SKColor(205, 205, 215), new SKColor(110, 110, 124), new SKColor(45, 45, 56)],
            [0, .3f, .62f, 1], SKShaderTileMode.Clamp);
        _fill.Shader = metal;
        _canvas.DrawPath(path, _fill);
        _fill.Shader = null;
    }

    /// <summary>The colour at a lightness from 0 (black) to 1 (white), keeping its hue.</summary>
    private static SKColor Shade(SKColor color, float lightness)
    {
        color.ToHsl(out var h, out var s, out _);
        return SKColor.FromHsl(h, Math.Min(100, s), Math.Clamp(lightness * 100, 0, 100));
    }
}
