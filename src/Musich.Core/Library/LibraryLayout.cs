namespace Musich.Core.Library;

/// <summary>
/// The default folders new songs are filed into: "By Artist and Album" (Artist/Album/NN Title.mp3) and
/// "Imported" (the folders the songs were in on disk, as the Musich importer recorded them in Immich).
/// Folder names match without regard to case, and the spelling seen first is kept: when "Gaga" is
/// already there, a song tagged "GaGa" goes into "Gaga".
/// </summary>
public sealed class LibraryLayout
{
    public const string ByArtist = "By Artist and Album";
    public const string Imported = "Imported";

    /// <summary>The first line of an Immich asset description that lists a song's original paths.</summary>
    public const string PathsMarker = "musich-paths";

    private readonly VirtualLibrary _tree;
    private readonly Dictionary<string, string> _folders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _songs = new(StringComparer.OrdinalIgnoreCase);

    private LibraryLayout(VirtualLibrary tree)
    {
        _tree = tree;
        foreach (var folder in tree.Folders()) _folders.TryAdd(folder, folder);
        foreach (var (path, hash) in tree.Paths) _songs.TryAdd(path, hash);
    }

    /// <summary>
    /// Files each song into the default folders and returns the new tree. Songs are placed in the order given,
    /// so that order decides which spelling of a name wins.
    /// </summary>
    public static VirtualLibrary Fill(VirtualLibrary tree, IEnumerable<TrackRecord> songs,
        IReadOnlyDictionary<string, IReadOnlyList<string>> sources)
    {
        var layout = new LibraryLayout(tree.Clone());
        layout.Folder(ByArtist);
        layout.Folder(Imported);
        foreach (var song in songs)
        {
            layout.Add(ByArtistPath(song), song.Hash);
            foreach (var source in sources.GetValueOrDefault(song.Hash) ?? []) layout.Add(VirtualLibrary.Join(Imported, source), song.Hash);
        }
        return layout._tree;
    }

    /// <summary>The paths in an asset description written by the Musich importer, made safe; empty if there are none.</summary>
    public static IReadOnlyList<string> ParseSources(string? description)
    {
        if (string.IsNullOrEmpty(description)) return [];
        var lines = description.Replace("\r", "").Split('\n');
        if (lines[0].Trim() != PathsMarker) return [];
        var paths = new List<string>();
        foreach (var line in lines.Skip(1))
        {
            var parts = line.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(p => p != ".").Select(p => Safe(p, "")).ToList();
            if (parts.Count == 0 || parts.Any(p => p.Length == 0 || p == "..")) continue;
            var path = string.Join('/', parts);
            if (!paths.Contains(path, StringComparer.OrdinalIgnoreCase)) paths.Add(path);
        }
        return paths;
    }

    public static string ByArtistPath(TrackRecord track)
    {
        var number = track.Number > 0 ? track.Number.ToString("00") + " " : "";
        return string.Join('/', ByArtist, Safe(track.Artist, "Unknown artist"), Safe(track.Album, "Unknown album"),
            $"{number}{Safe(track.Title, track.Hash[..Math.Min(8, track.Hash.Length)])}.mp3");
    }

    /// <summary>A name that is fine as one folder or file name.</summary>
    public static string Safe(string text, string fallback)
    {
        var cleaned = new string(text.Select(c => c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || c < ' ' ? '_' : c).ToArray())
            .Trim().TrimEnd('.').Trim();
        return cleaned.Length == 0 ? fallback : cleaned.Length > 120 ? cleaned[..120].Trim() : cleaned;
    }

    /// <summary>The folder with this path, spelled as it was first seen; made if it is new.</summary>
    private string Folder(string path)
    {
        if (_folders.TryGetValue(path, out var existing)) return existing;
        var parent = VirtualLibrary.Parent(path);
        var name = VirtualLibrary.NameOf(path);
        var actual = parent.Length == 0 ? name : VirtualLibrary.Join(Folder(parent), name);
        // A song already using this name means the folder needs another one.
        for (var n = 2; _songs.ContainsKey(actual); n++) actual = VirtualLibrary.Join(VirtualLibrary.Parent(actual), $"{name} ({n})");
        _folders[path] = actual;
        _folders.TryAdd(actual, actual);
        _tree.Explicit.Add(actual);
        return actual;
    }

    private void Add(string path, string hash)
    {
        var folder = Folder(VirtualLibrary.Parent(path));
        var name = VirtualLibrary.NameOf(path);
        var target = VirtualLibrary.Join(folder, name);
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var n = 2; ; n++)
        {
            if (_songs.TryGetValue(target, out var there) && there == hash) return; // already here
            if (!_songs.ContainsKey(target) && !_folders.ContainsKey(target)) break;
            target = VirtualLibrary.Join(folder, $"{stem} ({n}){extension}");
        }
        _songs[target] = hash;
        _tree.Paths[target] = hash;
    }

    /// <summary>The two default folders go first at the top of the library; everything else follows by name.</summary>
    public static int Rank(string path) => path switch
    {
        ByArtist => 0,
        Imported => 1,
        _ => 2,
    };
}
