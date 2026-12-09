using System.Security.Cryptography;
using Musich.Core.Age;

namespace Musich.Tests;

public class AgeTests
{
    [Fact]
    public void Bech32RoundTrips()
    {
        var data = RandomNumberGenerator.GetBytes(32);
        var (hrp, back) = Bech32.Decode(Bech32.Encode("age", data));
        Assert.Equal("age", hrp);
        Assert.Equal(data, back);
    }

    [Fact]
    public void Bech32RejectsDamage()
    {
        var text = Bech32.Encode("age", new byte[32]);
        var damaged = text[..^1] + (text[^1] == 'q' ? 'p' : 'q');
        Assert.Throws<FormatException>(() => Bech32.Decode(damaged));
    }

    [Fact]
    public void ParsesAnIdentityFileWithComments()
    {
        TestPackages.NewIdentity(out var secret);
        var identities = AgeIdentity.Parse($"# created: today\n# public key: age1xyz\n{secret}\n");
        Assert.Single(identities);
        Assert.StartsWith("age1", identities[0].Recipient);
    }

    [Fact]
    public void RejectsIdentitiesItCannotHandle()
    {
        Assert.Throws<AgeException>(() => AgeIdentity.Parse("-----BEGIN OPENSSH PRIVATE KEY-----"));
        Assert.Throws<AgeException>(() => AgeIdentity.Parse("# only a comment"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(65536)]            // exactly one full chunk
    [InlineData(65537)]            // a full chunk and one byte
    [InlineData(200_000)]
    public void DecryptsWhatTheReferenceAgeEncrypted(int size)
    {
        var binary = TestPackages.AgeBinary();
        if (binary is null) return;     // the reference binary isn't installed here
        var identity = TestPackages.NewIdentity(out _);
        var plain = RandomNumberGenerator.GetBytes(size);
        var encrypted = TestPackages.AgeEncrypt(binary, identity.Recipient, plain);
        Assert.Equal(plain, identity.Decrypt(encrypted));
    }

    [Fact]
    public void WritesFixtureWhenAsked()
    {
        // MUSICH_WRITE_FIXTURE=<folder> refreshes the checked-in vector, made by the reference age.
        var folder = Environment.GetEnvironmentVariable("MUSICH_WRITE_FIXTURE");
        var binary = TestPackages.AgeBinary();
        if (folder is null || binary is null) return;
        var identity = TestPackages.NewIdentity(out var secret);
        var plain = new byte[150_000];
        new Random(7).NextBytes(plain);
        File.WriteAllText(Path.Combine(folder, "fixture.identity.txt"), "# throwaway test key\n" + secret + "\n");
        File.WriteAllBytes(Path.Combine(folder, "fixture.plain"), plain);
        File.WriteAllBytes(Path.Combine(folder, "fixture.age"), TestPackages.AgeEncrypt(binary, identity.Recipient, plain));
    }

    [Fact]
    public void DecryptsTheCheckedInReferenceVector()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "testdata");
        var identities = AgeIdentity.Parse(File.ReadAllText(Path.Combine(folder, "fixture.identity.txt")));
        var decrypted = AgeIdentity.Decrypt(identities, File.ReadAllBytes(Path.Combine(folder, "fixture.age")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(folder, "fixture.plain")), decrypted);
    }

    [Fact]
    public void WrongIdentityFails()
    {
        var binary = TestPackages.AgeBinary();
        if (binary is null) return;
        var mine = TestPackages.NewIdentity(out _);
        var other = TestPackages.NewIdentity(out _);
        var encrypted = TestPackages.AgeEncrypt(binary, mine.Recipient, [1, 2, 3]);
        Assert.Throws<AgeException>(() => other.Decrypt(encrypted));
    }

    [Fact]
    public void TamperingIsDetected()
    {
        var binary = TestPackages.AgeBinary();
        if (binary is null) return;
        var identity = TestPackages.NewIdentity(out _);
        var encrypted = TestPackages.AgeEncrypt(binary, identity.Recipient, RandomNumberGenerator.GetBytes(100_000));
        encrypted[^20] ^= 1;
        Assert.Throws<AgeException>(() => identity.Decrypt(encrypted));
    }
}
