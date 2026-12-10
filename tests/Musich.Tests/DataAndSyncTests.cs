using System.Net;
using System.Text;
using System.Text.Json;
using Musich.Core.Data;
using Musich.Core.Immich;
using Musich.Core.Library;
using Musich.Core.Playback;
using Musich.Core.Sync;

namespace Musich.Tests;

public class DataAndSyncTests
{
    [Fact]
    public void TreeAndTracksSurviveReopening()
    {
        var file = Path.Combine(Path.GetTempPath(), $"musich-{Guid.NewGuid():N}.db");
        try
        {
            using (var db = new MusichDb(file))
            {
                db.UpsertTracks([LibraryTests.Rec("h1", "One", 4)]);
                db.SaveTree(new VirtualLibrary(new Dictionary<string, string> { ["A/1.mp3"] = "h1" }, ["Empty"]));
            }
            using var again = new MusichDb(file);
            Assert.Equal("One", again.LoadTracks()["h1"].Title);
            var tree = again.LoadTree();
            Assert.Equal("h1", tree.Paths["A/1.mp3"]);
            Assert.Contains("Empty", tree.Explicit);
        }
        finally
        {
            foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(file) + "*")) File.Delete(f);
        }
    }

    [Fact]
    public void OfflineCacheStoresPurgesAndCounts()
    {
        using var db = new MusichDb(":memory:");
        db.PutCached("h1", [1, 2, 3]);
        db.PutCached("h2", [4]);
        Assert.Equal((2, 4L), db.CacheSize());
        Assert.Equal([1, 2, 3], db.GetCached("h1"));
        Assert.Equal(["h1", "h2"], db.CachedHashes().Order().ToArray());
        Assert.Equal(0, db.PurgeCachedOlderThan(30));
        Assert.Equal(2, db.PurgeCachedOlderThan(-1));
        Assert.Empty(db.CachedHashes());
    }

    [Fact]
    public void ASavedVisualizationIsNotReplacedByANote()
    {
        using var db = new MusichDb(":memory:");
        db.SetVisual(["h"], "tunnel", saved: true);
        db.SetVisual(["h"], "bars", saved: false);
        Assert.Equal(("tunnel", true), db.LoadVisuals()["h"]);
        db.SetVisual(["n"], "bars", saved: false);
        db.SetVisual(["n"], "scope", saved: false);
        Assert.Equal(("scope", false), db.LoadVisuals()["n"]);
        db.SetVisual(["h"], "", saved: false);
        Assert.False(db.LoadVisuals().ContainsKey("h"));
    }

    [Fact]
    public void SettingsKeepSecretsProtected()
    {
        using var db = new MusichDb(":memory:");
        var settings = new AppSettings(db) { Server = "https://x", ApiKey = "key-123", Identity = "AGE-SECRET-KEY-1ABC" };
        Assert.DoesNotContain("key-123", db.Get("secret.apikey"));
        Assert.Equal("key-123", settings.ApiKey);
        Assert.True(settings.IsConfigured);
        Assert.Equal(30, settings.KeepDays);
        Assert.True(settings.Loop);
        Assert.False(settings.Shuffle);
    }

    [Fact]
    public void ImportsTheWebAppsCatalog()
    {
        using var db = new MusichDb(":memory:");
        var json = JsonSerializer.Serialize(new
        {
            version = 1,
            server = "https://photos.example.com",
            tracks = new Dictionary<string, object>
            {
                ["h1"] = new { assetId = "11111111-1111-1111-1111-111111111111", metadata = new { title = "T", artist = "A", album = "Al", durationMs = 61000, tags = new { track = "2/9" } } },
            },
            paths = new Dictionary<string, string> { ["Rock/T.mp3"] = "h1", ["Copy/T.mp3"] = "h1", ["Gone/x.mp3"] = "unknown" },
            folders = new[] { "Empty" },
        });
        var result = CatalogImport.Import(db, json);
        Assert.Equal(new CatalogImport.Result(1, 2, 1), result);
        Assert.Equal(2, db.LoadTree().Paths.Count);
        Assert.Equal(2, db.LoadTracks()["h1"].Number);
        Assert.Throws<LibraryException>(() => CatalogImport.Import(db, "{}"));
    }

    [Fact]
    public void DefaultPathsAreSafeAndUnique()
    {
        var track = LibraryTests.Rec("abcdef0123", "What?/Is*This", 7) with { Artist = "AC/DC", Album = "" };
        var other = track with { Hash = "fedcba9876" };
        var tree = LibraryLayout.Fill(new VirtualLibrary(), [track, other], new Dictionary<string, IReadOnlyList<string>>());
        Assert.Equal("abcdef0123", tree.Paths["By Artist and Album/AC_DC/Unknown album/07 What__Is_This.mp3"]);
        Assert.Equal("fedcba9876", tree.Paths["By Artist and Album/AC_DC/Unknown album/07 What__Is_This (2).mp3"]);
    }

    [Fact]
    public async Task SyncRebuildsImportedFoldersFromImmichAndResetStartsOver()
    {
        var binary = TestPackages.AgeBinary();
        var identity = TestPackages.NewIdentity(out _);
        if (binary is null) return;   // needs the reference age to make payloads
        var originals = new Dictionary<string, byte[]>();
        var descriptions = new Dictionary<string, string>();
        foreach (var (title, artist, source) in new[] { ("One", "Gaga", "Pop/Gaga/One.mp3"), ("Two", "GaGa", "pop/gaga/Two.mp3"), ("Three", "Other", "") })
        {
            var mp3 = Encoding.ASCII.GetBytes(title + new string('x', 2000));
            var hash = TestPackages.Sha256(mp3);
            originals[hash] = TestPackages.Package(hash, TestPackages.AgeEncrypt(binary, identity.Recipient, mp3)!, title, artist, "Hits", "1/2");
            if (source.Length > 0) descriptions[hash] = "musich-paths\n" + source + (title == "One" ? "\nMixes/One.mp3" : "");
        }
        var handler = new FakeImmich(originals, modern: true, descriptions: descriptions);
        using var db = new MusichDb(":memory:");
        using var client = new ImmichClient("https://photos.example.com", "good-key", handler);

        Assert.Equal(3, (await LibrarySync.RunAsync(client, db)).NewSongs);
        var paths = db.LoadTree().Paths.Keys.Order(StringComparer.Ordinal).ToArray();
        Assert.Equal([
            "By Artist and Album/Gaga/Hits/01 One.mp3",
            "By Artist and Album/Gaga/Hits/01 Two.mp3",
            "By Artist and Album/Other/Hits/01 Three.mp3",
            "Imported/Mixes/One.mp3",
            "Imported/Pop/Gaga/One.mp3",
            "Imported/Pop/Gaga/Two.mp3",
        ], paths);
        var index = new LibraryIndex(db.LoadTree(), db.LoadTracks());
        Assert.Equal(["By Artist and Album", "Imported"], index.ChildFolders("").ToArray());

        // Folders and playlists the user made stay through an update, and go with a reset.
        db.SaveTree(index.Tree.Apply("create", [], "", "Road trip"));
        db.SetPlaylist("Road trip", true);
        Assert.Equal(0, (await LibrarySync.RunAsync(client, db)).NewSongs);
        Assert.Contains("Road trip", db.LoadTree().Folders());
        Assert.Equal(3, (await LibrarySync.RunAsync(client, db, reset: true)).NewSongs);
        Assert.DoesNotContain("Road trip", db.LoadTree().Folders());
        Assert.Empty(db.LoadPlaylists());
        Assert.Equal(6, db.LoadTree().Paths.Count);
    }

    // ---- a fake Immich ----------------------------------------------------------------------

    private const string Me = "00000000-0000-0000-0000-00000000000a";
    private const string Album = "00000000-0000-0000-0000-0000000000a1";

    private sealed class FakeImmich(Dictionary<string, byte[]> originals, string albumName = "Music", bool modern = false, int pageSize = 1000,
        Dictionary<string, string>? descriptions = null) : HttpMessageHandler
    {
        private object[] Assets() => originals.Keys
            .Select((h, i) => (object)new { id = AssetId(i), originalFileName = h + ".png", exifInfo = new { description = descriptions?.GetValueOrDefault(h) } })
            .Append(new { id = AssetId(99), originalFileName = "IMG_0001.jpg" }).ToArray();

        public List<string> Requests { get; } = [];
        public string? Key { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Key = request.Headers.GetValues("x-api-key").Single();
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add(path);
            HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            };
            if (Key != "good-key") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            if (path == "/api/users/me") return Task.FromResult(Json(new { id = Me, name = "Ben" }));
            if (path == "/api/albums")
            {
                return Task.FromResult(Json(new object[]
                {
                    new { id = "00000000-0000-0000-0000-0000000000b2", albumName = "Holiday", ownerId = Me },
                    new { id = Album, albumName, ownerId = Me },
                    new { id = "00000000-0000-0000-0000-0000000000b3", albumName = "Music", ownerId = "someone-else" },
                }));
            }
            if (modern && path == "/api/search/metadata")
            {
                using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync(ct).Result);
                var page = body.RootElement.GetProperty("page").GetInt32();
                Assert.Equal(Album, body.RootElement.GetProperty("albumIds")[0].GetString());
                var all = Assets();
                var items = all.Skip((page - 1) * pageSize).Take(pageSize).ToArray();
                var more = page * pageSize < all.Length;
                return Task.FromResult(Json(new { assets = new { items, total = items.Length, count = items.Length, nextPage = more ? (page + 1).ToString() : null } }));
            }
            if (modern && path == "/api/albums/" + Album)
            {
                return Task.FromResult(Json(new { id = Album, albumName, assetCount = originals.Count + 1 }));   // no asset list, as newer Immich
            }
            if (path == "/api/albums/" + Album)
            {
                return Task.FromResult(Json(new
                {
                    id = Album,
                    assets = Assets(),
                }));
            }
            const string prefix = "/api/assets/";
            if (path.StartsWith(prefix) && path.EndsWith("/original"))
            {
                var id = path[prefix.Length..^"/original".Length];
                var hash = originals.Keys.Where((_, i) => AssetId(i) == id).FirstOrDefault();
                if (hash is not null)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(originals[hash]) });
                }
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static string AssetId(int i) => $"00000000-0000-0000-0000-{i:D12}";

    [Fact]
    public async Task ConnectionTestAndBadKey()
    {
        using var good = new ImmichClient("https://photos.example.com/api/", "good-key", new FakeImmich([]));
        Assert.Equal("https://photos.example.com", good.Server);
        Assert.Equal("Ben", (await good.GetMeAsync()).Name);

        using var bad = new ImmichClient("https://photos.example.com", "nope", new FakeImmich([]));
        var error = await Assert.ThrowsAsync<ImmichException>(() => bad.GetMeAsync());
        Assert.Contains("API key", error.Message);
        Assert.Throws<ImmichException>(() => ImmichClient.NormalizeServer("not a url"));
    }

    [Fact]
    public async Task SyncFilesNewSongsAndPlaysThemBackDecrypted()
    {
        var binary = TestPackages.AgeBinary();
        var identity = TestPackages.NewIdentity(out var secret);
        byte[] mp3 = Encoding.ASCII.GetBytes("pretend this is an mp3 " + new string('x', 150_000));
        var hash = TestPackages.Sha256(mp3);
        var payload = binary is null ? null : TestPackages.AgeEncrypt(binary, identity.Recipient, mp3);
        if (payload is null) return;   // needs the reference age to make a payload

        var originals = new Dictionary<string, byte[]> { [hash] = TestPackages.Package(hash, payload, "Intro", "The Band", "First/Album", "1/10") };
        var handler = new FakeImmich(originals);
        using var db = new MusichDb(":memory:");
        var settings = new AppSettings(db) { Server = "https://photos.example.com", ApiKey = "good-key", Identity = secret };
        using var client = new ImmichClient(settings.Server, settings.ApiKey, handler);

        var result = await LibrarySync.RunAsync(client, db);
        Assert.Equal(new SyncResult(1, 1, 0), result);
        Assert.Equal("By Artist and Album/The Band/First_Album/01 Intro.mp3", db.LoadTree().Paths.Single().Key);

        // Syncing again finds nothing new and does not fetch the song again.
        var downloads = handler.Requests.Count(r => r.EndsWith("/original"));
        Assert.Equal(new SyncResult(1, 0, 0), await LibrarySync.RunAsync(client, db));
        Assert.Equal(downloads, handler.Requests.Count(r => r.EndsWith("/original")));

        var track = db.LoadTracks()[hash];
        var audio = new TrackAudio(db, settings, () => new ImmichClient(settings.Server, settings.ApiKey, handler));
        Assert.Equal(mp3, await audio.GetMp3Async(track));
        Assert.False(audio.IsSaved(hash));

        Assert.True(await audio.SaveOfflineAsync(track));
        Assert.True(audio.IsSaved(hash));
        Assert.NotEqual(mp3, db.GetCached(hash));    // the cache holds ciphertext, never the plain MP3

        // Offline: nothing can be fetched any more, yet the saved song still plays.
        var offline = new TrackAudio(db, settings, () => throw new InvalidOperationException("no network"));
        Assert.Equal(mp3, await offline.GetMp3Async(track));
    }

    [Fact]
    public async Task ASongWithTheWrongIdentityIsRefused()
    {
        var binary = TestPackages.AgeBinary();
        if (binary is null) return;
        var mine = TestPackages.NewIdentity(out _);
        TestPackages.NewIdentity(out var otherSecret);
        byte[] mp3 = [1, 2, 3, 4];
        var hash = TestPackages.Sha256(mp3);
        var handler = new FakeImmich(new() { [hash] = TestPackages.Package(hash, TestPackages.AgeEncrypt(binary, mine.Recipient, mp3)) });
        using var db = new MusichDb(":memory:");
        var settings = new AppSettings(db) { Server = "https://x.example.com", ApiKey = "good-key", Identity = otherSecret };
        using var client = new ImmichClient(settings.Server, settings.ApiKey, handler);
        await LibrarySync.RunAsync(client, db);
        var audio = new TrackAudio(db, settings, () => new ImmichClient(settings.Server, settings.ApiKey, handler));
        await Assert.ThrowsAnyAsync<Exception>(() => audio.GetMp3Async(db.LoadTracks()[hash]));
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(1)]      // forces several pages
    public async Task ListsAnAlbumWhoseDetailOmitsItsAssets(int pageSize)
    {
        var originals = new Dictionary<string, byte[]>
        {
            [new string('a', 64)] = [1], [new string('b', 64)] = [2], [new string('c', 64)] = [3],
        };
        using var client = new ImmichClient("https://x.example.com", "good-key", new FakeImmich(originals, modern: true, pageSize: pageSize));
        var assets = await client.GetAlbumAssetsAsync(Album);
        Assert.Equal(4, assets.Count);
        Assert.Equal(3, assets.Count(a => a.FileName.EndsWith(".png")));
    }

    [Fact]
    public async Task UsesTheChosenAlbumName()
    {
        using var client = new ImmichClient("https://x.example.com", "good-key", new FakeImmich([], albumName: "Tunes"));
        Assert.Null(await client.FindAlbumAsync(Me));                       // no "Music" album of mine
        Assert.Equal(Album, await client.FindAlbumAsync(Me, "Tunes"));
        Assert.Null(await client.FindAlbumAsync(Me, "tunes"));              // names match exactly
    }

    [Fact]
    public async Task SyncNamesTheAlbumItLookedFor()
    {
        using var db = new MusichDb(":memory:");
        using var client = new ImmichClient("https://x.example.com", "good-key", new FakeImmich([], albumName: "Tunes"));
        var error = await Assert.ThrowsAsync<ImmichException>(() => LibrarySync.RunAsync(client, db, albumName: "Mixes"));
        Assert.Contains("Mixes", error.Message);
    }

    [Fact]
    public async Task SyncRefusesAnAlbumWithoutMusichSongs()
    {
        using var db = new MusichDb(":memory:");
        using var client = new ImmichClient("https://x.example.com", "good-key", new FakeImmich([]));
        var error = await Assert.ThrowsAsync<ImmichException>(() => LibrarySync.RunAsync(client, db));
        Assert.Contains("none are Musich songs", error.Message);
    }

    [Fact]
    public async Task SyncExplainsAMissingAlbum()
    {
        using var db = new MusichDb(":memory:");
        using var client = new ImmichClient("https://x.example.com", "good-key", new FakeImmich([], albumName: "Photos"));
        var error = await Assert.ThrowsAsync<ImmichException>(() => LibrarySync.RunAsync(client, db));
        Assert.Contains("Music", error.Message);
    }
}
