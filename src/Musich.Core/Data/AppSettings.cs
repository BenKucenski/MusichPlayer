using System.Globalization;

namespace Musich.Core.Data;

/// <summary>Typed access to the saved connection and player options.</summary>
public sealed class AppSettings(MusichDb db)
{
    public string Server { get => db.Get("server") ?? ""; set => db.Set("server", value); }
    public string ApiKey { get => Secrets.Unprotect(db.Get("secret.apikey")) ?? ""; set => db.Set("secret.apikey", Secrets.Protect(value)); }
    public string Identity { get => Secrets.Unprotect(db.Get("secret.identity")) ?? ""; set => db.Set("secret.identity", Secrets.Protect(value)); }

    /// <summary>The Immich album the music is kept in.</summary>
    public string AlbumName { get => string.IsNullOrWhiteSpace(db.Get("album")) ? "Music" : db.Get("album")!; set => db.Set("album", string.IsNullOrWhiteSpace(value) ? null : value.Trim()); }

    public bool IsConfigured => Server.Length > 0 && ApiKey.Length > 0 && Identity.Length > 0;

    /// <summary>Days a saved song is kept offline.</summary>
    public int KeepDays { get => Int("keepDays", 30); set => db.Set("keepDays", value.ToString(CultureInfo.InvariantCulture)); }
    /// <summary>Whether every song that plays is also saved for offline.</summary>
    public bool KeepPlayed { get => Flag("keepPlayed", false); set => db.Set("keepPlayed", value ? "1" : "0"); }
    public bool Shuffle { get => Flag("shuffle", false); set => db.Set("shuffle", value ? "1" : "0"); }
    public bool Loop { get => Flag("loop", true); set => db.Set("loop", value ? "1" : "0"); }
    public bool IncludeSubfolders { get => Flag("subfolders", false); set => db.Set("subfolders", value ? "1" : "0"); }
    public bool DragMoves { get => Flag("dragMoves", false); set => db.Set("dragMoves", value ? "1" : "0"); }
    public double Volume { get => double.Parse(db.Get("volume") ?? "0.8", CultureInfo.InvariantCulture); set => db.Set("volume", value.ToString(CultureInfo.InvariantCulture)); }
    public string LastVisual { get => db.Get("visual") ?? "bars"; set => db.Set("visual", value); }
    public string? Queue { get => db.Get("queue"); set => db.Set("queue", value); }
    public string? Playback { get => db.Get("playback"); set => db.Set("playback", value); }
    public string? Mixer { get => db.Get("mixer"); set => db.Set("mixer", value); }
    /// <summary>The StemDeck server that splits songs, or empty.</summary>
    public string StemDeckUrl { get => db.Get("stemdeck") ?? ""; set => db.Set("stemdeck", value); }
    public bool StemsEnabled { get => Flag("stemsEnabled", false); set => db.Set("stemsEnabled", value ? "1" : "0"); }
    public int StemDays { get => Int("stemDays", 90); set => db.Set("stemDays", value.ToString(CultureInfo.InvariantCulture)); }
    public bool StemsReady => StemsEnabled && StemDeckUrl.Length > 0;
    public string? Layout { get => db.Get("layout"); set => db.Set("layout", value); }

    private int Int(string key, int fallback) => int.TryParse(db.Get(key), out var v) ? v : fallback;
    private bool Flag(string key, bool fallback) => db.Get(key) is { } v ? v == "1" : fallback;
}
