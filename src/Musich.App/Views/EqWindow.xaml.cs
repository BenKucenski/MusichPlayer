using System.Windows;
using System.Windows.Controls;
using Musich.App.Audio;
using Musich.App.Services;

namespace Musich.App.Views;

public partial class EqWindow : Window
{
    private const string CustomName = "Custom";
    private readonly Mixer _mixer;
    private readonly Slider[] _bands = new Slider[10];
    private readonly Slider _preamp;
    private readonly TextBlock[] _values = new TextBlock[11];
    private Dictionary<string, (double Preamp, double[] Bands, Dictionary<string, double> Stems)> _saved = [];
    private string _stemSignature = "";
    private bool _loading;

    public EqWindow(Mixer mixer)
    {
        InitializeComponent();
        _mixer = mixer;
        _preamp = AddSlider("Pre", 0, v => _mixer.Preamp = v);
        for (var i = 0; i < 10; i++)
        {
            var index = i;
            var hz = EqProvider.Frequencies[i];
            _bands[i] = AddSlider(hz >= 1000 ? $"{hz / 1000.0:0.#}k" : hz.ToString(), i + 1, v => _mixer.Bands[index] = v);
        }
        LoadPresets();
        Pull();
        RenderStems(true);
        App.Player.Changed += OnPlayerChanged;
        Closed += (_, _) => App.Player.Changed -= OnPlayerChanged;
    }

    private Slider AddSlider(string label, int index, Action<double> set)
    {
        var slider = new Slider
        {
            Orientation = Orientation.Vertical, Minimum = -12, Maximum = 12, TickFrequency = 1,
            IsSnapToTickEnabled = true, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 4),
        };
        var value = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center, Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush") };
        _values[index] = value;
        slider.ValueChanged += (_, e) =>
        {
            value.Text = $"{e.NewValue:+0;-0;0}";
            if (_loading) return;
            set(e.NewValue);
            _mixer.Apply();
            Presets.SelectedItem = CustomName;
        };
        var panel = new Grid { Margin = new Thickness(2, 0, 2, 0) };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition());
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var title = new TextBlock { Text = label, HorizontalAlignment = HorizontalAlignment.Center, FontWeight = FontWeights.SemiBold };
        Grid.SetRow(slider, 1);
        Grid.SetRow(value, 2);
        panel.Children.Add(title);
        panel.Children.Add(slider);
        panel.Children.Add(value);
        Sliders.Children.Add(panel);
        return slider;
    }

    private void LoadPresets()
    {
        _saved = _mixer.Saved();
        _loading = true;
        Presets.Items.Clear();
        Presets.Items.Add(CustomName);
        foreach (var name in Mixer.Common.Keys) Presets.Items.Add(name);
        foreach (var name in _saved.Keys) Presets.Items.Add("★ " + name);
        Presets.SelectedItem = CustomName;
        _loading = false;
    }

    /// <summary>Shows the mixer's current settings.</summary>
    private void Pull()
    {
        _loading = true;
        On.IsChecked = _mixer.Enabled;
        _preamp.Value = _mixer.Preamp;
        for (var i = 0; i < 10; i++) _bands[i].Value = _mixer.Bands[i];
        _loading = false;
        Delete.IsEnabled = Presets.SelectedItem is string s && s.StartsWith('★');
    }

    private void OnChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _mixer.Enabled = On.IsChecked == true;
        _mixer.Apply();
    }

    private void OnPreset(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || Presets.SelectedItem is not string name) return;
        Delete.IsEnabled = name.StartsWith('★');
        if (name == CustomName) return;
        if (name.StartsWith('★') && _saved.TryGetValue(name[2..], out var mine))
        {
            _mixer.Preamp = mine.Preamp;
            _mixer.Bands = [.. mine.Bands];
        }
        else if (Mixer.Common.TryGetValue(name, out var bands))
        {
            _mixer.Preamp = 0;
            _mixer.Bands = [.. bands];
        }
        _mixer.Enabled = true;
        _mixer.Apply();
        var chosen = name;
        Pull();
        _loading = true;
        Presets.SelectedItem = chosen;
        _loading = false;
        Delete.IsEnabled = chosen.StartsWith('★');
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var name = PromptDialog.Ask(this, "Save preset", "Name this equalizer setting.", "", "Save");
        if (string.IsNullOrWhiteSpace(name)) return;
        _mixer.SavePreset(name);
        LoadPresets();
        _loading = true;
        Presets.SelectedItem = "★ " + name;
        _loading = false;
        Delete.IsEnabled = true;
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        if (Presets.SelectedItem is not string name || !name.StartsWith('★')) return;
        _mixer.DeletePreset(name[2..]);
        LoadPresets();
        Delete.IsEnabled = false;
    }

    // ---- stems ----------------------------------------------------------------------------------

    private void OnPlayerChanged() => RenderStems(false);

    private static string Capitalize(string name) => name.Length == 0 ? name : char.ToUpperInvariant(name[0]) + name[1..];

    /// <summary>Shows where the song's splitting is, and the stem sliders once it is done. Skips redrawing when nothing changed, so a slider being dragged is left alone.</summary>
    private void RenderStems(bool force)
    {
        var player = App.Player;
        var (state, message, stems, loading) = player.StemStatus();
        var signature = string.Join("|", state, message, string.Join(",", stems), loading, player.Mixer.StemsOn);
        if (!force && signature == _stemSignature) return;
        _stemSignature = signature;
        StemBox.Children.Clear();
        var muted = (System.Windows.Media.Brush)FindResource("MutedBrush");
        TextBlock Note(string text, bool dim = true) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = dim ? muted : (System.Windows.Media.Brush)FindResource("TextBrush"), Margin = new Thickness(0, 4, 0, 0) };

        switch (state)
        {
            case "done":
                var use = new CheckBox { Content = "Mix stems", IsChecked = player.Mixer.StemsOn, VerticalAlignment = VerticalAlignment.Center };
                use.Click += (_, _) =>
                {
                    player.Mixer.SetStemsOn(use.IsChecked == true);
                    _stemSignature = "";
                };
                var presets = new ComboBox { Width = 200, Margin = new Thickness(18, 0, 0, 0) };
                presets.Items.Add("Stem presets…");
                foreach (var name in Mixer.StemPresets.Keys) presets.Items.Add(name);
                presets.SelectedIndex = 0;
                presets.SelectionChanged += (_, _) =>
                {
                    if (presets.SelectedItem is not string name || !Mixer.StemPresets.TryGetValue(name, out var level)) return;
                    foreach (var stem in stems) player.Mixer.SetStemLevel(stem, level(stem));
                    player.Mixer.SetStemsOn(true);
                    RenderStems(true);
                };
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(use);
                row.Children.Add(presets);
                if (loading) row.Children.Add(new TextBlock { Text = "Loading stems…", Foreground = muted, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
                StemBox.Children.Add(row);
                foreach (var stem in stems) StemBox.Children.Add(StemSlider(stem));
                break;
            case "working":
                StemBox.Children.Add(Note("Splitting… " + message, false));
                StemBox.Children.Add(Note("You can keep listening. It carries on while the player is open."));
                break;
            case "sending":
                StemBox.Children.Add(new Button { Content = "Sending to StemDeck…", IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Left });
                break;
            case "idle":
            case "failed":
                var split = new Button { Content = state == "failed" ? "Try splitting again" : "Split this song into stems", HorizontalAlignment = HorizontalAlignment.Left };
                split.Click += async (_, _) =>
                {
                    split.IsEnabled = false;
                    await player.SplitCurrentAsync();
                };
                StemBox.Children.Add(split);
                if (message.Length > 0) StemBox.Children.Add(Note(message));
                break;
            default:
                StemBox.Children.Add(Note(message));
                break;
        }
    }

    private Grid StemSlider(string stem)
    {
        var mixer = App.Player.Mixer;
        var grid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(50) });
        var label = new TextBlock { Text = Capitalize(stem), VerticalAlignment = VerticalAlignment.Center };
        var value = new TextBlock { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        var slider = new Slider { Minimum = 0, Maximum = 1.5, SmallChange = .05, LargeChange = .25, TickFrequency = .05, IsSnapToTickEnabled = true, Value = mixer.LevelOf(stem), VerticalAlignment = VerticalAlignment.Center };
        value.Text = $"{slider.Value:P0}";
        slider.ValueChanged += (_, e) =>
        {
            value.Text = $"{e.NewValue:P0}";
            mixer.SetStemLevel(stem, e.NewValue);
            if (!mixer.StemsOn)
            {
                mixer.SetStemsOn(true);
                _stemSignature = "";
            }
        };
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(value, 2);
        grid.Children.Add(label);
        grid.Children.Add(slider);
        grid.Children.Add(value);
        return grid;
    }
}
