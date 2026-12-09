using System.Text.Json;
using Musich.App.Audio;
using Musich.Core.Data;

namespace Musich.App.Services;

/// <summary>The equalizer's and the stem mixer's settings, remembered between runs, with the web app's presets.</summary>
public sealed class Mixer(MusichDb db, AppSettings settings, AudioEngine audio)
{
    public static readonly Dictionary<string, double[]> Common = new()
    {
        ["Flat"] = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
        ["Rock"] = [5, 4, 3, 1, -1, -1, 1, 3, 4, 4],
        ["Pop"] = [-1, 1, 3, 4, 4, 2, 0, -1, -1, -1],
        ["Dance"] = [6, 5, 2, 0, 0, -3, -4, -4, 0, 0],
        ["Jazz"] = [3, 2, 1, 2, -1, -1, 0, 1, 2, 3],
        ["Classical"] = [0, 0, 0, 0, 0, 0, -3, -3, -3, -5],
        ["Bass boost"] = [7, 6, 5, 3, 1, 0, 0, 0, 0, 0],
        ["Treble boost"] = [0, 0, 0, 0, 0, 2, 4, 6, 7, 7],
        ["Voice"] = [-4, -3, -1, 2, 4, 4, 3, 1, 0, -1],
    };

    /// <summary>How loud each stem is in a stem preset (1 is as separated).</summary>
    public static readonly Dictionary<string, Func<string, double>> StemPresets = new()
    {
        ["Full mix"] = _ => 1,
        ["Karaoke (no vocals)"] = name => name == "vocals" ? 0 : 1,
        ["Vocals only"] = name => name == "vocals" ? 1 : 0,
        ["No drums"] = name => name == "drums" ? 0 : 1,
        ["Drums and bass"] = name => name is "drums" or "bass" ? 1 : 0,
        ["Vocals up"] = name => name == "vocals" ? 1.35 : .85,
    };

    public bool Enabled { get; set; }
    public double Preamp { get; set; }
    public double[] Bands { get; set; } = new double[10];
    /// <summary>Hear the song as its separated stems.</summary>
    public bool StemsOn { get; set; }
    public Dictionary<string, double> Stems { get; set; } = [];

    /// <summary>The stems' mix or their levels changed.</summary>
    public event Action? StemsChanged;

    public double LevelOf(string stem) => Stems.GetValueOrDefault(stem, 1);

    public void Load()
    {
        try
        {
            if (settings.Mixer is { } json && JsonSerializer.Deserialize<State>(json) is { } state)
            {
                Enabled = state.Enabled;
                Preamp = state.Preamp;
                Bands = state.Bands is { Length: 10 } ? state.Bands : new double[10];
                StemsOn = state.StemsOn;
                Stems = state.Stems ?? [];
            }
        }
        catch (JsonException)
        {
            // Start flat.
        }
        Apply();
    }

    public void Apply()
    {
        audio.Eq.Set(Enabled, Preamp, Bands);
        Remember();
    }

    private void Remember() => settings.Mixer = JsonSerializer.Serialize(new State(Enabled, Preamp, Bands, StemsOn, Stems));

    public void SetStemLevel(string stem, double level)
    {
        Stems[stem] = Math.Clamp(level, 0, 1.5);
        audio.Stems.SetGain(stem, Stems[stem]);
        Remember();
    }

    public void SetStemsOn(bool on)
    {
        StemsOn = on;
        Remember();
        StemsChanged?.Invoke();
    }

    public Dictionary<string, (double Preamp, double[] Bands, Dictionary<string, double> Stems)> Saved()
    {
        var result = new Dictionary<string, (double, double[], Dictionary<string, double>)>();
        foreach (var (name, json) in db.LoadPresets())
        {
            try
            {
                if (JsonSerializer.Deserialize<Preset>(json) is { Bands.Length: 10 } p) result[name] = (p.Preamp, p.Bands, p.Stems ?? []);
            }
            catch (JsonException)
            {
                // Skip a damaged preset.
            }
        }
        return result;
    }

    public void SavePreset(string name) =>
        db.SavePreset(name, JsonSerializer.Serialize(new Preset(Preamp, Bands, new Dictionary<string, double>(Stems))));

    public void DeletePreset(string name) => db.DeletePreset(name);

    private sealed record State(bool Enabled, double Preamp, double[] Bands, bool StemsOn = false, Dictionary<string, double>? Stems = null);
    private sealed record Preset(double Preamp, double[] Bands, Dictionary<string, double>? Stems = null);
}
