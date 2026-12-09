using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math.EC.Rfc7748;

namespace Musich.Core.Age;

/// <summary>
/// age's post-quantum recipient (mlkem768x25519): the X-Wing hybrid KEM (ML-KEM-768 + X25519) used with
/// HPKE (RFC 9180) as KDF HKDF-SHA256 and AEAD ChaCha20-Poly1305, as in draft-ietf-hpke-pq and the age spec.
/// </summary>
internal sealed class XWingHpke
{
    public const string StanzaType = "mlkem768x25519";
    public const int EncSize = 1088 + 32;

    private const string Info = "age-encryption.org/mlkem768x25519";
    private static readonly byte[] Label = Encoding.ASCII.GetBytes(@"\.//^\");
    // "HPKE" || kem_id (X-Wing, 0x647a) || kdf_id (HKDF-SHA256) || aead_id (ChaCha20-Poly1305)
    private static readonly byte[] Suite = [.. "HPKE"u8, 0x64, 0x7a, 0x00, 0x01, 0x00, 0x03];

    private readonly MLKemPrivateKeyParameters _mlkem;
    private readonly byte[] _xSecret;
    private readonly byte[] _xPublic = new byte[32];

    /// <param name="seed">The 32 bytes inside an AGE-SECRET-KEY-PQ-1… identity.</param>
    public XWingHpke(byte[] seed)
    {
        if (seed.Length != 32) throw new AgeException("That is not an age post-quantum secret key.");
        var shake = new ShakeDigest(256);
        shake.BlockUpdate(seed, 0, seed.Length);
        var expanded = new byte[96];
        shake.OutputFinal(expanded, 0, expanded.Length);
        _mlkem = MLKemPrivateKeyParameters.FromSeed(MLKemParameters.ml_kem_768, expanded[..64]);
        _xSecret = expanded[64..];
        X25519.ScalarMultBase(_xSecret, 0, _xPublic, 0);
    }

    /// <summary>The public key (the recipient): the ML-KEM-768 key followed by the X25519 key.</summary>
    public byte[] PublicKey => [.. _mlkem.GetPublicKeyEncoded(), .. _xPublic];

    /// <summary>HPKE OpenBase: the file key sealed in a stanza, or null if it was made for another recipient.</summary>
    public byte[]? Open(byte[] enc, byte[] ciphertext)
    {
        if (enc.Length != EncSize || ciphertext.Length < 16) return null;
        var sharedSecret = Decapsulate(enc);
        if (sharedSecret is null) return null;

        // RFC 9180 section 5.1, base mode, empty psk.
        var pskIdHash = LabeledExtract([], "psk_id_hash", []);
        var infoHash = LabeledExtract([], "info_hash", Encoding.ASCII.GetBytes(Info));
        byte[] context = [0x00, .. pskIdHash, .. infoHash];
        var secret = LabeledExtract(sharedSecret, "secret", []);
        var key = LabeledExpand(secret, "key", context, 32);
        var nonce = LabeledExpand(secret, "base_nonce", context, 12);   // the first message uses sequence number 0

        var plain = new byte[ciphertext.Length - 16];
        try
        {
            using var aead = new ChaCha20Poly1305(key);
            aead.Decrypt(nonce, ciphertext.AsSpan(0, plain.Length), ciphertext.AsSpan(plain.Length, 16), plain);
            return plain;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    /// <summary>X-Wing decapsulation.</summary>
    private byte[]? Decapsulate(byte[] enc)
    {
        var ctMlkem = enc[..1088];
        var ctX = enc[1088..];

        var decapsulator = new MLKemDecapsulator(MLKemParameters.ml_kem_768);
        decapsulator.Init(_mlkem);
        var ssMlkem = new byte[32];
        decapsulator.Decapsulate(ctMlkem, 0, ctMlkem.Length, ssMlkem, 0, ssMlkem.Length);

        var ssX = new byte[32];
        if (!X25519.CalculateAgreement(_xSecret, 0, ctX, 0, ssX, 0)) return null;

        var sha3 = new Sha3Digest(256);
        foreach (var part in new[] { ssMlkem, ssX, ctX, _xPublic, Label }) sha3.BlockUpdate(part, 0, part.Length);
        var result = new byte[32];
        sha3.DoFinal(result, 0);
        return result;
    }

    private static byte[] LabeledExtract(byte[] salt, string label, byte[] ikm) =>
        HKDF.Extract(HashAlgorithmName.SHA256, [.. "HPKE-v1"u8, .. Suite, .. Encoding.ASCII.GetBytes(label), .. ikm], salt);

    private static byte[] LabeledExpand(byte[] prk, string label, byte[] info, int length) =>
        HKDF.Expand(HashAlgorithmName.SHA256, prk, length,
            [(byte)(length >> 8), (byte)length, .. "HPKE-v1"u8, .. Suite, .. Encoding.ASCII.GetBytes(label), .. info]);
}
