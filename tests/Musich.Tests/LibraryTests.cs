using Musich.Core.Library;

namespace Musich.Tests;

public class LibraryTests
{
    private static VirtualLibrary Make(params (string Path, string Hash)[] songs) =>
        new(songs.ToDictionary(s => s.Path, s => s.Hash));

    [Fact]
    public void FoldersComeFromSongPathsAndExplicitFolders()
    {
        var tree = new VirtualLibrary(new Dictionary<string, string> { ["A/B/1.mp3"] = "h1" }, ["Empty/Deep"]);
        Assert.Equal(["", "A", "A/B", "Empty", "Empty/Deep"], tree.Folders());
    }

    [Fact]
    public void CreateAddsAFolderThatSurvivesEmpty()
    {
        var tree = Make(("A/1.mp3", "h1")).Apply("create", [], "A", "New");
        Assert.Contains("A/New", tree.Folders());
        Assert.Contains("A/New", tree.Explicit);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a/b")]
    [InlineData("..")]
    [InlineData("tab\t")]
    public void CreateRejectsBadNames(string name)
    {
        Assert.Throws<LibraryException>(() => Make(("A/1.mp3", "h1")).Apply("create", [], "", name));
    }

    [Fact]
    public void CreateRejectsADuplicate()
    {
        Assert.Throws<LibraryException>(() => Make(("A/1.mp3", "h1")).Apply("create", [], "", "A"));
    }

    [Fact]
    public void CopyKeepsTheOriginalAndMakesAnotherPath()
    {
        var tree = Make(("A/1.mp3", "h1"), ("B/2.mp3", "h2")).Apply("copy", ["A/1.mp3"], "B", "");
        Assert.Equal("h1", tree.Paths["B/1.mp3"]);
        Assert.Equal("h1", tree.Paths["A/1.mp3"]);
    }

    [Fact]
    public void MoveTakesTheSongOut()
    {
        var tree = Make(("A/1.mp3", "h1"), ("B/2.mp3", "h2")).Apply("move", ["A/1.mp3"], "B", "");
        Assert.False(tree.Paths.ContainsKey("A/1.mp3"));
        Assert.Equal("h1", tree.Paths["B/1.mp3"]);
        Assert.Contains("A", tree.Folders());      // an emptied folder stays
    }

    [Fact]
    public void MovingAFolderMovesEverythingInsideIt()
    {
        var tree = Make(("A/x/1.mp3", "h1"), ("A/2.mp3", "h2"), ("B/3.mp3", "h3")).Apply("move", ["A"], "B", "");
        Assert.Equal(["B/3.mp3", "B/A/2.mp3", "B/A/x/1.mp3"], tree.Paths.Keys.Order().ToArray());
        Assert.DoesNotContain("A", tree.Folders());
    }

    [Fact]
    public void AFolderCannotGoInsideItself()
    {
        Assert.Throws<LibraryException>(() => Make(("A/x/1.mp3", "h1")).Apply("move", ["A"], "A/x", ""));
    }

    [Fact]
    public void RenameChangesTheFolderAndItsSongs()
    {
        var tree = Make(("A/1.mp3", "h1")).Apply("rename", ["A"], "", "Z");
        Assert.Equal("h1", tree.Paths["Z/1.mp3"]);
        Assert.False(tree.Paths.ContainsKey("A/1.mp3"));
    }

    [Fact]
    public void RenameNeedsExactlyOneFolder()
    {
        Assert.Throws<LibraryException>(() => Make(("A/1.mp3", "h1")).Apply("rename", ["A/1.mp3"], "", "Z"));
    }

    [Fact]
    public void RemoveOnlyTakesAwayExtraCopies()
    {
        var both = Make(("A/1.mp3", "h1"), ("B/1.mp3", "h1"));
        var tree = both.Apply("delete", ["B/1.mp3"], "", "");
        Assert.Equal(["A/1.mp3"], tree.Paths.Keys.ToArray());
        var last = Assert.Throws<LibraryException>(() => tree.Apply("delete", ["A/1.mp3"], "", ""));
        Assert.Contains("only copy", last.Message);
        Assert.Throws<LibraryException>(() => tree.Apply("delete", ["A"], "", ""));
    }

    [Fact]
    public void ADifferentSongWithTheSameNameBlocksACopy()
    {
        Assert.Throws<LibraryException>(() =>
            Make(("A/1.mp3", "h1"), ("B/1.mp3", "h2")).Apply("copy", ["A/1.mp3"], "B", ""));
    }

    [Fact]
    public void AFailedEditChangesNothing()
    {
        var tree = Make(("A/1.mp3", "h1"), ("A/2.mp3", "h2"), ("B/2.mp3", "other"));
        Assert.Throws<LibraryException>(() => tree.Apply("copy", ["A/1.mp3", "A/2.mp3"], "B", ""));
        Assert.Equal(3, tree.Paths.Count);
        Assert.False(tree.Paths.ContainsKey("B/1.mp3"));
    }

    [Fact]
    public void NaturalOrderPutsTrack2BeforeTrack10()
    {
        var names = new[] { "Track 10", "track 2", "Track 1" }.Order(NaturalComparer.Instance).ToArray();
        Assert.Equal(["Track 1", "track 2", "Track 10"], names);
    }

    [Fact]
    public void TracksAreInAlbumOrderWithinAFolder()
    {
        var records = new[]
        {
            Rec("h1", "Beta", number: 2), Rec("h2", "Alpha", number: 1), Rec("h3", "Disc2", number: 1, disc: 2), Rec("h4", "Loose", number: 0),
        }.ToDictionary(r => r.Hash);
        var tree = new VirtualLibrary(new Dictionary<string, string>
        {
            ["X/b.mp3"] = "h1", ["X/a.mp3"] = "h2", ["X/c.mp3"] = "h3", ["X/d.mp3"] = "h4",
        });
        var index = new LibraryIndex(tree, records);
        Assert.Equal(["Alpha", "Beta", "Loose", "Disc2"], index.TracksIn("X").Select(t => t.Title).ToArray());
    }

    internal static TrackRecord Rec(string hash, string title, int number = 0, int disc = 1) =>
        new(hash, "00000000-0000-0000-0000-000000000000", title, "Artist", "Album", 60000, disc, number, null, 1);
}
