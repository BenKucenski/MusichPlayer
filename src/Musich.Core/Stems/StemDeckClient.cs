using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Musich.Core.Stems;

public sealed record RemoteStem(string Name, string Extension);
public sealed record RemoteJob(string Status, string Stage, string Error, IReadOnlyList<RemoteStem>? Stems, bool Malformed);

/// <summary>Client for the StemDeck separation service (the same API the web app and BereanFruit use).</summary>
public sealed partial class StemDeckClient : IDisposable
{
    private static readonly HttpMessageHandler SharedHandler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
    private readonly HttpClient _http;

    public StemDeckClient(string url, HttpMessageHandler? handler = null)
    {
        Url = NormalizeUrl(url) ?? throw new StemException("Enter the StemDeck address, such as https://stemdeck.example.com.");
        _http = new HttpClient(handler ?? SharedHandler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromMinutes(10);
    }

    public string Url { get; }

    [GeneratedRegex(@"^https?://[a-zA-Z0-9.-]+(:[0-9]{1,5})?(/[a-zA-Z0-9._~-]+)*/?$")]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"^[a-zA-Z0-9_-]{1,64}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^([a-z][a-z0-9_-]{0,31})\.(wav|mp3)$")]
    private static partial Regex FilePattern();

    /// <summary>The address without a trailing slash, or null if it is not a plain http(s) address.</summary>
    public static string? NormalizeUrl(string? url)
    {
        url = url?.Trim() ?? "";
        return UrlPattern().IsMatch(url) ? url.TrimEnd('/') : null;
    }

    public async Task<string> StartAsync(byte[] mp3, string filename, CancellationToken ct = default)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(mp3);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
        form.Add(file, "file", filename);
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Post, Url + "/api/jobs") { Content = form }, ct);
        var job = await ReadJsonAsync(response, ct);
        var id = job.RootElement.TryGetProperty("job_id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
        job.Dispose();
        return id is not null && IdPattern().IsMatch(id) ? id : throw new StemException("StemDeck did not return a valid job ID.");
    }

    public async Task<RemoteJob> GetStatusAsync(string job, CancellationToken ct = default)
    {
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, Url + "/api/jobs/" + Uri.EscapeDataString(job)), ct);
        using var doc = await ReadJsonAsync(response, ct);
        var root = doc.RootElement;
        string Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        var status = Str("status");
        if (status != "done") return new RemoteJob(status, Str("stage"), Str("error"), null, false);

        var prefix = "/api/jobs/" + job + "/stems/";
        var stems = new List<RemoteStem>();
        if (root.TryGetProperty("stems", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var stem in list.EnumerateArray())
            {
                var url = stem.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() ?? "" : "";
                var match = url.StartsWith(prefix, StringComparison.Ordinal) ? FilePattern().Match(url[prefix.Length..]) : Match.Empty;
                if (!match.Success) return new RemoteJob(status, "", "", null, Malformed: true);
                stems.Add(new RemoteStem(match.Groups[1].Value, match.Groups[2].Value));
            }
        }
        return new RemoteJob(status, "", "", stems, false);
    }

    public async Task<byte[]> DownloadAsync(string job, RemoteStem stem, CancellationToken ct = default)
    {
        var path = $"/api/jobs/{Uri.EscapeDataString(job)}/stems/{Uri.EscapeDataString(stem.Name)}.{stem.Extension}";
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, Url + path), ct);
        var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        if (type is not ("audio/wav" or "audio/x-wav" or "audio/wave" or "audio/vnd.wave" or "audio/mpeg" or "audio/mp3") || bytes.Length == 0)
        {
            throw new StemException("StemDeck did not return audio for " + stem.Name + ".");
        }
        return bytes;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct);
        }
        catch (HttpRequestException e)
        {
            throw new StemException("Could not reach StemDeck: " + e.Message);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new StemException("StemDeck took too long to answer.");
        }
        if (response.IsSuccessStatusCode) return response;

        var status = (int)response.StatusCode;
        string? detail = null;
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String) detail = d.GetString();
        }
        catch (JsonException)
        {
            // No detail to add.
        }
        response.Dispose();
        throw new StemException($"StemDeck returned HTTP {status}." + (detail is null ? "" : " " + detail), status);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        }
        catch (JsonException)
        {
            throw new StemException("StemDeck did not return a valid job response.");
        }
    }

    public void Dispose() => _http.Dispose();
}
