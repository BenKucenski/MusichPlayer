using System.Text.RegularExpressions;
using Musich.Core.Data;
using Musich.Core.Immich;
using Musich.Core.Library;
using Musich.Core.Pmi;

namespace Musich.Core.Sync;

public sealed record SyncProgress(string Message, int Done, int Total);
public sealed record SyncResult(int Songs, int NewSongs, int Unreadable);

/// <summary>
/// Lists the owned music album, reads the manifest of each song we have not seen (only the start of
/// each PNG is downloaded), and files new songs into the default folders (see <see cref="LibraryLayout"/>).
/// With reset, every folder is thrown away first and the whole library is filed afresh.
/// </summary>
public static partial class LibrarySync
{
    [GeneratedRegex("^([0-9a-f]{64})\\.png$", RegexOptions.IgnoreCase)]
    private static partial Regex HashName();

    public static async Task<SyncResult> RunAsync(ImmichClient immich, MusichDb db, IProgress<SyncProgress>? progress = null, string albumName = "Music",
        bool reset = false, CancellationToken ct = default)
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
        db.SaveSources(wanted.DistinctBy(w => w.Hash).ToDictionary(w => w.Hash, w => LibraryLayout.ParseSources(w.Asset.Description)));
        var tracks = db.LoadTracks();
        var tree = reset ? new VirtualLibrary() : db.LoadTree();
        var filed = tree.Paths.Values.ToHashSet();
        // New songs are filed in the order Immich lists them, so the first spelling of a name found is the one kept.
        var order = wanted.Select(w => w.Hash).Distinct().ToList();
        var songs = order.Where(h => tracks.ContainsKey(h) && !filed.Contains(h)).Select(h => tracks[h]).ToList();
        if (songs.Count > 0 || tree.Paths.Count == 0)
        {
            tree = LibraryLayout.Fill(tree, songs, db.LoadSources());
        }
        if (reset) db.ClearPlaylists();
        db.SaveTree(tree);
        return new SyncResult(tracks.Count, songs.Count, unreadable);
    }
}
