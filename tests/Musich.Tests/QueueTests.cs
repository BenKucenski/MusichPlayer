using Musich.Core.Library;
using Musich.Core.Playback;

namespace Musich.Tests;

/// <summary>The same behaviour the web app's playback.test.js checks.</summary>
public class QueueTests
{
    // In list order: each folder's subfolders come before its own songs.
    private static readonly string[] Rock = ["Rock/Alpha/1.mp3", "Rock/Alpha/2.mp3", "Rock/Beta/3.mp3", "Rock/Beta/4.mp3", "Rock/5.mp3"];
    private static readonly string[] Songs = [.. Rock, "Jazz/6.mp3"];

    private static LibraryIndex Index(params string[] paths)
    {
        var records = paths.Select((p, i) => LibraryTests.Rec($"hash-{p}", Path.GetFileNameWithoutExtension(p), number: i + 1)).ToDictionary(r => r.Hash);
        return new LibraryIndex(new VirtualLibrary(paths.ToDictionary(p => p, p => $"hash-{p}")), records);
    }

    private static string[] Queued(PlayQueue q) => q.Items.Select(i => i.Path).ToArray();

    private static void PlayFolder(PlayQueue q, LibraryIndex index, string folder, bool deep) =>
        q.Start(PlayQueue.FolderQueue(index, folder, deep), folder, deep);

    [Fact]
    public void PlayQueuesTheFolderAndSubfoldersInListOrder()
    {
        var q = new PlayQueue();
        PlayFolder(q, Index(Songs), "Rock", true);
        Assert.Equal(Rock, Queued(q));
        Assert.Equal(Rock[0], q.Current!.Path);
    }

    [Fact]
    public void WithoutSubfoldersOnlyTheFoldersOwnSongsAreQueued()
    {
        var q = new PlayQueue();
        PlayFolder(q, Index(Songs), "Rock", false);
        Assert.Equal(["Rock/5.mp3"], Queued(q));
    }

    [Fact]
    public void ASongCopiedIntoTwoSubfoldersPlaysOnce()
    {
        var index = new LibraryIndex(
            new VirtualLibrary(new Dictionary<string, string> { ["Mix/A/same.mp3"] = "h", ["Mix/B/same.mp3"] = "h" }),
            new Dictionary<string, TrackRecord> { ["h"] = LibraryTests.Rec("h", "same") });
        var q = new PlayQueue();
        PlayFolder(q, index, "Mix", true);
        Assert.Single(q.Items);
    }

    [Fact]
    public void ASongStartedInsideASubfolderCarriesOnPastThatFolder()
    {
        var index = Index(Songs);
        var q = new PlayQueue();
        q.Start(PlayQueue.FolderQueue(index, "Rock", true, "Rock/Alpha/2.mp3"), "Rock", true, "Rock/Alpha/2.mp3");
        Assert.Equal(Rock, Queued(q));
        Assert.Equal("Rock/Alpha/2.mp3", q.Current!.Path);
        q.Position = q.Around(q.Position + 1);
        Assert.Equal("Rock/Beta/3.mp3", q.Current!.Path);
    }

    [Fact]
    public void LoopStartsTheListAgainAtTheEnd()
    {
        var q = new PlayQueue();
        PlayFolder(q, Index(Songs), "Rock", true);
        q.Position = 4;
        Assert.Equal(0, q.Around(q.Position + 1));
        Assert.Equal(4, q.Around(-1));
    }

    [Fact]
    public void WithLoopOffTheListStopsAtItsEnds()
    {
        var q = new PlayQueue { Loop = false };
        PlayFolder(q, Index(Songs), "Rock", true);
        q.Position = 4;
        Assert.False(q.CanGoNext);
        Assert.True(q.CanGoPrevious);
        q.Position = 0;
        Assert.False(q.CanGoPrevious);
    }

    [Fact]
    public void AShuffleHoldsEverySongOnceAndKeepsItsOrder()
    {
        var index = Index(Songs);
        var q = new PlayQueue(new Random(3));
        q.SetShuffle(true, index);
        PlayFolder(q, index, "Rock", true);
        Assert.Equal(Rock.Order().ToArray(), Queued(q).Order().ToArray());
        var order = Queued(q);
        var heard = new List<string> { q.Current!.Path };
        for (var i = 0; i < order.Length; i++)
        {
            q.Position = q.Around(q.Position + 1);
            heard.Add(q.Current!.Path);
        }
        Assert.Equal([.. order, order[0]], heard);
    }

    [Fact]
    public void TurningShuffleOffGoesBackToListOrderFromTheCurrentSong()
    {
        var index = Index(Songs);
        var q = new PlayQueue(new Random(5));
        q.SetShuffle(true, index);
        PlayFolder(q, index, "Rock", true);
        var playing = q.Current!.Path;
        q.SetShuffle(false, index);
        Assert.Equal(Rock, Queued(q));
        Assert.Equal(playing, q.Current!.Path);
    }

    [Fact]
    public void StartingASongWhenShufflingPutsItFirst()
    {
        var index = Index(Songs);
        var q = new PlayQueue(new Random(9));
        q.SetShuffle(true, index);
        q.Start(PlayQueue.FolderQueue(index, "Rock", true), "Rock", true, "Rock/Beta/4.mp3");
        Assert.Equal("Rock/Beta/4.mp3", q.Current!.Path);
        Assert.Equal(0, q.Position);
    }

    [Fact]
    public void ResumingInAParentFolderWidensThePlaylistWithoutRestartingTheSong()
    {
        var index = Index(Songs);
        var q = new PlayQueue();
        PlayFolder(q, index, "Rock/Beta", false);
        Assert.Equal(["Rock/Beta/3.mp3", "Rock/Beta/4.mp3"], Queued(q));
        Assert.True(q.CanResume("Rock", true, finished: false));
        q.ResumeIn(index, "Rock", true);
        Assert.Equal(Rock, Queued(q));
        Assert.Equal("Rock/Beta/3.mp3", q.Current!.Path);
    }

    [Fact]
    public void CanResumeOnlyForFoldersHoldingTheCurrentSong()
    {
        var q = new PlayQueue();
        PlayFolder(q, Index(Songs), "Rock", true);
        Assert.True(q.CanResume("Rock", true, false));
        Assert.False(q.CanResume("Jazz", true, false));
        Assert.False(q.CanResume("Rock", true, finished: true));
        Assert.False(q.CanResume("Rock", false, false));     // song 1 is not directly in Rock
    }

    [Fact]
    public void ASavedQueueComesBackWithItsOrderAndNewSongsGoOnTheEnd()
    {
        var index = Index(Songs);
        var q = new PlayQueue(new Random(1));
        q.SetShuffle(true, index);
        PlayFolder(q, index, "Rock", true);
        q.Position = 2;
        var order = Queued(q);

        var again = new PlayQueue();
        again.Restore(q.Save(), Index([.. Songs, "Rock/7.mp3"]));
        Assert.Equal([.. order, "Rock/7.mp3"], Queued(again));
        Assert.Equal(order[2], again.Current!.Path);
        Assert.True(again.Shuffle);
    }

    [Fact]
    public void RefreshDropsSongsThatLeftAndKeepsThePlayingOne()
    {
        var index = Index(Songs);
        var q = new PlayQueue();
        PlayFolder(q, index, "Rock", true);
        q.Position = 1;
        var fewer = Index("Rock/Alpha/2.mp3", "Rock/5.mp3", "Jazz/6.mp3");
        q.Refresh(fewer);
        Assert.Equal(["Rock/Alpha/2.mp3", "Rock/5.mp3"], Queued(q));
        Assert.Equal("Rock/Alpha/2.mp3", q.Current!.Path);
    }

    [Fact]
    public void NothingToPlayReturnsMinusOne()
    {
        Assert.Equal(-1, new PlayQueue().Start([], "x", false));
    }
}
