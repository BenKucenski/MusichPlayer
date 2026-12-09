using System.Windows;
using System.Windows.Media;
using Musich.App.Audio;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using SkiaSharp.Views.WPF;

namespace Musich.App.Visuals;

/// <summary>Draws the visualization continuously while it is shown, at a capped internal size so it stays smooth full screen.</summary>
public sealed class VisualizerSurface : SKElement
{
    private const int MaxLongEdge = 1920;
    private readonly Spectrum _spectrum = new();
    private readonly VisualizerRenderer _renderer = new();
    private SKSurface? _offscreen;
    private readonly Dictionary<string, Spectrum> _stemSpectra = [];
    private static readonly IReadOnlyDictionary<string, Spectrum> None = new Dictionary<string, Spectrum>();
    private bool _running;

    public AudioEngine? Engine { get; set; }
    public int Mode { get; set; }
    public bool Picked { get; set; }
    /// <summary>What Hippy mode tells you when a song has no stems.</summary>
    public string HippyHint { set => _renderer.HippyHint = value; }

    public void Start()
    {
        if (_running) return;
        _running = true;
        CompositionTarget.Rendering += OnFrame;
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    public void Clear()
    {
        _renderer.Reset();
        _offscreen?.Canvas.Clear(SKColors.Black);
    }

    private void OnFrame(object? sender, EventArgs e) => InvalidateVisual();

    protected override void OnPaintSurface(SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Black);
        if (Engine is null) return;

        var scale = Math.Min(1.0, MaxLongEdge / (double)Math.Max(e.Info.Width, e.Info.Height));
        var width = Math.Max(2, (int)(e.Info.Width * scale));
        var height = Math.Max(2, (int)(e.Info.Height * scale));
        if (_offscreen is null || _offscreen.Canvas.DeviceClipBounds.Width != width || _offscreen.Canvas.DeviceClipBounds.Height != height)
        {
            _offscreen?.Dispose();
            _offscreen = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
            _offscreen.Canvas.Clear(SKColors.Black);
            _renderer.Reset();
        }

        _spectrum.Update(Engine);
        var taps = Engine.Stems.Loaded ? Engine.Stems.Taps : null;
        if (taps is null) _stemSpectra.Clear();
        else
        {
            foreach (var name in _stemSpectra.Keys.Where(k => !taps.ContainsKey(k)).ToList()) _stemSpectra.Remove(name);
            foreach (var (name, tap) in taps)
            {
                if (!_stemSpectra.TryGetValue(name, out var spectrum)) _stemSpectra[name] = spectrum = new Spectrum();
                spectrum.Update(tap, Engine.SampleRate);
            }
        }
        _renderer.Draw(_offscreen, _spectrum, taps is null ? None : _stemSpectra, Mode, Picked);
        using var image = _offscreen.Snapshot();
        canvas.DrawImage(image, new SKRect(0, 0, e.Info.Width, e.Info.Height));
    }
}
