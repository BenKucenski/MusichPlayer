using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Musich.Core.Immich;

public sealed class ImmichException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>An Immich asset; Description is where the Musich importer records the song's original folder paths.</summary>
public sealed record ImmichAsset(string Id, string FileName, string? Description = null);

public sealed partial class ImmichClient : IDisposable
{
    private readonly HttpClient _http;

    public ImmichClient(string server, string apiKey, HttpMessageHandler? handler = null)
    {
        Server = NormalizeServer(server);
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromMinutes(10);
        _http.DefaultRequestHeaders.Add("x-api-key", apiKey.Trim());
        _http.DefaultRequestHeaders.Add("Accept", "application/json");
    }

    public string Server { get; }

    /// <summary>"https://host/api/" and "https://host" both mean the same server.</summary>
    public static string NormalizeServer(string server)
    {
        server = server.Trim().TrimEnd('/');
        if (server.EndsWith("/api", StringComparison.OrdinalIgnoreCase)) server = server[..^4];
        if (!Uri.TryCreate(server, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            throw new ImmichException("Enter the Immich address, such as https://photos.example.com.");
        }
        return server;
    }

    public static bool IsId(string? id) => id is not null && IdPattern().IsMatch(id);

    [GeneratedRegex("^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$", RegexOptions.IgnoreCase)]
    private static partial Regex IdPattern();

    public async Task<(string Id, string Name)> GetMeAsync(CancellationToken ct = default)
    {
        using var doc = await GetJsonAsync("/users/me", ct);
        var id = doc.RootElement.TryGetProperty("id", out var i) ? i.GetString() : null;
        if (!IsId(id)) throw new ImmichException("The server did not return an Immich user.");
        var name = doc.RootElement.TryGetProperty("name", out var n) ? n.GetString() : null;
        return (id!, string.IsNullOrEmpty(name) ? id! : name);
    }

    /// <summary>The single owned album with this name, if there is one.</summary>
    public async Task<string?> FindAlbumAsync(string ownerId, string albumName = "Music", CancellationToken ct = default)
    {
        using var doc = await GetJsonAsync("/albums", ct);
        var matches = new List<string>();
        foreach (var album in doc.RootElement.EnumerateArray())
        {
            if (Str(album, "albumName") != albumName) continue;
            var owner = Str(album, "ownerId");
            if (owner is null && album.TryGetProperty("albumUsers", out var users) && users.GetArrayLength() > 0)
            {
                var first = users[0];
                if (Str(first, "role") == "owner" && first.TryGetProperty("user", out var user)) owner = Str(user, "id");
            }
            if (owner == ownerId && Str(album, "id") is { } id) matches.Add(id);
        }
        return matches.Count switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new ImmichException($"More than one owned Immich album is named {albumName}. Keep one, or choose another album in Settings."),
        };
    }

    /// <summary>
    /// The album's assets. Newer Immich servers leave them out of the album's own response (it only carries a count),
    /// so they are then listed with a metadata search by album, a page at a time.
    /// </summary>
    public async Task<IReadOnlyList<ImmichAsset>> GetAlbumAssetsAsync(string albumId, CancellationToken ct = default)
    {
        if (!IsId(albumId)) throw new ImmichException("Immich did not return a valid album ID.");
        var list = new List<ImmichAsset>();
        using (var doc = await GetJsonAsync("/albums/" + albumId, ct))
        {
            if (doc.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                AddAssets(assets, list);
            }
        }
        if (list.Count > 0) return list;

        for (var page = 1; page <= 2000; page++)
        {
            var body = JsonSerializer.Serialize(new { albumIds = new[] { albumId }, size = 1000, page, withExif = true });
            using var doc = await GetJsonAsync("/search/metadata", ct, body);
            if (!doc.RootElement.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Object) break;
            if (assets.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array) AddAssets(items, list);
            if (string.IsNullOrEmpty(Str(assets, "nextPage"))) break;
        }
        return list;
    }

    private static void AddAssets(JsonElement assets, List<ImmichAsset> list)
    {
        foreach (var asset in assets.EnumerateArray())
        {
            if (Str(asset, "id") is { } id && Str(asset, "originalFileName") is { } name)
            {
                var description = asset.TryGetProperty("exifInfo", out var exif) && exif.ValueKind == JsonValueKind.Object
                    ? Str(exif, "description") : null;
                list.Add(new ImmichAsset(id, name, description ?? Str(asset, "description")));
            }
        }
    }

    /// <summary>Streams the original PNG. The caller disposes the stream.</summary>
    public async Task<Stream> OpenOriginalAsync(string assetId, CancellationToken ct = default)
    {
        if (!IsId(assetId)) throw new ImmichException("Immich did not return a valid ID.");
        var response = await SendAsync("/assets/" + assetId + "/original", ct, retryNotFound: true);
        return new ResponseStream(response, await response.Content.ReadAsStreamAsync(ct));
    }

    private async Task<JsonDocument> GetJsonAsync(string path, CancellationToken ct, string? postBody = null)
    {
        using var response = await SendAsync(path, ct, postBody: postBody);
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        try
        {
            return await JsonDocument.ParseAsync(body, cancellationToken: ct);
        }
        catch (JsonException e)
        {
            throw new ImmichException("Immich returned an unexpected response.", e);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string path, CancellationToken ct, bool retryNotFound = false, string? postBody = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage? response = null;
            try
            {
                using var request = new HttpRequestMessage(postBody is null ? HttpMethod.Get : HttpMethod.Post, Server + "/api" + path);
                if (postBody is not null) request.Content = new StringContent(postBody, System.Text.Encoding.UTF8, "application/json");
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.IsSuccessStatusCode) return response;

                var status = response.StatusCode;
                var temporary = status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                    or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
                    || (retryNotFound && status == HttpStatusCode.NotFound);
                if (!temporary || attempt >= 3)
                {
                    var hint = status == HttpStatusCode.Unauthorized
                        ? " Immich did not accept the API key: check it was copied in full, has not been deleted, and was made on this same Immich server."
                        : status == HttpStatusCode.Forbidden
                            ? " The key is valid but lacks permission. It needs user.read, album.read, asset.read and asset.download."
                            : "";
                    throw new ImmichException($"Immich {(postBody is null ? "GET" : "POST")} {path} failed (HTTP {(int)status}).{hint}");
                }
            }
            catch (HttpRequestException e)
            {
                if (attempt >= 3)
                {
                    throw new ImmichException("Could not reach Immich. Check the server address and your connection.", e);
                }
            }
            catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
            {
                if (attempt >= 3) throw new ImmichException("Immich took too long to answer.", e);
            }
            response?.Dispose();
            await Task.Delay(TimeSpan.FromSeconds(1 << attempt), ct);
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    public void Dispose() => _http.Dispose();

    /// <summary>Keeps the response alive until the body has been read.</summary>
    private sealed class ResponseStream(HttpResponseMessage response, Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
