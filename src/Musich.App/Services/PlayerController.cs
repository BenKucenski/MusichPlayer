using System.IO;
using System.Net.Http;
using System.Text.Json;
using Musich.App.Audio;
using Musich.Core.Data;
using Musich.Core.Immich;
using Musich.Core.Library;
using Musich.Core.Playback;
using Musich.Core.Stems;

namespace Musich.App.Services;

public enum SongState { None, Loading, Playing, Paused, Failed }

/// <summary>
/// Everything the library and player share: the catalog, the queue and the current song. A port of the
/// web player's behaviour (resume, shuffle that keeps its order, Loop, skipping to saved songs when offline).
/// Lives on the UI thread.
/// </summary>
public sealed class PlayerController : IDisposable
{
    private readonly TrackAudio _source;
    private CancellationTokenSource? _load;
    private DateTime _lastSaved = DateTime.MinValue;
    private readonly System.Windows.Threading.DispatcherTimer _stemTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly Dictionary<string, string> _stemNotes = [];
    private readonly HashSet<string> _sending = [];
    private bool _polling;
    private string? _loadingStems;
    private bool _visualizerOpen;

    public PlayerController(MusichDb db, AppSettings settings)
    {
        Db = db;
        Settings = settings;
        _source = new TrackAudio(db, settings, () => new ImmichClient(settings.Server, settings.ApiKey));
        Audio = new AudioEngine { Volume = (float)settings.Volume };
        Mixer = new Mixer(db, settings, Audio);
        StemService = new StemService(db, new BlobCrypto(db), () => settings.StemsReady && StemDeckClient.NormalizeUrl(settings.StemDeckUrl) is { } url ? new StemDeckClient(url) : null);
        Mixer.StemsChanged += () => { UpdateStemNeeds(); };
        _stemTimer.Tick += (_, _) => _ = PollStemsAsync();
        _stemTimer.Start();
        Audio.Ended += OnEnded;
        Queue = new PlayQueue { Loop = settings.Loop };
        Queue.SetShuffle(settings.Shuffle, new LibraryIndex(new VirtualLibrary(), new Dictionary<string, TrackRecord>()));
        IncludeSubfolders = settings.IncludeSubfolders;
        Index = new LibraryIndex(new VirtualLibrary(), Records);
    }

    public MusichDb Db { get; }
    public AppSettings Settings { get; }
    public AudioEngine Audio { get; }
    public Mixer Mixer { get; }
    public StemService StemService { get; }
    public PlayQueue Queue { get; }
    public LibraryIndex Index { get; private set; }
    public Dictionary<string, TrackRecord> Records { get; private set; } = [];
    /// <summary>Playlist folders and their saved places (null until played).</summary>
    public Dictionary<string, string?> Playlists { get; private set; } = [];
    public HashSet<string> SavedHashes { get; private set; } = [];

    public bool Loading { get; private set; }
    public bool Ready { get; private set; }
    public bool Finished { get; private set; }
    public bool WantsPlayback { get; private set; }
    public TimeSpan RestoreTime { get; private set; }
    public bool LoadFailed { get; private set; }

    public bool IncludeSubfolders
    {
        get => _includeSubfolders;
        set
        {
            if (_includeSubfolders == value) return;
            _includeSubfolders = value;
            Settings.IncludeSubfolders = value;
            Queue.Refresh(Index);
            SaveQueue();
            Changed?.Invoke();
        }
    }
    private bool _includeSubfolders;

    /// <summary>The queue or the player's state changed.</summary>
    public event Action? Changed;
    /// <summary>The catalog was reloaded or edited.</summary>
    public event Action? LibraryChanged;

    public void NotifyChanged() => Changed?.Invoke();
    public event Action<string, bool>? Toast;

    private void Say(string message, bool error = false) => Toast?.Invoke(message, error);

    // ---- library ------------------------------------------------------------------------------

    public void ReloadLibrary()
    {
        Records = Db.LoadTracks();
        Index = new LibraryIndex(Db.LoadTree(), Records);
        Playlists = Db.LoadPlaylists();
        SavedHashes = Db.CachedHashes();
        Queue.Refresh(Index);
        LibraryChanged?.Invoke();
        Changed?.Invoke();
    }

    public void RefreshSaved()
    {
        SavedHashes = Db.CachedHashes();
        Changed?.Invoke();
    }

    /// <summary>Applies a folder edit. Returns an error message, or null when it worked.</summary>
    public string? Edit(string action, IReadOnlyList<string> items, string destination, string name)
    {
        try
        {
            StashPlace();
            var tree = Index.Tree.Apply(action, items, destination, name);
            // Playlists go where their folder went, and end with it.
            var playlists = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var (folder, place) in Playlists)
            {
                if (VirtualLibrary.Relocate(folder, action, items, destination, name) is { } moved) playlists[moved] = place;
            }
            Db.SaveTree(tree);
            Db.SavePlaylists(playlists);
        }
        catch (LibraryException e)
        {
            return e.Message;
        }
        ReloadLibrary();
        SaveQueue();
        return null;
    }

    // ---- playlists -------------------------------------------------------------------------------------

    public bool IsPlaylist(string folder) => Playlists.ContainsKey(folder);

    /// <summary>What a playlist would pick up with: "Now playing" or "Paused here", the saved song's title, or null when it starts from the top.</summary>
    public string? PlaylistStatus(string folder)
    {
        if (Queue.Source == folder && Current is not null && !Finished) return State == SongState.Playing ? "Now playing" : "Paused here";
        if (!Playlists.TryGetValue(folder, out var place) || PlayQueue.PlaceSong(place) is not { } song) return null;
        return Index.Track(VirtualLibrary.Join(folder, song)) is { } track ? "Resume at " + track.Title : null;
    }

    /// <summary>A playlist always plays everything in it; other folders follow Include subfolders.</summary>
    public bool DeepFor(string folder) => IncludeSubfolders || IsPlaylist(folder);

    /// <summary>Whether Play on this playlist would carry on from a saved place rather than start it.</summary>
    public bool HasPlace(string folder) =>
        Playlists.TryGetValue(folder, out var place) && place is not null && !Queue.IsQueued(folder, Queue.Deep);

    public void SetPlaylist(string folder, bool on)
    {
        if (folder.Length == 0 || !Index.IsFolder(folder)) return;
        Db.SetPlaylist(folder, on);
        Playlists = Db.LoadPlaylists();
        if (on && Queue.Source == folder) StashPlace();
        LibraryChanged?.Invoke();
        Changed?.Invoke();
    }

    /// <summary>Keeps the place in the playlist now playing, so going to another list and back picks it up again.</summary>
    private void StashPlace()
    {
        if (Queue.Source is not { } folder || !Playlists.ContainsKey(folder)) return;
        var place = Finished ? null : Queue.SavePlace((Ready ? Audio.Position : RestoreTime).TotalSeconds);
        if (Playlists[folder] == place) return;
        Playlists[folder] = place;
        Db.SavePlace(folder, place);
    }

    /// <summary>Starts a playlist at its saved place. False when it has none.</summary>
    private bool ResumePlaylist(string folder)
    {
        if (!Playlists.TryGetValue(folder, out var place) || place is null) return false;
        var seconds = Queue.RestorePlace(place, Index, folder);
        if (seconds is null) return false;
        Settings.Shuffle = Queue.Shuffle;
        SaveQueue();
        _ = LoadTrackAsync(Queue.Position, TimeSpan.FromSeconds(seconds.Value));
        return true;
    }

    // ---- state ----------------------------------------------------------------------------------

    public QueueEntry? Current => Queue.Current;
    public LibraryTrack? CurrentTrack => Current is { } c ? Index.Track(c.Path) : null;

    public SongState State =>
        Current is null ? SongState.None
        : Loading ? SongState.Loading
        : !Ready ? (LoadFailed ? SongState.Failed : SongState.Paused)
        : Audio.IsPlaying ? SongState.Playing : SongState.Paused;

    /// <summary>The album tag, or else the name of the folder the song is in.</summary>
    public string AlbumOf(string path) =>
        Index.Track(path)?.Album is { Length: > 0 } album ? album : VirtualLibrary.NameOf(VirtualLibrary.Parent(path));

    /// <summary>Whether the main button works the current song rather than starting what is on screen.</summary>
    public bool ControlsPlayer(string openFolder, bool searching, IReadOnlyCollection<string> visiblePaths)
    {
        var playing = Current;
        if (!searching) return Queue.CanResume(openFolder, DeepFor(openFolder), Finished);
        return playing is not null && !Finished && Queue.Source is null && visiblePaths.Contains(playing.Path);
    }

    // ---- starting playback ------------------------------------------------------------------------

    private void StartQueue(List<QueueEntry> items, string? source, bool deep, string? start = null)
    {
        StashPlace();
        var position = Queue.Start(items, source, deep, start);
        if (position < 0)
        {
            Say(deep ? "There are no songs here." : "There are no songs directly here. Include subfolders to play the ones below.", true);
            return;
        }
        _ = LoadTrackAsync(position);
    }

    /// <summary>random: true shuffles afresh, false plays in order, null leaves the shuffle setting alone.</summary>
    public void PlayFolder(string folder, bool? random, bool fromStart = false)
    {
        var deep = DeepFor(folder);
        if (random != true && !fromStart && Queue.CanResume(folder, deep, Finished))
        {
            ResumeIn(folder);
            return;
        }
        if (random != true && !fromStart && !Queue.IsQueued(folder, Queue.Deep))
        {
            StashPlace();
            if (ResumePlaylist(folder)) return;
        }
        if (fromStart && Playlists.ContainsKey(folder))
        {
            Playlists[folder] = null;
            Db.SavePlace(folder, null);
        }
        if (random is { } on) SetShuffle(on);
        if (fromStart && Queue.IsQueued(folder, deep)) _ = LoadTrackAsync(0);
        else StartQueue(PlayQueue.FolderQueue(Index, folder, deep), folder, deep);
    }

    /// <summary>Carries on with the current song, with the rest of this folder's songs around it.</summary>
    private void ResumeIn(string folder)
    {
        if (Queue.Source is null || !Queue.IsQueued(folder, DeepFor(folder)))
        {
            StashPlace();
            Queue.ResumeIn(Index, folder, DeepFor(folder));
            SaveQueue();
            SavePosition(true);
        }
        Resume();
    }

    public void PlayFrom(string path, string openFolder, string search, IReadOnlyList<string> visiblePaths)
    {
        if (Current?.Path == path)
        {
            if (Loading || !Ready || !Audio.IsPlaying) Resume();
            else Pause();
        }
        else if (search.Length > 0)
        {
            StartQueue(visiblePaths.Where(Index.HasTrack).Select(p => PlayQueue.Entry(Index.Track(p)!)).ToList(), null, false, path);
        }
        else
        {
            var deep = DeepFor(openFolder);
            var folder = deep && VirtualLibrary.Within(path, openFolder) ? openFolder : VirtualLibrary.Parent(path);
            var at = Queue.Items.FindIndex(i => i.Path == path);
            if (at > -1 && Queue.IsQueued(folder, deep)) _ = LoadTrackAsync(at);
            else StartQueue(PlayQueue.FolderQueue(Index, folder, deep, path), folder, deep, path);
        }
    }

    public void PlaySelected(IEnumerable<string> items)
    {
        var tracks = Topmost(items.ToList()).SelectMany(item => Index.IsFolder(item)
            ? Index.TracksUnder(item, IncludeSubfolders)
            : Index.Track(item) is { } t ? [t] : []).ToList();
        StartQueue(tracks.Select(PlayQueue.Entry).ToList(), null, false);
    }

    /// <summary>A selected folder already covers anything selected inside it.</summary>
    public List<string> Topmost(List<string> items) => items.Where(item =>
        !items.Any(other => other != item && Index.IsFolder(other) && VirtualLibrary.Within(item, other))).ToList();

    public IReadOnlyList<LibraryTrack> TracksOf(IEnumerable<string> items, bool deep) =>
        Topmost(items.ToList()).SelectMany(item => Index.IsFolder(item)
            ? Index.TracksUnder(item, deep)
            : Index.Track(item) is { } t ? [t] : []).DistinctBy(t => t.Hash).ToList();

    // ---- transport ----------------------------------------------------------------------------------

    public void Resume()
    {
        if (Loading) WantsPlayback = true;
        else if (!Ready) _ = LoadTrackAsync(Queue.Position, RestoreTime);
        else if (!Audio.IsPlaying)
        {
            Audio.Play();
            WantsPlayback = true;
            Changed?.Invoke();
        }
    }

    public void Pause()
    {
        Audio.Pause();
        WantsPlayback = false;
        SavePosition(true);
        Changed?.Invoke();
    }

    public void TogglePlay()
    {
        if (Current is null) return;
        if (State == SongState.Playing) Pause();
        else Resume();
    }

    public void Next() => _ = LoadTrackAsync(Queue.Around(Queue.Position + 1), TimeSpan.Zero, true, true);
    public void Previous() => _ = LoadTrackAsync(Queue.Around(Queue.Position - 1));
    public void PlayAt(int position) => _ = LoadTrackAsync(position);

    public void Seek(TimeSpan to)
    {
        if (Ready) Audio.Position = to;
        else RestoreTime = to;
        SavePosition(true);
    }

    public void SetShuffle(bool on)
    {
        Queue.SetShuffle(on, Index);
        Settings.Shuffle = on;
        SaveQueue();
        Changed?.Invoke();
    }

    public void SetLoop(bool on)
    {
        Queue.Loop = on;
        Settings.Loop = on;
        Changed?.Invoke();
    }

    public void SetVolume(double volume)
    {
        Audio.Volume = (float)volume;
        Settings.Volume = volume;
    }

    // ---- loading a song -----------------------------------------------------------------------------

    /// <param name="auto">The player moved on by itself, so a song that cannot load is skipped for a saved one.</param>
    private async Task LoadTrackAsync(int position, TimeSpan time = default, bool play = true, bool auto = false)
    {
        if (position < 0 || position >= Queue.Items.Count) return;
        _load?.Cancel();
        var load = _load = new CancellationTokenSource();
        Ready = false;
        LoadFailed = false;
        Loading = true;
        Audio.Stop();
        Queue.Position = position;
        RestoreTime = time;
        WantsPlayback = play;
        Finished = false;
        SaveQueue();
        SavePosition(true);
        Changed?.Invoke();

        var entry = Queue.Items[position];
        try
        {
            if (!Records.TryGetValue(entry.Hash, out var record)) throw new InvalidOperationException("This song is no longer in the library.");
            var mp3 = await _source.GetMp3Async(record, load.Token);
            if (load.IsCancellationRequested) return;
            Audio.Load(mp3, TimeSpan.Zero);
            if (time > TimeSpan.Zero)
            {
                Audio.Position = time > Audio.Duration - TimeSpan.FromMilliseconds(100)
                    ? Audio.Duration - TimeSpan.FromMilliseconds(100) : time;
            }
            Ready = true;
            Loading = false;
            if (Settings.KeepPlayed && !SavedHashes.Contains(entry.Hash)) SavedHashes = Db.CachedHashes();
            if (WantsPlayback) Audio.Play();
            Changed?.Invoke();
            UpdateStemNeeds();
        }
        catch when (load.IsCancellationRequested)
        {
            // Superseded by another song.
        }
        catch (Exception e)
        {
            Loading = false;
            LoadFailed = true;
            SavedHashes.Remove(entry.Hash);      // so a looping queue doesn't retry it forever
            Changed?.Invoke();
            var later = -1;
            if (auto)
            {
                for (var i = 1; i < Queue.Items.Count; i++)
                {
                    var at = Queue.Around(position + i);
                    if (at < Queue.Items.Count && at != position && SavedHashes.Contains(Queue.Items[at].Hash)) { later = at; break; }
                    if (!Queue.Loop && at >= Queue.Items.Count - 1) break;
                }
            }
            if (later > -1) _ = LoadTrackAsync(later, TimeSpan.Zero, play, true);
            else Say("Could not load this song: " + Friendly(e) + " Press its play button to try again.", true);
        }
    }

    private static string Friendly(Exception e) => e switch
    {
        ImmichException or Core.Age.AgeException or Core.Pmi.PmiException => e.Message,
        HttpRequestException => "Immich could not be reached.",
        _ => e.Message,
    };

    private void OnEnded()
    {
        if (Queue.CanGoNext)
        {
            Next();
            return;
        }
        Finished = true;
        WantsPlayback = false;
        SavePosition(true);
        Changed?.Invoke();
    }

    // ---- stems --------------------------------------------------------------------------------------

    /// <summary>The separation of the current song: what the controls should show.</summary>
    public (string State, string Message, IReadOnlyList<string> Stems, bool Loading) StemStatus()
    {
        var hash = Current?.Hash;
        if (hash is null) return ("none", "Play a song to split it into stems.", [], false);
        if (!Settings.StemsReady) return ("off", "Add the StemDeck address and turn on stem splitting in Settings.", [], false);
        var state = StemService.Get(hash);
        _stemNotes.TryGetValue(hash, out var note);
        if (_sending.Contains(hash)) return ("sending", "", [], false);
        return (state.State, note ?? state.Message, state.Stems, _loadingStems == hash);
    }

    public bool VisualizerOpen
    {
        get => _visualizerOpen;
        set
        {
            _visualizerOpen = value;
            UpdateStemNeeds();
        }
    }

    /// <summary>Sends the current song to StemDeck.</summary>
    public async Task SplitCurrentAsync()
    {
        if (Current is not { } entry || !Records.TryGetValue(entry.Hash, out var record) || !Settings.StemsReady) return;
        var hash = entry.Hash;
        _sending.Add(hash);
        _stemNotes.Remove(hash);
        Changed?.Invoke();
        try
        {
            await StemService.AdvanceAsync(hash, true, () => _source.GetMp3Async(record, CancellationToken.None));
        }
        catch (Exception e) when (e is StemException or ImmichException or HttpRequestException or Core.Age.AgeException or Core.Pmi.PmiException)
        {
            _stemNotes[hash] = e.Message;
            Say(e.Message, true);
        }
        finally
        {
            _sending.Remove(hash);
            Changed?.Invoke();
        }
    }

    /// <summary>Moves every separation in progress along, even after the player has gone to another song.</summary>
    private async Task PollStemsAsync()
    {
        if (_polling || !Settings.StemsReady) return;
        _polling = true;
        try
        {
            foreach (var hash in StemService.WorkingHashes())
            {
                if (_sending.Contains(hash)) continue;
                try
                {
                    var state = await StemService.AdvanceAsync(hash, false, () => throw new InvalidOperationException());
                    _stemNotes.Remove(hash);
                    if (state.State == StemStates.Done && hash == Current?.Hash) Say("The stems are ready.", false);
                }
                catch (StemException e)
                {
                    _stemNotes[hash] = e.Message;
                }
                catch (HttpRequestException)
                {
                    _stemNotes[hash] = "StemDeck could not be reached.";
                }
            }
        }
        finally
        {
            _polling = false;
            Changed?.Invoke();
            UpdateStemNeeds();
        }
    }

    /// <summary>Loads the song's stems when they are wanted (mixed, or watched by the visualizer), and lets go of them when not.</summary>
    public void UpdateStemNeeds()
    {
        if (!Ready || Current is not { } entry) return;
        var wanted = Settings.StemsReady && (Mixer.StemsOn || VisualizerOpen) && StemService.Get(entry.Hash).State == StemStates.Done;
        if (!wanted)
        {
            if (Audio.Stems.Loaded) Audio.DetachStems();
            return;
        }
        if (Audio.Stems.Hash == entry.Hash)
        {
            Audio.SetStemsAudible(Mixer.StemsOn);
            return;
        }
        if (_loadingStems == entry.Hash) return;
        _ = LoadStemsAsync(entry.Hash);
    }

    private async Task LoadStemsAsync(string hash)
    {
        _loadingStems = hash;
        Audio.DetachStems();
        Changed?.Invoke();
        var rate = Audio.SampleRate;
        var channels = Audio.Channels;
        try
        {
            var decoded = await Task.Run(() =>
            {
                var state = StemService.Get(hash);
                var result = new Dictionary<string, short[]>();
                foreach (var name in state.Stems)
                {
                    if (StemService.GetStem(hash, name) is not var (extension, audio)) throw new InvalidOperationException("A saved stem is missing.");
                    result[name] = StemDecoder.Decode(audio, extension, rate, channels);
                }
                return result;
            });
            if (Current?.Hash == hash && Ready && rate == Audio.SampleRate)
            {
                Audio.AttachStems(hash, decoded, Mixer.Stems, Mixer.StemsOn);
            }
        }
        catch (Exception e)
        {
            Say("Could not load the stems for this song: " + e.Message, true);
        }
        finally
        {
            if (_loadingStems == hash) _loadingStems = null;
            Changed?.Invoke();
            if (Current?.Hash != hash) UpdateStemNeeds();
        }
    }

    // ---- offline saving -----------------------------------------------------------------------------

    public async Task<(int Saved, int Failed)> SaveOfflineAsync(IReadOnlyList<LibraryTrack> tracks, IProgress<(int Done, int Total)>? progress,
        CancellationToken ct)
    {
        int saved = 0, failed = 0, done = 0;
        foreach (var track in tracks)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (Records.TryGetValue(track.Hash, out var record))
                {
                    await _source.SaveOfflineAsync(record, ct);
                    saved++;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failed++;
            }
            progress?.Report((++done, tracks.Count));
            SavedHashes = Db.CachedHashes();
            Changed?.Invoke();
        }
        return (saved, failed);
    }

    public void RemoveOffline(IEnumerable<string> hashes)
    {
        foreach (var hash in hashes) Db.RemoveCached(hash);
        RefreshSaved();
    }

    // ---- remembering where we were -------------------------------------------------------------------

    private void SaveQueue() => Settings.Queue = Queue.Save();

    public void SavePosition(bool force = false)
    {
        var playing = Current;
        if (playing is null || (!force && DateTime.UtcNow - _lastSaved < TimeSpan.FromSeconds(1))) return;
        _lastSaved = DateTime.UtcNow;
        StashPlace();
        Settings.Playback = JsonSerializer.Serialize(new Session(playing.Path, playing.Hash,
            (Ready ? Audio.Position : RestoreTime).TotalSeconds, Finished));
    }

    /// <summary>Called once the library is loaded: picks up the same song and position, paused.</summary>
    public void RestoreSession()
    {
        if (Settings.Queue is not { } json) return;
        Queue.Restore(json, Index);
        if (Queue.Items.Count == 0) return;
        try
        {
            if (Settings.Playback is { } saved && JsonSerializer.Deserialize<Session>(saved) is { } session)
            {
                var at = Queue.Items.FindIndex(i => i.Path == session.Path);
                if (at > -1)
                {
                    Queue.Position = at;
                    RestoreTime = TimeSpan.FromSeconds(Math.Max(0, session.Time));
                    Finished = session.Finished;
                }
            }
        }
        catch (JsonException)
        {
            // A damaged note just means starting from the top.
        }
        WantsPlayback = false;
        Changed?.Invoke();
    }

    private sealed record Session(string Path, string Hash, double Time, bool Finished);

    public void Dispose()
    {
        SavePosition(true);
        _load?.Cancel();
        Audio.Dispose();
    }
}
