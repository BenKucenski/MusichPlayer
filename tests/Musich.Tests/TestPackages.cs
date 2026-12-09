using System.IO.Hashing;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Musich.Core.Age;

namespace Musich.Tests;

/// <summary>Builds the same PMI PNG packages the importer makes, with real age encryption.</summary>
internal static class TestPackages
{
    public static AgeIdentity NewIdentity(out string secret)
    {
        secret = Bech32.Encode("age-secret-key-", RandomNumberGenerator.GetBytes(32)).ToUpperInvariant();
        return AgeIdentity.FromSecretKey(secret);
    }

    public static AgeIdentity NewPqIdentity(out string secret)
    {
        secret = Bech32.Encode("age-secret-key-pq-", RandomNumberGenerator.GetBytes(32)).ToUpperInvariant();
        return AgeIdentity.FromSecretKey(secret);
    }

    public static string? AgeBinary()
    {
        foreach (var path in new[]
        {
            Environment.GetEnvironmentVariable("MUSICH_AGE_BINARY"),
            @"C:\web\github\musich\data\bin\age.exe",
        })
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path)) return path;
        }
        return null;
    }

    /// <summary>Encrypts with the reference age binary.</summary>
    public static byte[] AgeEncrypt(string binary, string recipient, byte[] plain)
    {
        var temp = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(temp, plain);
            var info = new System.Diagnostics.ProcessStartInfo(binary, $"--encrypt --recipient {recipient} --output \"{temp}.age\" \"{temp}\"")
            {
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var process = System.Diagnostics.Process.Start(info)!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
            return File.ReadAllBytes(temp + ".age");
        }
        finally
        {
            File.Delete(temp);
            File.Delete(temp + ".age");
        }
    }

    public static byte[] Chunk(string type, byte[] data)
    {
        var typeBytes = Encoding.ASCII.GetBytes(type);
        var crc = new Crc32();
        crc.Append(typeBytes);
        crc.Append(data);
        var result = new List<byte>();
        result.AddRange([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
        result.AddRange(typeBytes);
        result.AddRange(data);
        var sum = crc.GetCurrentHashAsUInt32();
        result.AddRange([(byte)(sum >> 24), (byte)(sum >> 16), (byte)(sum >> 8), (byte)sum]);
        return [.. result];
    }

    /// <summary>A PNG with a real 1x1 picture, a manifest chunk and the encrypted audio.</summary>
    public static byte[] Package(string hash, byte[] payload, string title = "Song", string artist = "Artist",
        string album = "Album", string track = "3/12", string? payloadHash = null)
    {
        var manifest = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["format"] = "PMI",
            ["version"] = 1,
            ["codec"] = "mp3",
            ["sha256"] = hash,
            ["audioBytes"] = 1234,
            ["title"] = title,
            ["artist"] = artist,
            ["album"] = album,
            ["durationMs"] = 183000,
            ["tags"] = new Dictionary<string, string> { ["track"] = track, ["disc"] = "1/2" },
            ["encryption"] = new { scheme = "age" },
            ["payloadSha256"] = payloadHash ?? Convert.ToHexStringLower(SHA256.HashData(payload)),
        });
        var ihdr = new byte[] { 0, 0, 0, 1, 0, 0, 0, 1, 8, 6, 0, 0, 0 };
        var idat = Convert.FromBase64String("eNpjYGBgAAAABAABSxXFlQAAAABJRU5ErkJggg==");
        return
        [
            0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a,
            .. Chunk("IHDR", ihdr),
            .. Chunk("IDAT", idat),
            .. Chunk("pmMh", Encoding.UTF8.GetBytes(manifest)),
            .. Chunk("pmAd", payload),
            .. Chunk("IEND", []),
        ];
    }

    public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
