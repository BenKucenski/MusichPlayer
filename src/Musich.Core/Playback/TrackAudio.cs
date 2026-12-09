using System.Security.Cryptography;
using Musich.Core.Age;
using Musich.Core.Data;
using Musich.Core.Immich;
using Musich.Core.Library;
using Musich.Core.Pmi;

namespace Musich.Core.Playback;

/// <summary>
/// Gets a song's MP3 bytes: from the offline cache if it is saved, otherwise from Immich. Only the
/// encrypted payload is ever stored; it is decrypted in memory for playback and checked against the song's hash.
/// </summary>
public sealed class TrackAudio(MusichDb db, AppSettings settings, Func<ImmichClient> immich)
{
    public bool IsSaved(string hash) => db.IsCached(hash);

    public async Task<byte[]> GetMp3Async(TrackRecord track, CancellationToken ct = default)
    {
        var payload = db.GetCached(track.Hash);
        if (payload is null)
        {
            payload = await DownloadPayloadAsync(track, ct);
            if (settings.KeepPlayed) db.PutCached(track.Hash, payload);
        }
        return await Task.Run(() => Decrypt(track.Hash, payload), ct);
    }

    /// <summary>Downloads a song's encrypted audio into the offline cache. Returns false if it was already there.</summary>
    public async Task<bool> SaveOfflineAsync(TrackRecord track, CancellationToken ct = default)
    {
        if (db.IsCached(track.Hash))
        {
            db.PutCached(track.Hash, db.GetCached(track.Hash)!);   // saving again restarts its time
            return false;
        }
        db.PutCached(track.Hash, await DownloadPayloadAsync(track, ct));
        return true;
    }

    private async Task<byte[]> DownloadPayloadAsync(TrackRecord track, CancellationToken ct)
    {
        using var client = immich();
        await using var stream = await client.OpenOriginalAsync(track.AssetId, ct);
        var (_, payload) = await PmiPackage.ReadPayloadAsync(stream, track.Hash, ct);
        return payload;
    }

    private byte[] Decrypt(string hash, byte[] payload)
    {
        var mp3 = AgeIdentity.Decrypt(AgeIdentity.Parse(settings.Identity), payload);
        if (mp3.Length > PmiPackage.MaxMp3
            || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(mp3)), hash, StringComparison.OrdinalIgnoreCase))
        {
            throw new AgeException("The configured identity could not verify and decrypt this track.");
        }
        return mp3;
    }
}
