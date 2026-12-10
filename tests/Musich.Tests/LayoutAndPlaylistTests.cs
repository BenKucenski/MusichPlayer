using Musich.Core.Data;
using Musich.Core.Library;
using Musich.Core.Playback;

namespace Musich.Tests;

public class LayoutAndPlaylistTests
{
    private static Dictionary<string, IReadOnlyList<string>> Sources(params (string Hash, string[] Paths)[] items) =>
        items.ToDictionary(i => i.Hash, i => (IReadOnlyList<string>)i.Paths);

    [Fact]
    public void ArtistAndAlbumNamesKeepTheFirstSpellingFound()
    {
        var songs = new[]
        {
            LibraryTests.Rec("h1", "One", 1) with { Artist = "Gaga", Album = "The Fame" },
            LibraryTests.Rec("h2", "Two", 2) with { Artist = "GaGa", Album = "THE FAME" },
            LibraryTests.Rec("h3", "Three", 1) with { Artist = "GAGA", Album = "Born" },
        };
        var tree = LibraryLayout.Fill(new VirtualLibrary(), songs, Sources());
        Assert.Equal("h1", tree.Paths["By Artist and Album/Gaga/The Fame/01 One.mp3"]);
        Assert.Equal("h2", tree.Paths["By Artist and Album/Gaga/The Fame/02 Two.mp3"]);
        Assert.Equal("h3", tree.Paths["By Artist and Album/Gaga/Born/01 Three.mp3"]);
        Assert.Contains("Imported", tree.Folders());

        // A later update keeps using the spelling already in the library.
        var later = LibraryLayout.Fill(tree, [LibraryTests.Rec("h4", "Four", 4) with { Artist = "gAgA", Album = "the fame" }], Sources());
        Assert.Equal("h4", later.Paths["By Artist and Album/Gaga/The Fame/04 Four.mp3"]);
    }

    [Fact]
    public void ImportedKeepsTheFoldersFromDiskWithoutCaseDuplicates()
    {
        var songs = new[] { LibraryTests.Rec("h1", "A"), LibraryTests.Rec("h2", "B"), LibraryTests.Rec("h3", "C") };
        var tree = LibraryLayout.Fill(new VirtualLibrary(), songs, Sources(
            ("h1", ["Rock/80s/a.mp3", "Favorites/a.mp3"]),
            ("h2", ["rock/80S/b.mp3"]),
            ("h3", ["Rock/80s/A.mp3"])));   // same name as h1's file, different song
        Assert.Equal("h1", tree.Paths["Imported/Rock/80s/a.mp3"]);
        Assert.Equal("h1", tree.Paths["Imported/Favorites/a.mp3"]);
        Assert.Equal("h2", tree.Paths["Imported/Rock/80s/b.mp3"]);
        Assert.Equal("h3", tree.Paths["Imported/Rock/80s/A (2).mp3"]);
        Assert.DoesNotContain(tree.Folders(), f => f.StartsWith("Imported/rock", StringComparison.Ordinal));
    }

    [Fact]
    public void SourcePathsAreReadOnlyFromMusichDescriptionsAndMadeSafe()
    {
        Assert.Empty(LibraryLayout.ParseSources(null));
        Assert.Empty(LibraryLayout.ParseSources("A holiday photo"));
        Assert.Equal(["Rock/a.mp3", "Jazz/b_c.mp3"],
            LibraryLayout.ParseSources("musich-paths\r\nRock/a.mp3\n../../etc/passwd\n\\Jazz\\b:c.mp3\nrock/A.mp3\n\n"));
    }

    [Fact]
    public void DefaultFoldersComeFirstAndNamesIgnoreCase()
    {
        var tree = new VirtualLibrary(new Dictionary<string, string> { ["Imported/x.mp3"] = "h1" }, ["By Artist and Album", "Abba", "Zed"]);
        var index = new LibraryIndex(tree, new Dictionary<string, TrackRecord> { ["h1"] = LibraryTests.Rec("h1", "X") });
        Assert.Equal(["By Artist and Album", "Imported", "Abba", "Zed"], index.ChildFolders("").ToArray());

        Assert.Throws<LibraryException>(() => tree.Apply("create", [], "", "abba"));
        Assert.Throws<LibraryException>(() => tree.Apply("rename", ["Zed"], "", "ABBA"));
        var renamed = tree.Apply("rename", ["Abba"], "", "ABBA");   // only the case changes
        Assert.Contains("ABBA", renamed.Folders());
        Assert.DoesNotContain("Abba", renamed.Folders());
    }

    [Fact]
    public void PlaylistsFollowTheirFolder()
    {
        Assert.Equal("Lists/Party", VirtualLibrary.Relocate("Lists/Party", "move", ["Lists"], "", ""));
        Assert.Equal("Fun/Party", VirtualLibrary.Relocate("Lists/Party", "rename", ["Lists"], "", "Fun"));
        Assert.Equal("Other/Lists/Party", VirtualLibrary.Relocate("Lists/Party", "move", ["Lists"], "Other", ""));
        Assert.Null(VirtualLibrary.Relocate("Lists/Party", "delete", ["Lists"], "", ""));
        Assert.Equal("Lists/Party", VirtualLibrary.Relocate("Lists/Party", "copy", ["Lists"], "Other", ""));
        Assert.Equal("Listsx", VirtualLibrary.Relocate("Listsx", "delete", ["Lists"], "", ""));
    }

    [Fact]
    public void APlaylistPicksUpWhereItWasLeftAfterBeingRenamed()
    {
        var records = new Dictionary<string, TrackRecord>
        {
            ["h1"] = LibraryTests.Rec("h1", "One", 1), ["h2"] = LibraryTests.Rec("h2", "Two", 2),
            ["h3"] = LibraryTests.Rec("h3", "Three", 3), ["h4"] = LibraryTests.Rec("h4", "Four", 4),
        };
        var tree = new VirtualLibrary(new Dictionary<string, string>
        {
            ["Party/1.mp3"] = "h1", ["Party/2.mp3"] = "h2", ["Party/3.mp3"] = "h3",
        });
        var index = new LibraryIndex(tree, records);
        var queue = new PlayQueue(new Random(1));
        queue.Start(PlayQueue.FolderQueue(index, "Party", false), "Party", false);
        queue.Position = 1;
        var place = queue.SavePlace(42.5);
        Assert.NotNull(place);

        // Another list plays in between.
        queue.Start(PlayQueue.FolderQueue(index, "Party", false), null, false);

        // The playlist is renamed and gains a song; its place still works.
        var moved = tree.Apply("rename", ["Party"], "", "Dance");
        moved.Paths["Dance/4.mp3"] = "h4";
        var after = new LibraryIndex(moved, records);
        var fresh = new PlayQueue();
        Assert.Equal(42.5, fresh.RestorePlace(place, after, "Dance"));
        Assert.Equal("Dance/2.mp3", fresh.Current!.Path);
        Assert.Equal("Dance", fresh.Source);
        Assert.Equal(["Dance/1.mp3", "Dance/2.mp3", "Dance/3.mp3", "Dance/4.mp3"], fresh.Items.Select(i => i.Path).ToArray());

        // A place whose song is gone is not used.
        var gone = moved.Clone();
        gone.Paths.Remove("Dance/2.mp3");
        Assert.Null(new PlayQueue().RestorePlace(place, new LibraryIndex(gone, records), "Dance"));
        Assert.Null(new PlayQueue().RestorePlace("not json", after, "Dance"));
    }

    [Fact]
    public void PlaylistsAreStoredWithTheirPlace()
    {
        using var db = new MusichDb(":memory:");
        db.SetPlaylist("Party", true);
        Assert.Null(db.LoadPlaylists()["Party"]);
        db.SavePlace("Party", "{}");
        Assert.Equal("{}", db.LoadPlaylists()["Party"]);
        db.SavePlaylists(new Dictionary<string, string?> { ["Dance"] = "{}" });
        Assert.Equal(["Dance"], db.LoadPlaylists().Keys.ToArray());
        db.SetPlaylist("Dance", false);
        Assert.Empty(db.LoadPlaylists());
    }
}
