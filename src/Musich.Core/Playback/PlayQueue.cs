using System.Text.Json;
using Musich.Core.Library;

namespace Musich.Core.Playback;

public sealed record QueueEntry(string Path, string Hash);

/// <summary>
/// The playlist: which songs, in which order, and where we are. Behaves like the web player —
/// a shuffle keeps its order, Loop goes round, and a folder's Play carries on from the current song.
/// </summary>
public sealed class PlayQueue(Random? random = null)
{
    private readonly Random _random = random ?? Random.Shared;

    public List<QueueEntry> Items { get; private set; } = [];
    public int Position { get; set; }
    /// <summary>The folder this queue was made from, or null for a selection or a search.</summary>
    public string? Source { get; private set; }
    public bool Deep { get; private set; }
    public bool Shuffle { get; private set; }
    public bool Loop { get; set; } = true;

    public QueueEntry? Current => Position >= 0 && Position < Items.Count ? Items[Position] : null;

    public static QueueEntry Entry(LibraryTrack track) => new(track.Path, track.Hash);

    private List<T> Shuffled<T>(IEnumerable<T> items)
    {
        var result = items.ToList();
        for (var i = result.Count - 1; i > 0; i--)
        {
            var j = _random.Next(i + 1);
            (result[i], result[j]) = (result[j], result[i]);
        }
        return result;
    }

    /// <summary>A folder's songs in order. With subfolders, a song copied into several plays once.</summary>
    public static List<QueueEntry> FolderQueue(LibraryIndex index, string folder, bool deep, string? keep = null)
    {
        var seen = new Dictionary<string, QueueEntry>();
        var order = new List<string>();
        foreach (var track in index.TracksUnder(folder, deep))
        {
            var key = deep ? track.Hash : track.Path;
            if (!seen.ContainsKey(key)) order.Add(key);
            if (!seen.ContainsKey(key) || track.Path == keep) seen[key] = Entry(track);
        }
        return order.Select(k => seen[k]).ToList();
    }

    /// <summary>The order for a new queue; when shuffling, the song at <paramref name="start"/> goes first.</summary>
    private List<QueueEntry> Ordered(List<QueueEntry> items, string? start)
    {
        if (!Shuffle) return items;
        var first = items.FirstOrDefault(i => i.Path == start);
        var rest = Shuffled(items.Where(i => i != first));
        return first is null ? rest : [first, .. rest];
    }

    /// <summary>Starts a queue and returns the position to play, or -1 if there was nothing to play.</summary>
    public int Start(List<QueueEntry> items, string? source, bool deep, string? start = null)
    {
        if (items.Count == 0) return -1;
        Items = Ordered(items, start);
        Source = source;
        Deep = deep;
        Position = Math.Max(0, Items.FindIndex(i => i.Path == start));
        return Position;
    }

    public bool IsQueued(string folder, bool deep) => Source == folder && Deep == deep;

    /// <summary>Play carries on when the current song is one this folder would play.</summary>
    public bool CanResume(string folder, bool deep, bool finished) =>
        Current is { } playing && !finished
        && (deep ? VirtualLibrary.Within(playing.Path, folder) : VirtualLibrary.Parent(playing.Path) == folder);

    /// <summary>Carries on with the current song, with the rest of this folder's songs around it.</summary>
    public void ResumeIn(LibraryIndex index, string folder, bool deep)
    {
        var playing = Current!;
        if (Source is not null && IsQueued(folder, deep)) return;
        var items = Ordered(FolderQueue(index, folder, deep, playing.Path), playing.Path);
        var position = items.FindIndex(i => i.Path == playing.Path);
        if (position < 0)
        {
            items.Insert(0, playing);
            position = 0;
        }
        items[position] = playing;
        Items = items;
        Position = position;
        Source = folder;
        Deep = deep;
    }

    public void SetShuffle(bool on, LibraryIndex index)
    {
        var changed = on != Shuffle;
        Shuffle = on;
        var playing = Current;
        if (!changed || playing is null) return;
        if (on)
        {
            Items = Ordered(Items, playing.Path);
        }
        else
        {
            var order = new Dictionary<string, int>();
            var n = 0;
            foreach (var t in index.TracksUnder("", true)) order[t.Path] = n++;
            if (Source is not null)
            {
                n = 0;
                foreach (var t in index.TracksUnder(Source, Deep)) order[t.Path] = n++;
            }
            Items = Items.OrderBy(i => order.GetValueOrDefault(i.Path, int.MaxValue)).ToList();
        }
        Position = Items.FindIndex(i => i.Path == playing.Path);
    }

    /// <summary>Rebuilds the queue after the library or the subfolder choice changes; the current song plays on.</summary>
    public void Refresh(LibraryIndex index)
    {
        var playing = Current;
        if (playing is null) return;
        if (Source is not null && index.IsFolder(Source))
        {
            var fresh = FolderQueue(index, Source, Deep, playing.Path).ToDictionary(i => i.Path);
            if (Shuffle)
            {
                var kept = Items.Where(i => fresh.Remove(i.Path) || i == playing).ToList();
                Items = [.. kept, .. Shuffled(fresh.Values)];
            }
            else
            {
                var items = fresh.Values.ToList();
                var at = items.FindIndex(i => i.Path == playing.Path);
                if (at < 0) items.Insert(Math.Min(Position, items.Count), playing);
                else items[at] = playing;
                Items = items;
            }
        }
        else
        {
            Source = null;
            Items = Items.Where(i => i == playing || index.HasTrack(i.Path)).ToList();
        }
        Position = Items.IndexOf(playing);
    }

    /// <summary>With Loop on the queue goes round and round; otherwise it stops at its ends.</summary>
    public int Around(int position) =>
        Loop && Items.Count > 0 ? (position + Items.Count) % Items.Count : position;

    public bool CanGoPrevious => Loop || Position > 0;
    public bool CanGoNext => Loop || Position < Items.Count - 1;

    // ---- keeping the queue across restarts -----------------------------------------------

    public string Save() => JsonSerializer.Serialize(new Saved(Source, Deep, Items.Select(i => i.Path).ToList(), Position, Shuffle));

    /// <summary>Restores a kept queue. Songs that are gone are dropped; songs added since go on the end.</summary>
    public void Restore(string json, LibraryIndex index)
    {
        Saved? saved;
        try { saved = JsonSerializer.Deserialize<Saved>(json); }
        catch (JsonException) { return; }
        if (saved is null) return;
        Shuffle = saved.Shuffle;
        Deep = saved.Deep;
        Source = saved.Source is not null && index.IsFolder(saved.Source) ? saved.Source : null;
        var kept = saved.Paths.Where(index.HasTrack).Select(p => Entry(index.Track(p)!)).ToList();
        if (Source is not null)
        {
            var known = kept.Select(k => k.Path).ToHashSet();
            kept.AddRange(FolderQueue(index, Source, Deep).Where(e => !known.Contains(e.Path)));
        }
        var currentPath = saved.Position >= 0 && saved.Position < saved.Paths.Count ? saved.Paths[saved.Position] : null;
        Items = kept;
        Position = Math.Max(0, kept.FindIndex(i => i.Path == currentPath));
    }

    private sealed record Saved(string? Source, bool Deep, List<string> Paths, int Position, bool Shuffle);

    // ---- playlists: a folder remembers its own place -------------------------------------------------

    /// <summary>
    /// This folder queue's place (order, song, seconds into it), with paths relative to the folder so the
    /// place survives the playlist being renamed or moved. Null when the queue is not a folder's.
    /// </summary>
    public string? SavePlace(double seconds)
    {
        if (Source is null || Current is null) return null;
        var prefix = Source.Length == 0 ? "" : Source + "/";
        var paths = Items.Select(i => i.Path).Where(p => p.StartsWith(prefix, StringComparison.Ordinal))
            .Select(p => p[prefix.Length..]).ToList();
        var current = Current.Path.StartsWith(prefix, StringComparison.Ordinal) ? Current.Path[prefix.Length..] : null;
        return JsonSerializer.Serialize(new Place(Deep, paths, current, Shuffle, Math.Max(0, seconds)));
    }

    /// <summary>
    /// Picks up a playlist where it was left: songs that are gone are dropped and new ones go on the end.
    /// Returns the seconds into the song to start at, or null when there is no usable place.
    /// </summary>
    public double? RestorePlace(string? json, LibraryIndex index, string folder)
    {
        if (json is null || !index.IsFolder(folder)) return null;
        Place? place;
        try { place = JsonSerializer.Deserialize<Place>(json); }
        catch (JsonException) { return null; }
        if (place?.Paths is null || place.Current is null) return null;
        var prefix = folder.Length == 0 ? "" : folder + "/";
        var kept = place.Paths.Select(p => prefix + p).Where(index.HasTrack).Distinct().Select(p => Entry(index.Track(p)!)).ToList();
        var position = kept.FindIndex(k => k.Path == prefix + place.Current);
        if (position < 0) return null;
        var known = kept.Select(k => k.Hash).Concat(kept.Select(k => k.Path)).ToHashSet();
        kept.AddRange(FolderQueue(index, folder, place.Deep).Where(e => !known.Contains(e.Path) && !(place.Deep && known.Contains(e.Hash))));
        Items = kept;
        Position = position;
        Source = folder;
        Deep = place.Deep;
        Shuffle = place.Shuffle;
        return place.Seconds;
    }

    /// <summary>The path (relative to its folder) of the song a saved place stopped on, or null.</summary>
    public static string? PlaceSong(string? json)
    {
        if (json is null) return null;
        try { return JsonSerializer.Deserialize<Place>(json)?.Current; }
        catch (JsonException) { return null; }
    }

    private sealed record Place(bool Deep, List<string> Paths, string? Current, bool Shuffle, double Seconds);
}
