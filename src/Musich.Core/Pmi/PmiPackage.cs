using System.IO.Hashing;
using System.Security.Cryptography;
using System.Text.Json;

namespace Musich.Core.Pmi;

public sealed class PmiException(string message) : Exception(message);

public sealed record PmiManifest(
    string Sha256,
    string? PayloadSha256,
    string Title,
    string? Artist,
    string? Album,
    long DurationMs,
    int Disc,
    int Number,
    long AudioBytes);

/// <summary>
/// Reads a Musich "PMI" package: a PNG whose pmMh chunk carries a JSON manifest and whose pmAd chunk
/// carries the age-encrypted MP3. Everything is verified the same way the web app does it.
/// </summary>
public static class PmiPackage
{
    public const int MaxMp3 = 32_000_000;
    public const int MaxPng = MaxMp3 + 8 * 1024 * 1024;
    private static readonly byte[] Signature = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];

    /// <summary>Reads only as far as the manifest, so the (large) audio never has to be downloaded.</summary>
    public static async Task<PmiManifest> ReadManifestAsync(Stream png, CancellationToken ct = default)
    {
        var (manifest, _) = await ReadAsync(png, null, stopAtManifest: true, ct);
        return manifest ?? throw new PmiException("The original has no Musich manifest.");
    }

    /// <summary>Returns the verified age ciphertext of a track.</summary>
    public static async Task<(PmiManifest Manifest, byte[] Payload)> ReadPayloadAsync(
        Stream png, string expectedHash, CancellationToken ct = default)
    {
        var (manifest, payload) = await ReadAsync(png, expectedHash, stopAtManifest: false, ct);
        if (manifest is null || payload is null)
        {
            throw new PmiException("The original is not the expected encrypted Musich track.");
        }
        return (manifest, payload);
    }

    private static async Task<(PmiManifest? Manifest, byte[]? Payload)> ReadAsync(
        Stream png, string? expectedHash, bool stopAtManifest, CancellationToken ct)
    {
        var header = await ReadExactAsync(png, 8, ct);
        if (!header.AsSpan().SequenceEqual(Signature)) throw new PmiException("The original asset is not a PNG.");

        PmiManifest? manifest = null;
        byte[]? payload = null;
        var discard = new byte[64 * 1024];
        while (true)
        {
            var head = await ReadExactAsync(png, 8, ct);
            var size = (long)(uint)((head[0] << 24) | (head[1] << 16) | (head[2] << 8) | head[3]);
            var type = System.Text.Encoding.ASCII.GetString(head, 4, 4);
            if (size > MaxPng || (type == "IEND" && size != 0)
                || (type == "pmMh" && (manifest is not null || size > 1024 * 1024))
                || (type == "pmAd" && (payload is not null || size > MaxMp3 + 1024 * 1024)))
            {
                throw new PmiException("The original contains an invalid PMI chunk.");
            }

            var crc = new Crc32();
            crc.Append(head.AsSpan(4, 4));
            byte[]? data = null;
            if (type is "pmMh" or "pmAd")
            {
                data = await ReadExactAsync(png, (int)size, ct);
                crc.Append(data);
            }
            else
            {
                var remaining = size;
                while (remaining > 0)
                {
                    var take = (int)Math.Min(remaining, discard.Length);
                    var got = await png.ReadAsync(discard.AsMemory(0, take), ct);
                    if (got == 0) throw new PmiException("The original PNG ended unexpectedly.");
                    crc.Append(discard.AsSpan(0, got));
                    remaining -= got;
                }
            }

            var expectedCrc = await ReadExactAsync(png, 4, ct);
            var actual = crc.GetCurrentHashAsUInt32();
            var wanted = (uint)((expectedCrc[0] << 24) | (expectedCrc[1] << 16) | (expectedCrc[2] << 8) | expectedCrc[3]);
            if (actual != wanted) throw new PmiException("The original PNG failed its checksum.");

            if (type == "pmMh")
            {
                manifest = ParseManifest(data!);
                if (stopAtManifest) return (manifest, null);
            }
            else if (type == "pmAd")
            {
                payload = data;
            }
            else if (type == "IEND")
            {
                break;
            }
        }

        if (manifest is null || payload is null || payload.Length == 0) return (manifest, null);
        if (expectedHash is not null)
        {
            if (!string.Equals(manifest.Sha256, expectedHash, StringComparison.OrdinalIgnoreCase)
                || manifest.PayloadSha256 is null
                || !string.Equals(manifest.PayloadSha256, Convert.ToHexStringLower(SHA256.HashData(payload)),
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new PmiException("The original is not the expected encrypted Musich track.");
            }
        }
        return (manifest, payload);
    }

    private static PmiManifest ParseManifest(byte[] json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || Text(root, "format") != "PMI"
            || !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number || version.GetInt32() != 1
            || Text(root, "codec") != "mp3"
            || !root.TryGetProperty("encryption", out var encryption) || Text(encryption, "scheme") != "age")
        {
            throw new PmiException("The original is not a supported Musich track.");
        }

        var tags = root.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
        return new PmiManifest(
            Sha256: Text(root, "sha256") ?? throw new PmiException("The manifest has no content hash."),
            PayloadSha256: Text(root, "payloadSha256"),
            Title: Text(root, "title") ?? "",
            Artist: Text(root, "artist"),
            Album: Text(root, "album"),
            DurationMs: Number(root, "durationMs"),
            Disc: Math.Max(1, LeadingInt(tags.ValueKind == JsonValueKind.Object ? Text(tags, "disc") : null, 1)),
            Number: LeadingInt(tags.ValueKind == JsonValueKind.Object ? Text(tags, "track") : null, 0),
            AudioBytes: Number(root, "audioBytes"));
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Number => v.GetRawText(),
                _ => null,
            }
            : null;

    private static long Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)
            ? (long)Math.Round(d)
            : 0;

    /// <summary>"3/12" and " 3" both mean 3, as PHP's (int) cast reads them.</summary>
    private static int LeadingInt(string? text, int fallback)
    {
        if (text is null) return fallback;
        text = text.Trim();
        var length = 0;
        while (length < text.Length && char.IsAsciiDigit(text[length])) length++;
        return length > 0 && int.TryParse(text.AsSpan(0, length), out var value) ? value : fallback;
    }

    private static async Task<byte[]> ReadExactAsync(Stream stream, int length, CancellationToken ct)
    {
        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var got = await stream.ReadAsync(buffer.AsMemory(read, length - read), ct);
            if (got == 0) throw new PmiException("The original PNG ended unexpectedly.");
            read += got;
        }
        return buffer;
    }
}
