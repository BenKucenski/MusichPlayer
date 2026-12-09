using System.Text.RegularExpressions;
using Musich.Core.Data;
using Musich.Core.Immich;
using Musich.Core.Library;
using Musich.Core.Pmi;

namespace Musich.Core.Sync;

public sealed record SyncProgress(string Message, int Done, int Total);
public sealed record SyncResult(int Songs, int NewSongs, int Unreadable);

/// <summary>
/// Lists the owned "Music" album, reads the manifest of each song we have not seen (only the start of
/// each PNG is downloaded), and files new songs under Artist/Album until the user moves them.
/// </summary>
public static partial class LibrarySync
{
    [GeneratedRegex("^([0-9a-f]{64})\\.png$", RegexOptions.IgnoreCase)]
    private static partial Regex HashName();

    public static async Task<SyncResult> RunAsync(ImmichClient immich, MusichDb db, IProgress<SyncProgress>? progress = null, string albumName = "Music",
        CancellationToken ct = default)
    {
        progress?.Report(new SyncProgress("Connecting to Immich…", 0, 0));
        var (owner, _) = await immich.GetMeAsync(ct);
        var album = await immich.FindAlbumAsync(owner, albumName, ct)
            ?? throw new ImmichException($"There is no Immich album called {albumName} that you own. Import your music first, or choose the right album in Settings.");
        var assets = await immich.GetAlbumAssetsAsync(album, ct);
        if (assets.Count == 0)
        {
            throw new ImmichException($"The album {albumName} is empty, or Immich would not list its photos. The API key needs the asset.read permission as well as album.read.");
        }

        if (!assets.Any(a => HashName().IsMatch(a.FileName)))
        {
            throw new ImmichException($"The album {albumName} holds {assets.Count} items, but none are Musich songs (files named <sha256>.png). Is this the right album?");
        }

        var known = db.LoadTracks();
        var wanted = new List<(string Hash, ImmichAsset Asset)>();
        foreach (var asset in assets)
        {
            var match = HashName().Match(asset.FileName);
            if (match.Success) wanted.Add((match.Groups[1].Value.ToLowerInvariant(), asset));
        }

        // Songs the catalog knows but whose asset moved (re-uploaded) just need the new asset id.
        var fresh = new List<TrackRecord>();
        var todo = new List<(string Hash, ImmichAsset Asset)>();
        foreach (var (hash, asset) in wanted.DistinctBy(w => w.Hash))
        {
            if (known.TryGetValue(hash, out var existing))
            {
                if (existing.AssetId != asset.Id) fresh.Add(existing with { AssetId = asset.Id });
            }
            else
            {
                todo.Add((hash, asset));
            }
        }

        var done = 0;
        var unreadable = 0;
        using var gate = new SemaphoreSlim(4);
        var tasks = todo.Select(async item =>
        {
            await gate.WaitAsync(ct);
            try
            {
                await using var stream = await immich.OpenOriginalAsync(item.Asset.Id, ct);
                var manifest = await PmiPackage.ReadManifestAsync(stream, ct);
                lock (fresh)
                {
                    fresh.Add(new TrackRecord(item.Hash, item.Asset.Id, manifest.Title, manifest.Artist ?? "",
                        manifest.Album ?? "", manifest.DurationMs, manifest.Disc, manifest.Number,
                        manifest.PayloadSha256, manifest.AudioBytes));
                }
            }
            catch (Exception e) when (e is PmiException or ImmichException or IOException or HttpRequestException)
            {
                Interlocked.Increment(ref unreadable);
            }
            finally
            {
                gate.Release();
                progress?.Report(new SyncProgress("Reading song details…", Interlocked.Increment(ref done), todo.Count));
            }
        }).ToList();
        await Task.WhenAll(tasks);

        db.UpsertTracks(fresh);
        var tracks = db.LoadTracks();
        var tree = db.LoadTree();
        var filed = tree.Paths.Values.ToHashSet();
        var newSongs = 0;
        foreach (var track in tracks.Values.Where(t => !filed.Contains(t.Hash))
                     .OrderBy(t => t.Artist, NaturalComparer.Instance).ThenBy(t => t.Album, NaturalComparer.Instance)
                     .ThenBy(t => t.Disc).ThenBy(t => t.Number))
        {
            tree.Paths[DefaultPath(track, tree.Paths)] = track.Hash;
            newSongs++;
        }
        db.SaveTree(tree);
        return new SyncResult(tracks.Count, newSongs, unreadable);
    }

    /// <summary>Artist/Album/NN Title.mp3, made safe and unique.</summary>
    public static string DefaultPath(TrackRecord track, IReadOnlyDictionary<string, string> taken)
    {
        string Safe(string text, string fallback)
        {
            var cleaned = new string(text.Select(c => c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || c < ' ' ? '_' : c).ToArray())
                .Trim().TrimEnd('.');
            return cleaned.Length == 0 ? fallback : cleaned.Length > 120 ? cleaned[..120] : cleaned;
        }

        var folder = Safe(track.Artist, "Unknown artist") + "/" + Safe(track.Album, "Unknown album");
        var number = track.Number > 0 ? track.Number.ToString("00") + " " : "";
        var title = Safe(track.Title, track.Hash[..8]);
        var path = $"{folder}/{number}{title}.mp3";
        for (var n = 2; taken.ContainsKey(path); n++) path = $"{folder}/{number}{title} ({n}).mp3";
        return path;
    }
}
