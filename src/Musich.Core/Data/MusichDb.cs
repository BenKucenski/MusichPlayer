using Microsoft.Data.Sqlite;
using Musich.Core.Library;

namespace Musich.Core.Data;

/// <summary>
/// Everything the app keeps on this PC: the catalog (tracks, virtual folders), settings, per-song
/// visualizations, equalizer presets, and the offline cache of (still encrypted) audio.
/// </summary>
public sealed class MusichDb : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly object _gate = new();

    public MusichDb(string path)
    {
        var data = path == ":memory:" ? path : Path.GetFullPath(path);
        if (path != ":memory:") Directory.CreateDirectory(Path.GetDirectoryName(data)!);
        _db = new SqliteConnection($"Data Source={data};Pooling=False");
        _db.Open();
        Run("PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA synchronous=NORMAL;");
        Run("""
            CREATE TABLE IF NOT EXISTS kv (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS tracks (
                hash TEXT PRIMARY KEY, asset_id TEXT NOT NULL, title TEXT NOT NULL, artist TEXT NOT NULL,
                album TEXT NOT NULL, duration_ms INTEGER NOT NULL, disc INTEGER NOT NULL, track_no INTEGER NOT NULL,
                payload_sha256 TEXT, audio_bytes INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS paths (path TEXT PRIMARY KEY, hash TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS paths_hash ON paths(hash);
            CREATE TABLE IF NOT EXISTS folders (path TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS audio_cache (
                hash TEXT PRIMARY KEY, payload BLOB NOT NULL, size INTEGER NOT NULL, saved_at INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS visuals (hash TEXT PRIMARY KEY, mode TEXT NOT NULL, saved INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS presets (name TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS sources (hash TEXT NOT NULL, path TEXT NOT NULL, PRIMARY KEY (hash, path));
            CREATE TABLE IF NOT EXISTS playlists (folder TEXT PRIMARY KEY, place TEXT);
            CREATE TABLE IF NOT EXISTS stem_jobs (
                hash TEXT PRIMARY KEY, state TEXT NOT NULL, json TEXT NOT NULL, updated_at INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS stem_files (
                hash TEXT NOT NULL, name TEXT NOT NULL, ext TEXT NOT NULL, data BLOB NOT NULL, size INTEGER NOT NULL,
                PRIMARY KEY (hash, name));
            """);
    }

    // ---- plumbing ---------------------------------------------------------------------------

    private void Run(string sql, params (string Name, object? Value)[] args)
    {
        lock (_gate)
        {
            using var cmd = Command(sql, args);
            cmd.ExecuteNonQuery();
        }
    }

    private SqliteCommand Command(string sql, (string Name, object? Value)[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> read, params (string, object?)[] args)
    {
        lock (_gate)
        {
            using var cmd = Command(sql, args);
            using var reader = cmd.ExecuteReader();
            var rows = new List<T>();
            while (reader.Read()) rows.Add(read(reader));
            return rows;
        }
    }

    private void InTransaction(Action work)
    {
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            try
            {
                work();
                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }
    }

    // ---- settings ---------------------------------------------------------------------------

    public string? Get(string key) =>
        Query("SELECT value FROM kv WHERE key=$k", r => r.GetString(0), ("$k", key)).FirstOrDefault();

    public void Set(string key, string? value)
    {
        if (value is null) Run("DELETE FROM kv WHERE key=$k", ("$k", key));
        else Run("INSERT INTO kv(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=$v", ("$k", key), ("$v", value));
    }

    // ---- catalog ----------------------------------------------------------------------------

    public void UpsertTracks(IEnumerable<TrackRecord> tracks) => InTransaction(() =>
    {
        foreach (var t in tracks)
        {
            Run("""
                INSERT INTO tracks(hash,asset_id,title,artist,album,duration_ms,disc,track_no,payload_sha256,audio_bytes)
                VALUES($h,$a,$t,$ar,$al,$d,$di,$n,$p,$b)
                ON CONFLICT(hash) DO UPDATE SET asset_id=$a,title=$t,artist=$ar,album=$al,duration_ms=$d,
                    disc=$di,track_no=$n,payload_sha256=$p,audio_bytes=$b
                """,
                ("$h", t.Hash), ("$a", t.AssetId), ("$t", t.Title), ("$ar", t.Artist), ("$al", t.Album),
                ("$d", t.DurationMs), ("$di", t.Disc), ("$n", t.Number), ("$p", t.PayloadSha256), ("$b", t.AudioBytes));
        }
    });

    public Dictionary<string, TrackRecord> LoadTracks() => Query(
        "SELECT hash,asset_id,title,artist,album,duration_ms,disc,track_no,payload_sha256,audio_bytes FROM tracks",
        r => new TrackRecord(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
            r.GetInt64(5), r.GetInt32(6), r.GetInt32(7), r.IsDBNull(8) ? null : r.GetString(8), r.GetInt64(9)))
        .ToDictionary(t => t.Hash);

    public VirtualLibrary LoadTree()
    {
        var paths = Query("SELECT path,hash FROM paths", r => (r.GetString(0), r.GetString(1)))
            .ToDictionary(p => p.Item1, p => p.Item2);
        var folders = Query("SELECT path FROM folders", r => r.GetString(0));
        return new VirtualLibrary(paths, folders);
    }

    public void SaveTree(VirtualLibrary tree) => InTransaction(() =>
    {
        Run("DELETE FROM paths");
        Run("DELETE FROM folders");
        foreach (var (path, hash) in tree.Paths) Run("INSERT INTO paths(path,hash) VALUES($p,$h)", ("$p", path), ("$h", hash));
        foreach (var folder in tree.Explicit) Run("INSERT INTO folders(path) VALUES($p)", ("$p", folder));
    });

    // ---- where songs were on disk (from the Musich importer) -----------------------------------------

    /// <summary>Replaces the original paths of these songs. An empty list means none are known.</summary>
    public void SaveSources(IReadOnlyDictionary<string, IReadOnlyList<string>> sources) => InTransaction(() =>
    {
        foreach (var (hash, paths) in sources)
        {
            Run("DELETE FROM sources WHERE hash=$h", ("$h", hash));
            foreach (var path in paths) Run("INSERT OR IGNORE INTO sources(hash,path) VALUES($h,$p)", ("$h", hash), ("$p", path));
        }
    });

    public Dictionary<string, IReadOnlyList<string>> LoadSources() =>
        Query("SELECT hash,path FROM sources ORDER BY hash,path", r => (Hash: r.GetString(0), Path: r.GetString(1)))
            .GroupBy(r => r.Hash)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(r => r.Path).ToList());

    // ---- playlists: folders that remember where you were -----------------------------------------------

    /// <summary>Every playlist folder, with its saved place (null until it has been played).</summary>
    public Dictionary<string, string?> LoadPlaylists() =>
        Query("SELECT folder,place FROM playlists", r => (r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)))
            .ToDictionary(p => p.Item1, p => p.Item2, StringComparer.Ordinal);

    public void SetPlaylist(string folder, bool on)
    {
        if (on) Run("INSERT OR IGNORE INTO playlists(folder) VALUES($f)", ("$f", folder));
        else Run("DELETE FROM playlists WHERE folder=$f", ("$f", folder));
    }

    public void SavePlace(string folder, string? place) =>
        Run("UPDATE playlists SET place=$p WHERE folder=$f", ("$f", folder), ("$p", place));

    /// <summary>Replaces every playlist at once (after folders were renamed, moved or deleted).</summary>
    public void SavePlaylists(IReadOnlyDictionary<string, string?> playlists) => InTransaction(() =>
    {
        Run("DELETE FROM playlists");
        foreach (var (folder, place) in playlists) Run("INSERT INTO playlists(folder,place) VALUES($f,$p)", ("$f", folder), ("$p", place));
    });

    public void ClearPlaylists() => Run("DELETE FROM playlists");

    public void ClearCatalog() => InTransaction(() =>
    {
        foreach (var table in new[] { "paths", "folders", "sources", "playlists", "tracks", "audio_cache", "visuals", "stem_files", "stem_jobs" }) Run("DELETE FROM " + table);
    });

    // ---- offline audio ----------------------------------------------------------------------

    public bool IsCached(string hash) =>
        Query("SELECT 1 FROM audio_cache WHERE hash=$h", r => 1, ("$h", hash)).Count > 0;

    public HashSet<string> CachedHashes() =>
        Query("SELECT hash FROM audio_cache", r => r.GetString(0)).ToHashSet();

    public byte[]? GetCached(string hash) =>
        Query("SELECT payload FROM audio_cache WHERE hash=$h", r => (byte[])r[0], ("$h", hash)).FirstOrDefault();

    public void PutCached(string hash, byte[] payload) => Run("""
        INSERT INTO audio_cache(hash,payload,size,saved_at) VALUES($h,$p,$s,$t)
        ON CONFLICT(hash) DO UPDATE SET payload=$p,size=$s,saved_at=$t
        """, ("$h", hash), ("$p", payload), ("$s", payload.Length), ("$t", DateTimeOffset.UtcNow.ToUnixTimeSeconds()));

    public void RemoveCached(string hash) => Run("DELETE FROM audio_cache WHERE hash=$h", ("$h", hash));

    public void ClearCached() => Run("DELETE FROM audio_cache");

    public int PurgeCachedOlderThan(int days)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeSeconds();
        var stale = Query("SELECT hash FROM audio_cache WHERE saved_at<$t", r => r.GetString(0), ("$t", cutoff));
        Run("DELETE FROM audio_cache WHERE saved_at<$t", ("$t", cutoff));
        return stale.Count;
    }

    public (int Count, long Bytes) CacheSize() =>
        Query("SELECT COUNT(*), COALESCE(SUM(size),0) FROM audio_cache", r => (r.GetInt32(0), r.GetInt64(1))).First();

    // ---- visualizations (hash -> mode, saved) -----------------------------------------------

    public Dictionary<string, (string Mode, bool Saved)> LoadVisuals() =>
        Query("SELECT hash,mode,saved FROM visuals", r => (r.GetString(0), r.GetString(1), r.GetInt32(2) != 0))
            .ToDictionary(v => v.Item1, v => (v.Item2, v.Item3));

    /// <summary>An empty mode forgets the song's choice. A note never replaces a saved choice.</summary>
    public void SetVisual(IEnumerable<string> hashes, string mode, bool saved) => InTransaction(() =>
    {
        foreach (var hash in hashes)
        {
            if (mode.Length == 0)
            {
                Run("DELETE FROM visuals WHERE hash=$h", ("$h", hash));
            }
            else if (saved)
            {
                Run("INSERT INTO visuals(hash,mode,saved) VALUES($h,$m,1) ON CONFLICT(hash) DO UPDATE SET mode=$m,saved=1",
                    ("$h", hash), ("$m", mode));
            }
            else
            {
                Run("INSERT INTO visuals(hash,mode,saved) VALUES($h,$m,0) ON CONFLICT(hash) DO UPDATE SET mode=$m WHERE saved=0",
                    ("$h", hash), ("$m", mode));
            }
        }
    });

    // ---- equalizer presets ------------------------------------------------------------------

    public Dictionary<string, string> LoadPresets() =>
        Query("SELECT name,json FROM presets ORDER BY name", r => (r.GetString(0), r.GetString(1))).ToDictionary(p => p.Item1, p => p.Item2);

    public void SavePreset(string name, string json) =>
        Run("INSERT INTO presets(name,json) VALUES($n,$j) ON CONFLICT(name) DO UPDATE SET json=$j", ("$n", name), ("$j", json));

    public void DeletePreset(string name) => Run("DELETE FROM presets WHERE name=$n", ("$n", name));

    // ---- stems ------------------------------------------------------------------------------

    public string? GetStemJob(string hash) =>
        Query("SELECT json FROM stem_jobs WHERE hash=$h", r => r.GetString(0), ("$h", hash)).FirstOrDefault();

    public void SetStemJob(string hash, string state, string json) => Run("""
        INSERT INTO stem_jobs(hash,state,json,updated_at) VALUES($h,$s,$j,$t)
        ON CONFLICT(hash) DO UPDATE SET state=$s,json=$j,updated_at=$t
        """, ("$h", hash), ("$s", state), ("$j", json), ("$t", DateTimeOffset.UtcNow.ToUnixTimeSeconds()));

    /// <summary>Marks a song's stems as used just now, so they are kept longer.</summary>
    public void TouchStemJob(string hash) =>
        Run("UPDATE stem_jobs SET updated_at=$t WHERE hash=$h", ("$h", hash), ("$t", DateTimeOffset.UtcNow.ToUnixTimeSeconds()));

    public List<string> WorkingStemHashes() =>
        Query("SELECT hash FROM stem_jobs WHERE state='working'", r => r.GetString(0));

    public void PutStemFile(string hash, string name, string ext, byte[] data) => Run("""
        INSERT INTO stem_files(hash,name,ext,data,size) VALUES($h,$n,$e,$d,$s)
        ON CONFLICT(hash,name) DO UPDATE SET ext=$e,data=$d,size=$s
        """, ("$h", hash), ("$n", name), ("$e", ext), ("$d", data), ("$s", data.Length));

    public (string Ext, byte[] Data)? GetStemFile(string hash, string name) =>
        Query("SELECT ext,data FROM stem_files WHERE hash=$h AND name=$n", r => (r.GetString(0), (byte[])r[1]),
            ("$h", hash), ("$n", name)).Cast<(string, byte[])?>().FirstOrDefault();

    public void ClearStemFiles(string hash) => Run("DELETE FROM stem_files WHERE hash=$h", ("$h", hash));

    public void DeleteStemJob(string hash) => InTransaction(() =>
    {
        Run("DELETE FROM stem_files WHERE hash=$h", ("$h", hash));
        Run("DELETE FROM stem_jobs WHERE hash=$h", ("$h", hash));
    });

    /// <summary>Removes stems not used for the number of days, and returns how many songs lost theirs.</summary>
    public int PruneStemsOlderThan(int days)
    {
        var stale = Query("SELECT hash FROM stem_jobs WHERE updated_at<$t AND state<>'working'", r => r.GetString(0),
            ("$t", DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeSeconds()));
        foreach (var hash in stale) DeleteStemJob(hash);
        return stale.Count;
    }

    public void ClearAllStems() => InTransaction(() =>
    {
        Run("DELETE FROM stem_files");
        Run("DELETE FROM stem_jobs");
    });

    public long StemBytes() => Query("SELECT COALESCE(SUM(size),0) FROM stem_files", r => r.GetInt64(0)).First();

    public void Dispose()
    {
        lock (_gate) _db.Dispose();
    }
}
