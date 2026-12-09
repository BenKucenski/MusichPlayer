using Musich.Core.Pmi;

namespace Musich.Tests;

public class PmiTests
{
    private static readonly string Hash = new('a', 64);

    [Fact]
    public async Task ReadsTheManifestWithoutTheAudio()
    {
        var png = TestPackages.Package(Hash, [1, 2, 3], title: "Hello", track: "3/12");
        // Cut the stream off right after the manifest chunk to prove the audio is not needed.
        var manifestEnd = png.Length - (12 + 3) - 12;
        var manifest = await PmiPackage.ReadManifestAsync(new MemoryStream(png, 0, manifestEnd));
        Assert.Equal("Hello", manifest.Title);
        Assert.Equal("Artist", manifest.Artist);
        Assert.Equal(3, manifest.Number);
        Assert.Equal(1, manifest.Disc);
        Assert.Equal(183000, manifest.DurationMs);
    }

    [Fact]
    public async Task ReturnsTheVerifiedPayload()
    {
        byte[] payload = [9, 8, 7, 6];
        var (manifest, got) = await PmiPackage.ReadPayloadAsync(new MemoryStream(TestPackages.Package(Hash, payload)), Hash);
        Assert.Equal(payload, got);
        Assert.Equal(Hash, manifest.Sha256);
    }

    [Fact]
    public async Task RejectsADifferentTrack()
    {
        var png = TestPackages.Package(Hash, [1, 2, 3]);
        await Assert.ThrowsAsync<PmiException>(() => PmiPackage.ReadPayloadAsync(new MemoryStream(png), new string('b', 64)));
    }

    [Fact]
    public async Task RejectsAPayloadThatDoesNotMatchItsManifestHash()
    {
        var png = TestPackages.Package(Hash, [1, 2, 3], payloadHash: new string('0', 64));
        await Assert.ThrowsAsync<PmiException>(() => PmiPackage.ReadPayloadAsync(new MemoryStream(png), Hash));
    }

    [Fact]
    public async Task RejectsAChunkWithABadChecksum()
    {
        var png = TestPackages.Package(Hash, [1, 2, 3]);
        png[^20] ^= 0xff;   // inside the pmAd data
        await Assert.ThrowsAsync<PmiException>(() => PmiPackage.ReadPayloadAsync(new MemoryStream(png), Hash));
    }

    [Fact]
    public async Task RejectsANonPng()
    {
        await Assert.ThrowsAsync<PmiException>(() => PmiPackage.ReadManifestAsync(new MemoryStream(new byte[64])));
    }

    [Fact]
    public async Task RejectsATruncatedDownload()
    {
        var png = TestPackages.Package(Hash, [1, 2, 3]);
        await Assert.ThrowsAsync<PmiException>(() => PmiPackage.ReadPayloadAsync(new MemoryStream(png, 0, png.Length - 30), Hash));
    }
}
