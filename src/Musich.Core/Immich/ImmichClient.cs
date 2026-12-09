using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Musich.Core.Immich;

public sealed class ImmichException(string message, Exception? inner = null) : Exception(message, inner);

public sealed record ImmichAsset(string Id, string FileName);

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

    /// <summary>The single owned album called "Music", if there is one.</summary>
    public async Task<string?> FindMusicAlbumAsync(string ownerId, CancellationToken ct = default)
    {
        using var doc = await GetJsonAsync("/albums", ct);
        var matches = new List<string>();
        foreach (var album in doc.RootElement.EnumerateArray())
        {
            if (Str(album, "albumName") != "Music") continue;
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
            _ => throw new ImmichException("More than one owned Immich album is named Music. Keep one."),
        };
    }

    public async Task<IReadOnlyList<ImmichAsset>> GetAlbumAssetsAsync(string albumId, CancellationToken ct = default)
    {
        using var doc = await GetJsonAsync("/albums/" + albumId, ct);
        var list = new List<ImmichAsset>();
        if (doc.RootElement.TryGetProperty("assets", out var assets))
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (Str(asset, "id") is { } id && Str(asset, "originalFileName") is { } name)
                {
                    list.Add(new ImmichAsset(id, name));
                }
            }
        }
        return list;
    }

    /// <summary>Streams the original PNG. The caller disposes the stream.</summary>
    public async Task<Stream> OpenOriginalAsync(string assetId, CancellationToken ct = default)
    {
        if (!IsId(assetId)) throw new ImmichException("Immich did not return a valid ID.");
        var response = await SendAsync("/assets/" + assetId + "/original", ct, retryNotFound: true);
        return new ResponseStream(response, await response.Content.ReadAsStreamAsync(ct));
    }

    private async Task<JsonDocument> GetJsonAsync(string path, CancellationToken ct)
    {
        using var response = await SendAsync(path, ct);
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

    private async Task<HttpResponseMessage> SendAsync(string path, CancellationToken ct, bool retryNotFound = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage? response = null;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, Server + "/api" + path);
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.IsSuccessStatusCode) return response;

                var status = response.StatusCode;
                var temporary = status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                    or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
                    || (retryNotFound && status == HttpStatusCode.NotFound);
                if (!temporary || attempt >= 3)
                {
                    var hint = status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                        ? " Check the API key permissions."
                        : "";
                    throw new ImmichException($"Immich GET {path} failed (HTTP {(int)status}).{hint}");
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
