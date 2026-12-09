using System.Security.Cryptography;
using Musich.Core.Age;

namespace Musich.Tests;

/// <summary>The post-quantum identity (AGE-SECRET-KEY-PQ-1…, recipient age1pq1…), checked against the reference age.</summary>
public class AgePqTests
{
    [Fact]
    public void ParsesAPostQuantumIdentityFile()
    {
        TestPackages.NewPqIdentity(out var secret);
        var identities = AgeIdentity.Parse($"# created: today\n# public key: age1pq1xyz\n{secret}\n");
        Assert.Single(identities);
        Assert.True(identities[0].IsPostQuantum);
        Assert.StartsWith("age1pq1", identities[0].Recipient);
        Assert.StartsWith("age1pq1", AgeIdentity.FromSecretKey(secret).Recipient);   // same key, same recipient
    }

    [Fact]
    public void TheClassicAndPostQuantumKindsAreToldApart()
    {
        TestPackages.NewIdentity(out var classic);
        TestPackages.NewPqIdentity(out var pq);
        Assert.False(AgeIdentity.FromSecretKey(classic).IsPostQuantum);
        Assert.True(AgeIdentity.FromSecretKey(pq).IsPostQuantum);
        Assert.Equal(2, AgeIdentity.Parse(classic + "\n" + pq).Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(65536)]
    [InlineData(65537)]
    [InlineData(200_000)]
    public void DecryptsWhatTheReferenceAgeEncrypted(int size)
    {
        var binary = TestPackages.AgeBinary();
        if (binary is null) return;
        var identity = TestPackages.NewPqIdentity(out _);
        var plain = RandomNumberGenerator.GetBytes(size);
        var encrypted = TestPackages.AgeEncrypt(binary, identity.Recipient, plain);
        Assert.Equal(plain, identity.Decrypt(encrypted));
    }

    [Fact]
    public void DecryptsTheCheckedInReferenceVector()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "testdata");
        var identities = AgeIdentity.Parse(File.ReadAllText(Path.Combine(folder, "fixture.pq.identity.txt")));
        var decrypted = AgeIdentity.Decrypt(identities, File.ReadAllBytes(Path.Combine(folder, "fixture.pq.age")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(folder, "fixture.pq.plain")), decrypted);
    }

    [Fact]
    public void WritesFixtureWhenAsked()
    {
        // MUSICH_WRITE_FIXTURE=<folder> refreshes the checked-in post-quantum vector, made by the reference age.
        var folder = Environment.GetEnvironmentVariable("MUSICH_WRITE_FIXTURE");
        var binary = TestPackages.AgeBinary();
        if (folder is null || binary is null) return;
        var identity = TestPackages.NewPqIdentity(out var secret);
        var plain = new byte[150_000];
        new Random(8).NextBytes(plain);
        File.WriteAllText(Path.Combine(folder, "fixture.pq.identity.txt"), "# throwaway test key\n" + secret + "\n");
        File.WriteAllBytes(Path.Combine(folder, "fixture.pq.plain"), plain);
        File.WriteAllBytes(Path.Combine(folder, "fixture.pq.age"), TestPackages.AgeEncrypt(binary, identity.Recipient, plain));
    }

    [Fact]
    public void WrongIdentityFails()
    {
        var binary = TestPackages.AgeBinary();
        if (binary is null) return;
        var mine = TestPackages.NewPqIdentity(out _);
        var other = TestPackages.NewPqIdentity(out _);
        var encrypted = TestPackages.AgeEncrypt(binary, mine.Recipient, [1, 2, 3]);
        Assert.Throws<AgeException>(() => other.Decrypt(encrypted));
    }

    [Fact]
    public void AClassicIdentityCannotOpenAPostQuantumFile()
    {
        var binary = TestPackages.AgeBinary();
        if (binary is null) return;
        var pq = TestPackages.NewPqIdentity(out _);
        var classic = TestPackages.NewIdentity(out _);
        Assert.Throws<AgeException>(() => classic.Decrypt(TestPackages.AgeEncrypt(binary, pq.Recipient, [1, 2, 3])));
    }

    [Fact]
    public void TamperingIsDetected()
    {
        var binary = TestPackages.AgeBinary();
        if (binary is null) return;
        var identity = TestPackages.NewPqIdentity(out _);
        var encrypted = TestPackages.AgeEncrypt(binary, identity.Recipient, RandomNumberGenerator.GetBytes(100_000));
        encrypted[^20] ^= 1;
        Assert.Throws<AgeException>(() => identity.Decrypt(encrypted));
    }

    [Fact]
    public void ADamagedKeyIsRefusedPlainly()
    {
        TestPackages.NewPqIdentity(out var secret);
        Assert.Throws<AgeException>(() => AgeIdentity.FromSecretKey(secret[..^2] + "QQ"));
    }
}
