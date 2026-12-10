namespace Musich.Core.Library;

/// <summary>A read-only view of the library built for browsing and playlists (the web app's index()).</summary>
public sealed class LibraryIndex
{
    private readonly Dictionary<string, List<string>> _children = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<LibraryTrack>> _tracksIn = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LibraryTrack> _trackAt = new(StringComparer.Ordinal);

    public LibraryIndex(VirtualLibrary tree, IReadOnlyDictionary<string, TrackRecord> records)
    {
        Tree = tree;
        Folders = tree.Folders();
        foreach (var folder in Folders)
        {
            _children[folder] = [];
            _tracksIn[folder] = [];
        }
        foreach (var folder in Folders.Where(f => f.Length > 0)) _children[VirtualLibrary.Parent(folder)].Add(folder);
        // The default folders lead the top level; everything else is by name.
        foreach (var kids in _children.Values)
        {
            kids.Sort((a, b) =>
            {
                var c = LibraryLayout.Rank(a).CompareTo(LibraryLayout.Rank(b));
                return c != 0 ? c : NaturalComparer.Instance.Compare(VirtualLibrary.NameOf(a), VirtualLibrary.NameOf(b));
            });
        }

        var tracks = new List<LibraryTrack>();
        foreach (var (path, hash) in tree.Paths)
        {
            if (!records.TryGetValue(hash, out var r)) continue;
            tracks.Add(new LibraryTrack(
                path, hash,
                string.IsNullOrEmpty(r.Title) ? VirtualLibrary.NameOf(path) : r.Title,
                r.Artist, r.Album, (int)Math.Round(r.DurationMs / 1000.0),
                Math.Max(1, r.Disc), r.Number));
        }
        // Album order within a folder: disc, track number (unnumbered last), then filename.
        tracks.Sort((a, b) =>
        {
            var c = a.Disc.CompareTo(b.Disc);
            if (c != 0) return c;
            c = (a.Number == 0 ? int.MaxValue : a.Number).CompareTo(b.Number == 0 ? int.MaxValue : b.Number);
            return c != 0 ? c : NaturalComparer.Instance.Compare(a.Path, b.Path);
        });
        foreach (var track in tracks)
        {
            _tracksIn[VirtualLibrary.Parent(track.Path)].Add(track);
            _trackAt[track.Path] = track;
        }
        All = tracks;
    }

    public VirtualLibrary Tree { get; }
    public IReadOnlyList<string> Folders { get; }
    public IReadOnlyList<LibraryTrack> All { get; }

    public bool IsFolder(string path) => _children.ContainsKey(path);
    public IReadOnlyList<string> ChildFolders(string folder) => _children.TryGetValue(folder, out var c) ? c : [];
    public IReadOnlyList<LibraryTrack> TracksIn(string folder) => _tracksIn.TryGetValue(folder, out var t) ? t : [];
    public LibraryTrack? Track(string path) => _trackAt.GetValueOrDefault(path);
    public bool HasTrack(string path) => _trackAt.ContainsKey(path);

    /// <summary>A folder's songs in list order: each subfolder's when included, then its own.</summary>
    public IReadOnlyList<LibraryTrack> TracksUnder(string folder, bool deep)
    {
        var own = TracksIn(folder);
        if (!deep) return [.. own];
        return [.. ChildFolders(folder).SelectMany(c => TracksUnder(c, true)), .. own];
    }

    public IEnumerable<string> FoldersUnder(string folder) =>
        ChildFolders(folder).SelectMany(c => new[] { c }.Concat(FoldersUnder(c)));

    public IEnumerable<LibraryTrack> Search(string text)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return All.Where(t =>
        {
            var haystack = $"{t.Title} {t.Artist} {t.Album} {t.Path}";
            return words.All(w => haystack.Contains(w, StringComparison.CurrentCultureIgnoreCase));
        }).OrderBy(t => t.Path, NaturalComparer.Instance);
    }
}
