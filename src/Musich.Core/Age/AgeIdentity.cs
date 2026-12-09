using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Math.EC.Rfc7748;

namespace Musich.Core.Age;

public sealed class AgeException(string message) : Exception(message);

/// <summary>
/// A native age (X25519) identity that decrypts the audio payloads. Only the "age-keygen" style
/// identity (AGE-SECRET-KEY-1...) is supported.
/// </summary>
public sealed class AgeIdentity
{
    private const string Version = "age-encryption.org/v1";
    private const int ChunkSize = 64 * 1024;
    private const int TagSize = 16;

    private readonly byte[]? _secret;
    private readonly byte[] _public = new byte[32];
    private readonly XWingHpke? _hybrid;

    private AgeIdentity(byte[] secret)
    {
        _secret = secret;
        X25519.ScalarMultBase(_secret, 0, _public, 0);
    }

    private AgeIdentity(XWingHpke hybrid) => _hybrid = hybrid;

    /// <summary>True for the post-quantum (AGE-SECRET-KEY-PQ-1…) kind.</summary>
    public bool IsPostQuantum => _hybrid is not null;

    public string Recipient => _hybrid is null ? Bech32.Encode("age", _public) : Bech32.Encode("age1pq", _hybrid.PublicKey);

    public static AgeIdentity FromSecretKey(string key)
    {
        (string Hrp, byte[] Data) decoded;
        try
        {
            decoded = Bech32.Decode(key.Trim());
        }
        catch (FormatException)
        {
            throw new AgeException("That is not an age secret key.");
        }
        var (hrp, data) = decoded;
        if (data.Length != 32 || hrp is not ("age-secret-key-" or "age-secret-key-pq-"))
        {
            throw new AgeException("That is not an age secret key.");
        }
        return hrp == "age-secret-key-pq-" ? new AgeIdentity(new XWingHpke(data)) : new AgeIdentity(data);
    }

    /// <summary>Reads the identities out of an identity file or a pasted secret key.</summary>
    public static IReadOnlyList<AgeIdentity> Parse(string text)
    {
        var found = new List<AgeIdentity>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (!line.StartsWith("AGE-SECRET-KEY-1", StringComparison.OrdinalIgnoreCase)
                && !line.StartsWith("AGE-SECRET-KEY-PQ-1", StringComparison.OrdinalIgnoreCase))
            {
                throw new AgeException(
                    "Only age identities that start with AGE-SECRET-KEY-1 or AGE-SECRET-KEY-PQ-1 are supported by the Windows app (not SSH or plugin keys).");
            }
            found.Add(FromSecretKey(line));
        }
        if (found.Count == 0) throw new AgeException("No age identity was found.");
        return found;
    }

    public static byte[] Decrypt(IEnumerable<AgeIdentity> identities, byte[] file)
    {
        var list = identities.ToList();
        var header = Header.Parse(file);
        foreach (var identity in list)
        {
            var fileKey = identity.Unwrap(header);
            if (fileKey is null) continue;

            var macKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, fileKey, 32, [], Encoding.ASCII.GetBytes("header"));
            var mac = HMACSHA256.HashData(macKey, file.AsSpan(0, header.MacInputLength));
            if (!CryptographicOperations.FixedTimeEquals(mac, header.Mac))
            {
                throw new AgeException("The age header failed its integrity check.");
            }
            return DecryptPayload(fileKey, file.AsSpan(header.PayloadOffset));
        }
        throw new AgeException("The configured identity could not decrypt this track.");
    }

    public byte[] Decrypt(byte[] file) => Decrypt([this], file);

    private byte[]? Unwrap(Header header)
    {
        foreach (var stanza in header.Stanzas)
        {
            if (_hybrid is not null)
            {
                if (stanza.Type != XWingHpke.StanzaType || stanza.Args.Length != 1) continue;
                byte[] enc;
                try
                {
                    enc = DecodeBase64(stanza.Args[0]);
                }
                catch (FormatException)
                {
                    continue;
                }
                if (_hybrid.Open(enc, stanza.Body) is { } opened) return opened;
                continue;
            }
            if (_secret is null || stanza.Type != "X25519" || stanza.Args.Length != 1 || stanza.Body.Length != 32) continue;
            var share = DecodeBase64(stanza.Args[0]);
            if (share.Length != 32) continue;

            var shared = new byte[32];
            if (!X25519.CalculateAgreement(_secret, 0, share, 0, shared, 0)) continue;
            var salt = share.Concat(_public).ToArray();
            var wrapKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, salt,
                Encoding.ASCII.GetBytes("age-encryption.org/v1/X25519"));
            var key = new byte[16];
            try
            {
                using var aead = new ChaCha20Poly1305(wrapKey);
                aead.Decrypt(new byte[12], stanza.Body.AsSpan(0, 16), stanza.Body.AsSpan(16, 16), key);
                return key;
            }
            catch (CryptographicException)
            {
                // Wrapped for a different recipient.
            }
        }
        return null;
    }

    private static byte[] DecryptPayload(byte[] fileKey, ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 16 + TagSize) throw new AgeException("The age payload is truncated.");
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, fileKey, 32, payload[..16].ToArray(),
            Encoding.ASCII.GetBytes("payload"));
        payload = payload[16..];

        using var aead = new ChaCha20Poly1305(key);
        using var output = new MemoryStream(payload.Length);
        var nonce = new byte[12];
        ulong counter = 0;
        var buffer = new byte[ChunkSize];
        while (true)
        {
            var last = payload.Length <= ChunkSize + TagSize;
            var size = last ? payload.Length : ChunkSize + TagSize;
            if (size < TagSize) throw new AgeException("The age payload is truncated.");
            for (var i = 0; i < 8; i++) nonce[3 + i] = (byte)(counter >> (8 * (7 - i)));
            nonce[11] = last ? (byte)1 : (byte)0;
            var plain = size - TagSize;
            try
            {
                aead.Decrypt(nonce, payload.Slice(0, plain), payload.Slice(plain, TagSize), buffer.AsSpan(0, plain));
            }
            catch (CryptographicException)
            {
                throw new AgeException("The age payload failed authentication.");
            }
            output.Write(buffer, 0, plain);
            if (last) break;
            payload = payload[size..];
            counter++;
        }
        return output.ToArray();
    }

    internal static byte[] DecodeBase64(string text) =>
        Convert.FromBase64String(text.PadRight((text.Length + 3) / 4 * 4, '='));

    private sealed record Stanza(string Type, string[] Args, byte[] Body);

    private sealed class Header
    {
        public List<Stanza> Stanzas { get; } = [];
        public byte[] Mac { get; private set; } = [];
        public int MacInputLength { get; private set; }
        public int PayloadOffset { get; private set; }

        public static Header Parse(byte[] file)
        {
            var header = new Header();
            var position = 0;
            string Line(out int start)
            {
                start = position;
                var end = Array.IndexOf(file, (byte)'\n', position);
                if (end < 0) throw new AgeException("The age header is incomplete.");
                position = end + 1;
                return Encoding.ASCII.GetString(file, start, end - start);
            }

            if (Line(out _) != Version) throw new AgeException("This is not an age v1 file.");
            while (true)
            {
                var line = Line(out var start);
                if (line.StartsWith("---"))
                {
                    header.MacInputLength = start + 3;
                    header.PayloadOffset = position;
                    var mac = line.Length > 4 ? line[4..] : "";
                    header.Mac = DecodeBase64(mac);
                    return header;
                }
                if (!line.StartsWith("-> ")) throw new AgeException("The age header is malformed.");
                var words = line[3..].Split(' ');
                var body = new StringBuilder();
                while (true)
                {
                    var bodyLine = Line(out _);
                    body.Append(bodyLine);
                    if (bodyLine.Length < 64) break;
                }
                header.Stanzas.Add(new Stanza(words[0], words[1..], DecodeBase64(body.ToString())));
            }
        }
    }
}
