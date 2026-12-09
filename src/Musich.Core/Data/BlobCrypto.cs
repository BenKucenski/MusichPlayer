using System.Security.Cryptography;

namespace Musich.Core.Data;

/// <summary>
/// Seals large blobs (separated stems are decrypted audio) with AES-GCM. The key is random, kept in the
/// database protected by the Windows account, so a copied database file does not expose the audio.
/// </summary>
public sealed class BlobCrypto
{
    private readonly byte[] _key;

    public BlobCrypto(MusichDb db)
    {
        var stored = Secrets.Unprotect(db.Get("secret.blobkey"));
        if (stored is not null && Convert.TryFromBase64String(stored, new byte[64], out var written) && written == 32)
        {
            _key = Convert.FromBase64String(stored);
        }
        else
        {
            _key = RandomNumberGenerator.GetBytes(32);
            db.Set("secret.blobkey", Secrets.Protect(Convert.ToBase64String(_key)));
        }
    }

    public byte[] Seal(byte[] plain)
    {
        var result = new byte[12 + 16 + plain.Length];
        RandomNumberGenerator.Fill(result.AsSpan(0, 12));
        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(result.AsSpan(0, 12), plain, result.AsSpan(28), result.AsSpan(12, 16));
        return result;
    }

    public byte[] Open(byte[] sealedBlob)
    {
        if (sealedBlob.Length < 28) throw new CryptographicException("The stored audio is damaged.");
        var plain = new byte[sealedBlob.Length - 28];
        using var aes = new AesGcm(_key, 16);
        aes.Decrypt(sealedBlob.AsSpan(0, 12), sealedBlob.AsSpan(28), sealedBlob.AsSpan(12, 16), plain);
        return plain;
    }
}
