using System.Collections.Concurrent;
using System.Text.Json;
using Musich.Core.Data;

namespace Musich.Core.Stems;

/// <summary>
/// Each song's separated stems: submit the song to StemDeck, follow the job, and keep the finished stems
/// (sealed) in the database. A port of the web app's Stems class; progress survives a restart.
/// </summary>
public sealed class StemService(MusichDb db, BlobCrypto crypto, Func<StemDeckClient?> client)
{
    private static readonly string[] FailedStatuses = ["error", "failed", "cancelled", "stopped", "unavailable"];
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public StemState Get(string hash)
    {
        var json = db.GetStemJob(hash);
        if (json is null) return new StemState();
        try
        {
            return JsonSerializer.Deserialize<StemState>(json) ?? new StemState();
        }
        catch (JsonException)
        {
            return new StemState();
        }
    }

    private void Save(string hash, StemState state) => db.SetStemJob(hash, state.State, JsonSerializer.Serialize(state));

    /// <summary>The audio of one finished stem, and its file type. Marks the song's stems as used.</summary>
    public (string Extension, byte[] Audio)? GetStem(string hash, string name)
    {
        var state = Get(hash);
        if (state.State != StemStates.Done || !state.Saved.Contains(name)) return null;
        if (db.GetStemFile(hash, name) is not var (ext, data)) return null;
        db.TouchStemJob(hash);
        return (ext, crypto.Open(data));
    }

    public List<string> WorkingHashes() => db.WorkingStemHashes();

    /// <summary>
    /// Moves a separation one step along: submit it (when <paramref name="start"/>), check on it, or save the finished stems.
    /// <paramref name="audio"/> is only called when the song has to be uploaded.
    /// </summary>
    public async Task<StemState> AdvanceAsync(string hash, bool start, Func<Task<byte[]>> audio, CancellationToken ct = default)
    {
        var gate = _locks.GetOrAdd(hash, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, ct)) return Get(hash);    // someone else is already moving it
        try
        {
            var state = Get(hash);
            using var remote = client() ?? throw new StemException("Add the StemDeck address in Settings to split songs.");
            if (start && state.State is StemStates.Idle or StemStates.Failed)
            {
                db.ClearStemFiles(hash);
                var job = await remote.StartAsync(await audio(), hash + ".mp3", ct);
                state = new StemState { State = StemStates.Working, Message = "Queued in StemDeck", Job = job };
            }
            else if (state.State == StemStates.Working)
            {
                state = await StepAsync(hash, state, remote, ct);
            }
            else
            {
                return state;
            }
            Save(hash, state);
            return state;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<StemState> StepAsync(string hash, StemState state, StemDeckClient remote, CancellationToken ct)
    {
        StemState Fail(string message)
        {
            state.State = StemStates.Failed;
            state.Message = message.Length > 255 ? message[..255] : message;
            return state;
        }

        RemoteJob status;
        try
        {
            status = await remote.GetStatusAsync(state.Job, ct);
        }
        catch (StemException e) when (e.Status == 404)
        {
            return Fail("StemDeck no longer has this job.");
        }

        if (FailedStatuses.Contains(status.Status))
        {
            return Fail("StemDeck: " + (status.Error.Length > 0 ? status.Error : status.Status));
        }
        if (status.Status != "done")
        {
            state.Message = status.Stage.Length > 0 ? (status.Stage.Length > 255 ? status.Stage[..255] : status.Stage) : "Waiting for StemDeck";
            return state;
        }
        if (status.Malformed) return Fail("StemDeck returned an unrecognized stem file URL.");
        if (status.Stems is not { Count: > 0 }) return Fail("StemDeck finished without any stem files.");

        state.Files = status.Stems.ToDictionary(s => s.Name, s => s.Extension);
        foreach (var stem in status.Stems.Where(s => !state.Saved.Contains(s.Name)))
        {
            var audio = await remote.DownloadAsync(state.Job, stem, ct);
            db.PutStemFile(hash, stem.Name, stem.Extension, crypto.Seal(audio));
            state.Saved.Add(stem.Name);
            // Keep the saved list on disk as we go, so a restart does not fetch them again.
            Save(hash, state);
        }
        state.State = StemStates.Done;
        state.Message = "";
        return state;
    }

    public int Prune(int days) => db.PruneStemsOlderThan(days);

    public long Bytes() => db.StemBytes();

    public void DeleteAll() => db.ClearAllStems();
}
