using System.Text.Json;
using Musich.Core.Data;
using Musich.Core.Library;

namespace Musich.Core.Sync;

/// <summary>Brings the web app's folder structure over from its catalog.json, so nothing has to be organized twice.</summary>
public static class CatalogImport
{
    public sealed record Result(int Tracks, int Paths, int Folders);

    public static Result Import(MusichDb db, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("paths", out var paths)
            || !root.TryGetProperty("tracks", out var tracks))
        {
            throw new LibraryException("That file is not a Musich catalog.json.");
        }

        var records = new List<TrackRecord>();
        foreach (var track in tracks.EnumerateObject())
        {
            var meta = track.Value.TryGetProperty("metadata", out var m) ? m : default;
            var asset = track.Value.TryGetProperty("assetId", out var a) ? a.GetString() : null;
            if (asset is null || meta.ValueKind != JsonValueKind.Object) continue;
            var tags = meta.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
            records.Add(new TrackRecord(
                track.Name, asset, Str(meta, "title") ?? "", Str(meta, "artist") ?? "", Str(meta, "album") ?? "",
                meta.TryGetProperty("durationMs", out var d) && d.ValueKind == JsonValueKind.Number ? (long)d.GetDouble() : 0,
                Math.Max(1, LeadingInt(tags.ValueKind == JsonValueKind.Object ? Str(tags, "disc") : null)),
                LeadingInt(tags.ValueKind == JsonValueKind.Object ? Str(tags, "track") : null),
                Str(meta, "payloadSha256"),
                meta.TryGetProperty("audioBytes", out var b) && b.ValueKind == JsonValueKind.Number ? (long)b.GetDouble() : 0));
        }
        var known = records.Select(r => r.Hash).ToHashSet();

        var tree = db.LoadTree();
        var added = 0;
        foreach (var p in paths.EnumerateObject())
        {
            if (p.Value.GetString() is { } hash && known.Contains(hash) && !tree.Paths.ContainsKey(p.Name))
            {
                tree.Paths[p.Name] = hash;
                added++;
            }
        }
        var folderCount = 0;
        if (root.TryGetProperty("folders", out var folders) && folders.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in folders.EnumerateArray())
            {
                if (f.GetString() is { Length: > 0 } folder && tree.Explicit.Add(folder)) folderCount++;
            }
        }
        db.UpsertTracks(records);
        db.SaveTree(tree);
        return new Result(records.Count, added, folderCount);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        } : null;

    private static int LeadingInt(string? text)
    {
        if (text is null) return 0;
        text = text.Trim();
        var n = 0;
        while (n < text.Length && char.IsAsciiDigit(text[n])) n++;
        return n > 0 && int.TryParse(text.AsSpan(0, n), out var v) ? v : 0;
    }
}
