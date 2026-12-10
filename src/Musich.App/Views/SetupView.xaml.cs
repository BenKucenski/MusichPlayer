using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Musich.Core.Age;
using Musich.Core.Immich;
using Musich.Core.Sync;

namespace Musich.App.Views;

public partial class SetupView : UserControl
{
    private bool _hasKey;
    private bool _hasIdentity;
    private bool _busy;

    public SetupView()
    {
        InitializeComponent();
    }

    /// <summary>The connection is saved and the library is ready.</summary>
    public event Action? Finished;
    public event Action<string, bool>? Toast;

    /// <summary>Loads what is saved. The secrets are never shown again; leaving them blank keeps them.</summary>
    public void Refresh()
    {
        var settings = App.Settings;
        Server.Text = settings.Server;
        AlbumName.Text = settings.AlbumName;
        _hasKey = settings.ApiKey.Length > 0;
        _hasIdentity = settings.Identity.Length > 0;
        Key.Password = "";
        Identity.Text = "";
        KeyHelp.Text = _hasKey
            ? "A key is saved. Leave this empty to keep it, or enter a new one to replace it."
            : "Create it in Immich under Account Settings → API Keys. It needs user.read, album.read, asset.read and asset.download.";
        IdentityHelp.Text = _hasIdentity
            ? $"An identity is saved ({RecipientOf(settings.Identity)}). Leave this empty to keep it, or paste a new one to replace it."
            : "Paste the AGE-SECRET-KEY-1… (or post-quantum AGE-SECRET-KEY-PQ-1…) line, or browse to your identity.txt. This is the private key that matches the recipient the music was encrypted for.";
        KeepDays.Text = settings.KeepDays.ToString();
        KeepPlayed.IsChecked = settings.KeepPlayed;
        StemsEnabled.IsChecked = settings.StemsEnabled;
        StemUrl.Text = settings.StemDeckUrl;
        StemDays.Text = settings.StemDays.ToString();

        var configured = settings.IsConfigured;
        More.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
        Heading.Text = configured ? "Settings" : "Connect to Immich";
        Intro.Visibility = configured ? Visibility.Collapsed : Visibility.Visible;
        SaveButton.Content = configured ? "Save" : "Save and sync library";
        ShowCounts();
    }

    private static string RecipientOf(string identity)
    {
        try { return AgeIdentity.Parse(identity)[0].Recipient[..16] + "…"; }
        catch (AgeException) { return "unreadable"; }
    }

    private void ShowCounts()
    {
        var player = App.Player;
        LibraryStatus.Text = $"{player.Index.All.Count} songs in {player.Index.Folders.Count - 1} folders on this PC.";
        var (count, bytes) = App.Db.CacheSize();
        CacheStatus.Text = count == 0 ? "No songs are saved for offline." : $"{count} songs saved for offline ({bytes / 1_048_576.0:0.#} MB).";
        var stemBytes = player.StemService.Bytes();
        StemStatus.Text = stemBytes == 0 ? "No stems are saved." : $"Saved stems use {stemBytes / 1_048_576.0:0.#} MB.";
    }

    private void Say(string text, bool error = false)
    {
        Status.Text = text;
        Status.Foreground = error ? System.Windows.Media.Brushes.IndianRed : (System.Windows.Media.Brush)FindResource("TextBrush");
    }

    private void SetBusy(bool busy, bool progress = false)
    {
        _busy = busy;
        IsEnabled = !busy;
        Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Progress.IsIndeterminate = busy && !progress;
        Cursor = busy ? System.Windows.Input.Cursors.Wait : null;
    }

    /// <summary>The server, key and identity as entered, filling in what is saved for blanks. Null (with a message) if unusable.</summary>
    private (string Server, string Key, string Identity)? Entered()
    {
        var key = Key.Password.Trim().Length > 0 ? Key.Password.Trim() : App.Settings.ApiKey;
        var identity = Identity.Text.Trim().Length > 0 ? Identity.Text.Trim() : App.Settings.Identity;
        string server;
        try
        {
            server = ImmichClient.NormalizeServer(Server.Text);
        }
        catch (ImmichException e)
        {
            Say(e.Message, true);
            return null;
        }
        if (key.Length == 0)
        {
            Say("Enter the Immich API key.", true);
            return null;
        }
        if (identity.Length == 0)
        {
            Say("Enter the age identity, or browse to your identity.txt.", true);
            return null;
        }
        try
        {
            AgeIdentity.Parse(identity);
        }
        catch (Exception e) when (e is AgeException or FormatException)
        {
            Say(e is FormatException ? "That age key is damaged (its checksum does not match)." : e.Message, true);
            return null;
        }
        return (server, key, identity);
    }

    private void OnBrowseIdentity(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Choose your age identity file", Filter = "age identity (*.txt)|*.txt|All files|*.*" };
        if (dialog.ShowDialog() != true) return;
        try
        {
            if (new FileInfo(dialog.FileName).Length > 64 * 1024) throw new IOException("That file is too large to be an age identity.");
            Identity.Text = File.ReadAllText(dialog.FileName);
        }
        catch (IOException ex)
        {
            Say(ex.Message, true);
        }
    }

    private async Task<(string Name, int Songs)?> TestAsync((string Server, string Key, string Identity) entered)
    {
        using var client = new ImmichClient(entered.Server, entered.Key);
        var (owner, name) = await client.GetMeAsync();
        var album = await client.FindAlbumAsync(owner, AlbumName.Text.Trim().Length > 0 ? AlbumName.Text.Trim() : "Music")
            ?? throw new ImmichException("Connected as " + name + ", but there is no album of yours called " + (AlbumName.Text.Trim().Length > 0 ? AlbumName.Text.Trim() : "Music") + ".");
        var assets = await client.GetAlbumAssetsAsync(album);
        return (name, assets.Count(a => a.FileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)));
    }

    private async void OnTest(object sender, RoutedEventArgs e)
    {
        if (Entered() is not { } entered) return;
        SetBusy(true);
        Say("Connecting…");
        try
        {
            var (name, songs) = (await TestAsync(entered))!.Value;
            Say($"Connected as {name}. The album holds {songs} songs. The age key is valid.");
        }
        catch (Exception ex) when (ex is ImmichException or HttpRequestException)
        {
            Say(ex.Message, true);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (Entered() is not { } entered) return;
        SetBusy(true);
        Say("Checking the connection…");
        try
        {
            await TestAsync(entered);
        }
        catch (Exception ex) when (ex is ImmichException or HttpRequestException)
        {
            Say(ex.Message, true);
            SetBusy(false);
            return;
        }

        var settings = App.Settings;
        var changedServer = settings.Server.Length > 0 && settings.Server != entered.Server;
        settings.Server = entered.Server;
        settings.AlbumName = AlbumName.Text;
        settings.ApiKey = entered.Key;
        settings.Identity = entered.Identity;
        Key.Password = "";
        Identity.Text = "";
        if (changedServer)
        {
            // A different server has different assets, so the old catalog and saved songs no longer apply.
            App.Db.ClearCatalog();
            App.Player.ReloadLibrary();
        }
        SetBusy(false);
        await SyncAsync(thenFinish: true);
    }

    private async void OnSync(object sender, RoutedEventArgs e) => await SyncAsync(thenFinish: false);

    private async void OnResetFolders(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (MessageBox.Show(Window.GetWindow(this),
                "Reset the folders?\n\nEvery folder and playlist on this PC is deleted, including folders you made, songs you moved or copied, and the places saved in playlists. "
                + "All songs are then filed again into By Artist and Album and Imported, as they come from Musich.\n\n"
                + "Songs saved for offline, visualizations and stems are kept. This cannot be undone.",
                "Musich Player", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        await SyncAsync(thenFinish: false, reset: true);
    }

    private async Task SyncAsync(bool thenFinish, bool reset = false)
    {
        if (_busy) return;
        var settings = App.Settings;
        SetBusy(true);
        var progress = new Progress<SyncProgress>(p =>
        {
            Say(p.Total > 0 ? $"{p.Message} {p.Done} of {p.Total}" : p.Message);
            if (p.Total > 0)
            {
                Progress.IsIndeterminate = false;
                Progress.Maximum = p.Total;
                Progress.Value = p.Done;
            }
        });
        try
        {
            using var client = new ImmichClient(settings.Server, settings.ApiKey);
            var result = await LibrarySync.RunAsync(client, App.Db, progress, settings.AlbumName, reset);
            App.Player.ReloadLibrary();
            var text = reset
                ? $"Folders reset: {result.Songs} songs filed into the default folders."
                : $"Updated: {result.Songs} songs, {result.NewSongs} new.";
            if (result.Unreadable > 0) text += $" {result.Unreadable} could not be read and were skipped.";
            Say(text);
            ShowCounts();
            Toast?.Invoke(text, false);
            if (thenFinish) Finished?.Invoke();
        }
        catch (Exception ex) when (ex is ImmichException or HttpRequestException)
        {
            Say(ex.Message, true);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void OnImportCatalog(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Choose the web app's catalog.json", Filter = "catalog.json|*.json|All files|*.*" };
        if (dialog.ShowDialog() != true) return;
        try
        {
            if (new FileInfo(dialog.FileName).Length > 200L * 1024 * 1024) throw new IOException("That file is too large to be a catalog.");
            var result = CatalogImport.Import(App.Db, File.ReadAllText(dialog.FileName));
            App.Player.ReloadLibrary();
            ShowCounts();
            var text = $"Imported {result.Tracks} songs, {result.Paths} new folder locations and {result.Folders} extra folders.";
            Say(text);
            Toast?.Invoke(text, false);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or Core.Library.LibraryException)
        {
            Say(ex is System.Text.Json.JsonException ? "That file is not valid JSON." : ex.Message, true);
        }
    }

    private void OnApplyPlayer(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(KeepDays.Text, out var days) || days < 1 || days > 3650)
        {
            Say("Enter a number of days from 1 to 3650.", true);
            return;
        }
        App.Settings.KeepDays = days;
        App.Settings.KeepPlayed = KeepPlayed.IsChecked == true;
        var removed = App.Db.PurgeCachedOlderThan(days);
        App.Player.RefreshSaved();
        ShowCounts();
        Say(removed > 0 ? $"Saved. {removed} older saved songs were removed." : "Saved.");
    }

    private void OnApplyStems(object sender, RoutedEventArgs e)
    {
        var address = StemUrl.Text.Trim();
        if (address.Length > 0 && Core.Stems.StemDeckClient.NormalizeUrl(address) is not { } url)
        {
            Say("Enter the StemDeck address like https://stemdeck.example.com.", true);
            return;
        }
        else if (address.Length > 0)
        {
            address = Core.Stems.StemDeckClient.NormalizeUrl(address)!;
        }
        if (!int.TryParse(StemDays.Text, out var days) || days < 1 || days > 3650)
        {
            Say("Enter a number of days from 1 to 3650.", true);
            return;
        }
        if (StemsEnabled.IsChecked == true && address.Length == 0)
        {
            Say("Enter the StemDeck address to turn on stem splitting.", true);
            return;
        }
        App.Settings.StemDeckUrl = address;
        App.Settings.StemsEnabled = StemsEnabled.IsChecked == true;
        App.Settings.StemDays = days;
        StemUrl.Text = address;
        var removed = App.Player.StemService.Prune(days);
        App.Player.UpdateStemNeeds();
        App.Player.NotifyChanged();
        ShowCounts();
        Say(removed > 0 ? $"Saved. Stems for {removed} songs not used for {days} days were removed." : "Saved.");
    }

    private void OnClearStems(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(Window.GetWindow(this), "Delete every saved stem from this PC? Songs can be split again later.", "Musich Player",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        App.Player.Audio.DetachStems();
        App.Player.StemService.DeleteAll();
        App.Player.NotifyChanged();
        ShowCounts();
    }

    private void OnClearOffline(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(Window.GetWindow(this), "Remove every song saved for offline from this PC?", "Musich Player",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        App.Db.ClearCached();
        App.Player.RefreshSaved();
        ShowCounts();
    }

    private void OnDisconnect(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(Window.GetWindow(this),
                "Forget the connection, the age key, the folder layout and all saved songs on this PC?\n\nNothing in Immich is changed.",
                "Musich Player", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        App.Player.Audio.Stop();
        App.Db.ClearCatalog();
        foreach (var key in new[] { "server", "secret.apikey", "secret.identity", "queue", "playback" }) App.Db.Set(key, null);
        App.Player.ReloadLibrary();
        Refresh();
        Say("Disconnected.");
    }

    private void OnBack(object sender, RoutedEventArgs e) => Finished?.Invoke();
}
