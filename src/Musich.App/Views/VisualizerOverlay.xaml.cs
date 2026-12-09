using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Musich.App.Services;
using Musich.App.Visuals;

namespace Musich.App.Views;

/// <summary>
/// The visualizer, in the window or (with the window's full screen) over the whole screen. Each song can
/// have its own visualization: stepping through notes what the song last used, and Save pins one.
/// </summary>
public partial class VisualizerOverlay : UserControl
{
    private readonly DispatcherTimer _idle = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _note = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private Dictionary<string, (string Mode, bool Saved)> _visuals = [];
    private string? _shownHash;
    private int _mode;

    public VisualizerOverlay()
    {
        InitializeComponent();
        _idle.Tick += (_, _) => HideControls();
        _note.Tick += (_, _) =>
        {
            _note.Stop();
            if (_shownHash is { } hash && !(_visuals.TryGetValue(hash, out var v) && v.Saved)) Keep([hash], VisualizerRenderer.Modes[_mode].Key, false);
        };
        App.Player.Changed += OnPlayerChanged;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) Surface.Start();
            else Surface.Stop();
        };
    }

    public event Action? CloseRequested;
    public event Action? FullScreenRequested;
    /// <summary>Saved visualizations changed, so the song list can mark them.</summary>
    public event Action? VisualsChanged;

    public Dictionary<string, (string Mode, bool Saved)> Visuals => _visuals;

    public string? SavedLabel(string hash) =>
        _visuals.TryGetValue(hash, out var v) && v.Saved ? VisualizerRenderer.NameOf(v.Mode) : null;

    public void LoadVisuals() => _visuals = App.Db.LoadVisuals();

    public void SetFullScreenState(bool full) => FullToggle.Content = full ? "⛶ Exit full screen" : "⛶ Full screen";

    public void Open()
    {
        LoadVisuals();
        Surface.Engine = App.Player.Audio;
        App.Player.VisualizerOpen = true;
        UpdateHint();
        Visibility = Visibility.Visible;
        ShowSong();
        Hint.Visibility = Visibility.Visible;
        Controls.Visibility = Visibility.Collapsed;
        Cursor = null;
        Focus();
        _idle.Stop();
        _idle.Start();
    }

    public void Close()
    {
        App.Player.VisualizerOpen = false;
        _idle.Stop();
        _note.Stop();
        Visibility = Visibility.Collapsed;
        Cursor = null;
    }

    private void OnPlayerChanged()
    {
        if (!IsVisible) return;
        var hash = App.Player.Current?.Hash;
        if (hash != _shownHash) ShowSong();
        SongName.Text = SongTitle();
        UpdateHint();
    }

    private void UpdateHint() => Surface.HippyHint = App.Settings.StemsReady
        ? App.Player.StemStatus().State == "working" ? "Splitting this song… it will start when the stems are ready." : "Split this song in EQ, or wait while they load."
        : "Turn on stem splitting in Settings.";

    private static string SongTitle()
    {
        var track = App.Player.CurrentTrack;
        return track is null ? "" : track.Artist.Length > 0 ? $"{track.Title} · {track.Artist}" : track.Title;
    }

    /// <summary>The visualization for the song now playing.</summary>
    private void ShowSong()
    {
        _shownHash = App.Player.Current?.Hash;
        Surface.Picked = false;
        var key = _shownHash is not null && _visuals.TryGetValue(_shownHash, out var v) ? v.Mode : App.Settings.LastVisual;
        ShowMode(VisualizerRenderer.IndexOf(key));
        SongName.Text = SongTitle();
    }

    private void ShowMode(int mode)
    {
        _mode = mode;
        Surface.Mode = mode;
        Surface.Clear();
        ModeName.Text = VisualizerRenderer.Modes[mode].Name;
        var key = VisualizerRenderer.Modes[mode].Key;
        SaveToggle.IsEnabled = _shownHash is not null;
        SaveToggle.IsChecked = _shownHash is not null && _visuals.TryGetValue(_shownHash, out var v) && v.Saved && v.Mode == key;
    }

    /// <summary>Stepping through by hand is noted for the song, once the choice settles.</summary>
    public void Step(int by)
    {
        Surface.Picked = true;
        ShowMode((_mode + by + VisualizerRenderer.Modes.Length) % VisualizerRenderer.Modes.Length);
        App.Settings.LastVisual = VisualizerRenderer.Modes[_mode].Key;
        _note.Stop();
        _note.Start();
    }

    /// <summary>Remembers a visualization for songs. An empty mode forgets it.</summary>
    public void Keep(IEnumerable<string> hashes, string mode, bool saved)
    {
        var list = hashes.ToList();
        App.Db.SetVisual(list, mode, saved);
        LoadVisuals();
        VisualsChanged?.Invoke();
    }

    private void OnSaveToggle(object sender, RoutedEventArgs e)
    {
        if (_shownHash is not { } hash) return;
        _note.Stop();
        var on = SaveToggle.IsChecked == true;
        var key = VisualizerRenderer.Modes[_mode].Key;
        if (on)
        {
            Keep([hash], key, true);
        }
        else
        {
            // Taking a save back leaves it as the song's last used.
            Keep([hash], "", false);
            Keep([hash], key, false);
        }
        ShowMode(_mode);
        Hint.Text = on ? $"{VisualizerRenderer.Modes[_mode].Name} saved for this song." : "No longer saved for this song.";
        Hint.Visibility = Visibility.Visible;
    }

    // ---- controls come and go with the mouse ------------------------------------------------

    private Point _lastMouse;

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        var at = e.GetPosition(this);
        if (Math.Abs(at.X - _lastMouse.X) + Math.Abs(at.Y - _lastMouse.Y) < 3) return;
        _lastMouse = at;
        Controls.Visibility = Visibility.Visible;
        Hint.Visibility = Visibility.Collapsed;
        Cursor = null;
        _idle.Stop();
        _idle.Start();
    }

    private void HideControls()
    {
        _idle.Stop();
        if (Controls.IsMouseOver) return;
        Controls.Visibility = Visibility.Collapsed;
        Hint.Visibility = Visibility.Collapsed;
        Cursor = Cursors.None;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        switch (e.Key)
        {
            case Key.Right: Step(1); e.Handled = true; break;
            case Key.Left: Step(-1); e.Handled = true; break;
            case Key.F: FullScreenRequested?.Invoke(); e.Handled = true; break;
            case Key.Space: App.Player.TogglePlay(); e.Handled = true; break;
            case Key.Escape: CloseRequested?.Invoke(); e.Handled = true; break;
        }
    }

    private void OnPrevious(object sender, RoutedEventArgs e) => Step(-1);
    private void OnNext(object sender, RoutedEventArgs e) => Step(1);
    private void OnFull(object sender, RoutedEventArgs e) => FullScreenRequested?.Invoke();
    private void OnClose(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
