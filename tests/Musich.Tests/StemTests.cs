using System.Net;
using System.Text;
using System.Text.Json;
using Musich.Core.Data;
using Musich.Core.Stems;

namespace Musich.Tests;

public class StemTests
{
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private sealed class FakeStemDeck : HttpMessageHandler
    {
        public int Polls;
        public int PollsBeforeDone = 2;
        public string FinalStatus = "done";
        public string? Url0;
        public bool Gone;
        public int Uploads;
        public byte[]? Uploaded;
        public Dictionary<string, byte[]> Stems = new() { ["vocals"] = [1, 1, 1], ["drums"] = [2, 2], ["bass"] = [3], ["other"] = [4, 4, 4, 4] };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            HttpResponseMessage Json(object body, HttpStatusCode code = HttpStatusCode.OK) =>
                new(code) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

            if (request.Method == HttpMethod.Post && path == "/api/jobs")
            {
                Uploads++;
                Uploaded = await request.Content!.ReadAsByteArrayAsync(ct);
                Assert.Contains("filename=", request.Content.Headers.ContentType!.ToString() + Encoding.ASCII.GetString(Uploaded, 0, Math.Min(300, Uploaded.Length)));
                return Json(new { job_id = "job-1" });
            }
            if (path == "/api/jobs/job-1")
            {
                if (Gone) return Json(new { detail = "no such job" }, HttpStatusCode.NotFound);
                Polls++;
                if (FinalStatus != "done") return Json(new { status = FinalStatus, error = "model crashed" });
                if (Polls <= PollsBeforeDone) return Json(new { status = "running", stage = "Separating vocals" });
                return Json(new
                {
                    status = "done",
                    stems = Stems.Keys.Select(n => new { url = Url0 ?? $"/api/jobs/job-1/stems/{n}.wav" }.url is { } u && Url0 is not null ? u : $"/api/jobs/job-1/stems/{n}.wav").Select(u => new { url = u }),
                });
            }
            const string prefix = "/api/jobs/job-1/stems/";
            if (path.StartsWith(prefix) && path.EndsWith(".wav"))
            {
                var name = path[prefix.Length..^4];
                if (!Stems.TryGetValue(name, out var bytes)) return new HttpResponseMessage(HttpStatusCode.NotFound);
                var content = new ByteArrayContent(bytes);
                content.Headers.ContentType = new("audio/wav");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static (StemService Service, MusichDb Db, FakeStemDeck Fake) Make(FakeStemDeck? fake = null, MusichDb? db = null)
    {
        fake ??= new FakeStemDeck();
        db ??= new MusichDb(":memory:");
        return (new StemService(db, new BlobCrypto(db), () => new StemDeckClient("https://stemdeck.example.com", fake)), db, fake);
    }

    private static readonly Func<Task<byte[]>> Mp3 = () => Task.FromResult(new byte[] { 9, 9, 9 });

    [Theory]
    [InlineData("https://stemdeck.example.com/", "https://stemdeck.example.com")]
    [InlineData("http://192.168.1.5:8080/sd", "http://192.168.1.5:8080/sd")]
    [InlineData("ftp://x", null)]
    [InlineData("https://host/with space", null)]
    [InlineData("not a url", null)]
    public void ValidatesTheAddress(string input, string? expected) =>
        Assert.Equal(expected, StemDeckClient.NormalizeUrl(input));

    [Fact]
    public async Task RunsAJobFromUploadToSavedStems()
    {
        var (service, db, fake) = Make();
        Assert.Equal(StemStates.Idle, service.Get(Hash).State);

        var state = await service.AdvanceAsync(Hash, true, Mp3);
        Assert.Equal(StemStates.Working, state.State);
        Assert.Equal(1, fake.Uploads);

        state = await service.AdvanceAsync(Hash, false, Mp3);
        Assert.Equal("Separating vocals", state.Message);
        Assert.Empty(state.Stems);
        await service.AdvanceAsync(Hash, false, Mp3);
        state = await service.AdvanceAsync(Hash, false, Mp3);

        Assert.Equal(StemStates.Done, state.State);
        Assert.Equal(["bass", "drums", "other", "vocals"], state.Stems.Order().ToArray());
        Assert.Equal(new byte[] { 1, 1, 1 }, service.GetStem(Hash, "vocals")!.Value.Audio);
        Assert.Equal("wav", service.GetStem(Hash, "vocals")!.Value.Extension);
        Assert.Null(service.GetStem(Hash, "nothing"));
        Assert.Equal(1, fake.Uploads);
        Assert.True(db.StemBytes() > 0);
        Assert.Empty(service.WorkingHashes());
    }

    [Fact]
    public async Task StemsAreSealedAtRest()
    {
        var (service, db, fake) = Make();
        fake.PollsBeforeDone = 0;
        fake.Stems = new() { ["vocals"] = Enumerable.Repeat((byte)7, 1000).ToArray() };
        await service.AdvanceAsync(Hash, true, Mp3);
        await service.AdvanceAsync(Hash, false, Mp3);
        var stored = db.GetStemFile(Hash, "vocals")!.Value.Data;
        Assert.NotEqual(Enumerable.Repeat((byte)7, 1000).ToArray(), stored.Skip(28).ToArray());
        Assert.Equal(1000, service.GetStem(Hash, "vocals")!.Value.Audio.Length);
        stored[40] ^= 1;
        db.PutStemFile(Hash, "vocals", "wav", stored);
        Assert.ThrowsAny<Exception>(() => service.GetStem(Hash, "vocals"));
    }

    [Fact]
    public async Task ResumesAfterARestart()
    {
        var (service, db, fake) = Make();
        await service.AdvanceAsync(Hash, true, Mp3);
        Assert.Equal([Hash], service.WorkingHashes());

        var (again, _, _) = Make(fake, db);          // a new process, same database
        Assert.Equal(StemStates.Working, again.Get(Hash).State);
        await again.AdvanceAsync(Hash, false, Mp3);
        await again.AdvanceAsync(Hash, false, Mp3);
        Assert.Equal(StemStates.Done, (await again.AdvanceAsync(Hash, false, Mp3)).State);
        Assert.Equal(1, fake.Uploads);
    }

    [Fact]
    public async Task StartingTwiceDoesNotUploadTwice()
    {
        var (service, _, fake) = Make();
        await service.AdvanceAsync(Hash, true, Mp3);
        await service.AdvanceAsync(Hash, true, Mp3);
        Assert.Equal(1, fake.Uploads);
    }

    [Fact]
    public async Task ReportsAFailedJobAndAllowsTryingAgain()
    {
        var (service, _, fake) = Make();
        fake.FinalStatus = "error";
        await service.AdvanceAsync(Hash, true, Mp3);
        var state = await service.AdvanceAsync(Hash, false, Mp3);
        Assert.Equal(StemStates.Failed, state.State);
        Assert.Equal("StemDeck: model crashed", state.Message);

        fake.FinalStatus = "done";
        fake.Polls = 0;
        await service.AdvanceAsync(Hash, true, Mp3);
        Assert.Equal(2, fake.Uploads);
        Assert.Equal(StemStates.Working, service.Get(Hash).State);
    }

    [Fact]
    public async Task AJobStemDeckForgotIsFailed()
    {
        var (service, _, fake) = Make();
        await service.AdvanceAsync(Hash, true, Mp3);
        fake.Gone = true;
        var state = await service.AdvanceAsync(Hash, false, Mp3);
        Assert.Equal(StemStates.Failed, state.State);
        Assert.Contains("no longer has", state.Message);
    }

    [Fact]
    public async Task AnUnexpectedStemUrlIsRefused()
    {
        var (service, _, fake) = Make();
        fake.PollsBeforeDone = 0;
        fake.Url0 = "http://evil.example.com/x.wav";
        await service.AdvanceAsync(Hash, true, Mp3);
        var state = await service.AdvanceAsync(Hash, false, Mp3);
        Assert.Equal(StemStates.Failed, state.State);
        Assert.Contains("unrecognized", state.Message);
    }

    [Fact]
    public async Task NotConfiguredExplainsWhatToDo()
    {
        using var db = new MusichDb(":memory:");
        var service = new StemService(db, new BlobCrypto(db), () => null);
        var error = await Assert.ThrowsAsync<StemException>(() => service.AdvanceAsync(Hash, true, Mp3));
        Assert.Contains("StemDeck", error.Message);
    }

    [Fact]
    public async Task OldStemsArePrunedButWorkingJobsAreNot()
    {
        var (service, db, fake) = Make();
        fake.PollsBeforeDone = 0;
        await service.AdvanceAsync(Hash, true, Mp3);
        Assert.Equal(0, service.Prune(-1));          // still working
        await service.AdvanceAsync(Hash, false, Mp3);
        Assert.Equal(0, service.Prune(30));
        Assert.Equal(1, service.Prune(-1));
        Assert.Equal(StemStates.Idle, service.Get(Hash).State);
        Assert.Equal(0, db.StemBytes());
    }

    [Fact]
    public async Task DownloadRejectsNonAudio()
    {
        var handler = new FakeStemDeck { Stems = new() { ["vocals"] = [1] } };
        using var client = new StemDeckClient("https://stemdeck.example.com", new RewriteType(handler));
        await Assert.ThrowsAsync<StemException>(() => client.DownloadAsync("job-1", new RemoteStem("vocals", "wav")));
    }

    private sealed class RewriteType(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            response.Content.Headers.ContentType = new("text/html");
            return response;
        }
    }
}
