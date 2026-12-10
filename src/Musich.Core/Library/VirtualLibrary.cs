namespace Musich.Core.Library;

/// <summary>
/// The virtual folder tree: song paths pointing at content hashes, plus folders that were made on
/// purpose. Edits are all-or-nothing and never let the last copy of a song disappear.
/// This is a port of the web app's VirtualFolders rules.
/// </summary>
public sealed class VirtualLibrary
{
    public Dictionary<string, string> Paths { get; }
    public HashSet<string> Explicit { get; }

    public VirtualLibrary(IDictionary<string, string>? paths = null, IEnumerable<string>? explicitFolders = null)
    {
        Paths = new Dictionary<string, string>(paths ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        Explicit = new HashSet<string>(explicitFolders ?? [], StringComparer.Ordinal);
    }

    public VirtualLibrary Clone() => new(Paths, Explicit);

    public static string Parent(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? "" : path[..slash];
    }

    public static string NameOf(string path) => path[(Parent(path).Length + (path.Contains('/') ? 1 : 0))..];

    public static string Join(string folder, string name) => folder.Length == 0 ? name : folder + "/" + name;

    public static bool Within(string path, string folder) =>
        folder.Length == 0 || path.StartsWith(folder + "/", StringComparison.Ordinal);

    /// <summary>Every folder, including the root (""), the parents of songs and the ones made on purpose.</summary>
    public IReadOnlyList<string> Folders() => Derive(Paths.Keys, Explicit)
        .OrderBy(f => f, NaturalComparer.Instance).ToList();

    private static HashSet<string> Derive(IEnumerable<string> paths, IEnumerable<string> explicitFolders)
    {
        var folders = new HashSet<string>(StringComparer.Ordinal) { "" };
        foreach (var start in paths.Concat(explicitFolders.Select(f => f + "/.")))
        {
            var path = start;
            int slash;
            while ((slash = path.LastIndexOf('/')) >= 0)
            {
                path = path[..slash];
                if (!folders.Add(path)) break;
            }
        }
        return folders;
    }

    public static void CheckName(string name)
    {
        if (name.Length == 0 || name.Length > 200 || name is "." or ".."
            || name.Any(c => c is '/' or '\\' || c < ' '))
        {
            throw new LibraryException("Enter a valid folder name.");
        }
    }

    /// <summary>Applies one request, returning the new tree. The original is left alone if anything fails.</summary>
    public VirtualLibrary Apply(string action, IReadOnlyList<string> items, string destination, string name)
    {
        var folders = Folders().ToDictionary(f => f, _ => true, StringComparer.Ordinal);
        var paths = new Dictionary<string, string>(Paths, StringComparer.Ordinal);
        var explicitFolders = new HashSet<string>(Explicit, StringComparer.Ordinal);
        if (!folders.ContainsKey(destination)) throw new LibraryException("Choose an existing destination folder.");

        if (action == "create")
        {
            CheckName(name);
            var target = Join(destination, name);
            if (Clashes(target, folders.Keys, paths.Keys))
            {
                throw new LibraryException("That name is already used in this folder.");
            }
            folders[target] = true;
            explicitFolders.Add(target);
        }
        else if (action is not ("copy" or "move" or "rename" or "delete") || items.Count == 0)
        {
            throw new LibraryException("Choose a track or folder first.");
        }
        else
        {
            foreach (var source in items)
            {
                if (source.Length == 0 || (!paths.ContainsKey(source) && !folders.ContainsKey(source)))
                {
                    throw new LibraryException("An item is no longer in the library. Reload and try again.");
                }
                if (action == "delete")
                {
                    Remove(source, paths, folders, explicitFolders);
                }
                else if (action == "rename")
                {
                    CheckName(name);
                    if (!folders.ContainsKey(source) || items.Count != 1)
                    {
                        throw new LibraryException("Choose one folder to rename.");
                    }
                    var target = Join(Parent(source), name);
                    if (target != source)
                    {
                        if (!string.Equals(target, source, StringComparison.OrdinalIgnoreCase) && Clashes(target, folders.Keys, paths.Keys))
                        {
                            throw new LibraryException("That name is already used in this folder.");
                        }
                        Transfer(source, target, true, paths, folders, explicitFolders);
                    }
                }
                else
                {
                    var target = Join(destination, NameOf(source));
                    if (target != source) Transfer(source, target, action == "move", paths, folders, explicitFolders);
                }
            }
        }

        // A folder stays until it is moved or removed, even after its last track leaves.
        var derived = Derive(paths.Keys, explicitFolders);
        foreach (var path in folders.Keys.Where(f => !derived.Contains(f))) explicitFolders.Add(path);
        explicitFolders.Remove("");
        return new VirtualLibrary(paths, explicitFolders);
    }

    /// <summary>Names are told apart without regard to case: "Gaga" and "GaGa" are the same folder.</summary>
    private static bool Clashes(string target, IEnumerable<string> folders, IEnumerable<string> paths) =>
        folders.Concat(paths).Any(p => string.Equals(p, target, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Where a folder ends up after an edit: its new path, or null when the edit removed it.
    /// Used to keep per-folder settings (playlists) with their folder.
    /// </summary>
    public static string? Relocate(string folder, string action, IReadOnlyList<string> items, string destination, string name)
    {
        foreach (var source in items)
        {
            if (folder != source && !Within(folder, source)) continue;
            var target = action switch
            {
                "delete" => null,
                "rename" => Join(Parent(source), name),
                "move" => Join(destination, NameOf(source)),
                _ => source,
            };
            return target is null ? null : target + folder[source.Length..];
        }
        return folder;
    }

    private static (Dictionary<string, string> Tracks, HashSet<string> Folders) Contents(
        string source, Dictionary<string, string> paths, Dictionary<string, bool> folders)
    {
        if (!folders.ContainsKey(source))
        {
            return (new Dictionary<string, string> { [source] = paths[source] }, []);
        }
        return (
            paths.Where(p => Within(p.Key, source) && p.Key != source).ToDictionary(p => p.Key, p => p.Value),
            folders.Keys.Where(f => f == source || Within(f, source)).ToHashSet());
    }

    private static void Transfer(string source, string target, bool move, Dictionary<string, string> paths,
        Dictionary<string, bool> folders, HashSet<string> explicitFolders)
    {
        var isFolder = folders.ContainsKey(source);
        if (isFolder && target.StartsWith(source + "/", StringComparison.Ordinal))
        {
            throw new LibraryException("A folder cannot be put inside itself.");
        }
        if (!isFolder && folders.ContainsKey(target))
        {
            throw new LibraryException("A folder already uses the name " + NameOf(target) + ".");
        }
        var (moving, movingFolders) = Contents(source, paths, folders);
        foreach (var path in movingFolders)
        {
            var created = target + path[source.Length..];
            if (paths.ContainsKey(created))
            {
                throw new LibraryException("A track already uses the destination folder name.");
            }
            folders[created] = true;
            explicitFolders.Add(created);
        }
        foreach (var (path, hash) in moving)
        {
            var created = target + path[source.Length..];
            if (folders.ContainsKey(created) || (paths.TryGetValue(created, out var existing) && existing != hash))
            {
                throw new LibraryException("A different item is already named " + NameOf(created) + " there.");
            }
            paths[created] = hash;
        }
        if (move)
        {
            foreach (var path in moving.Keys) paths.Remove(path);
            foreach (var path in movingFolders)
            {
                folders.Remove(path);
                explicitFolders.Remove(path);
            }
        }
    }

    /// <summary>Only extra copies can be removed, so a song never drops out of the library.</summary>
    private static void Remove(string source, Dictionary<string, string> paths,
        Dictionary<string, bool> folders, HashSet<string> explicitFolders)
    {
        var (removing, removingFolders) = Contents(source, paths, folders);
        var remaining = paths.Where(p => !removing.ContainsKey(p.Key)).ToDictionary(p => p.Key, p => p.Value);
        var keptHashes = remaining.Values.ToHashSet();
        var only = removing.Values.Where(h => !keptHashes.Contains(h)).ToList();
        if (only.Count > 0)
        {
            throw new LibraryException(folders.ContainsKey(source)
                ? $"{NameOf(source)} holds songs that are nowhere else ({only.Count}). Move them out first."
                : $"{NameOf(source)} is the only copy of that song. Move it instead.");
        }
        paths.Clear();
        foreach (var (k, v) in remaining) paths[k] = v;
        foreach (var path in removingFolders)
        {
            folders.Remove(path);
            explicitFolders.Remove(path);
        }
    }
}
