using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.BreadTTS;

namespace Streaik.Gateway.Tests;

public sealed class BreadTTSTests
{
    private static readonly (string, string) Key = ("X-Breadtts-Key", "fixture-bread-key");

    [Fact]
    public async Task Discovers_models_and_mints_only_a_short_lived_transcription_token()
    {
        var expires = DateTimeOffset.UtcNow.AddSeconds(60).ToUnixTimeSeconds();
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.breadtts.com", request.Host);
            Assert.Equal("Bearer fixture-bread-key", request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey(Key.Item1));
            if (request.Path == "/v1/models") return FixtureHost.Json("""{"data":[{"id":"bread-1","languages":["en"]},{"id":"bread-premium-2"},{"id":"bread-stt-1"}]}""");
            Assert.Equal("/v1/realtime/token", request.Path);
            Assert.Empty(request.Body!.AsObject());
            return FixtureHost.Json($$"""{"token":"rt_fixture","expires_at":{{expires}},"url":"wss://api.breadtts.com/v1/audio/transcriptions/stream?token=rt_fixture"}""", HttpStatusCode.Created);
        }, configureHost: b => b.Services.AddBreadTTS(), additionalHttpClients: ["breadtts"]);
        using var models = await host.GetAsync("/v1/models", Key);
        var catalog = JsonNode.Parse(await GatewayTests.Success(models))!["data"]!.AsArray();
        var transcription = Assert.Single(catalog, row => (string?)row?["id"] == "breadtts/bread-stt-1");
        Assert.Equal("transcription", (string?)transcription!["type"]);
        Assert.Contains(transcription["tags"]!.AsArray(), item => (string?)item == "realtime");
        Assert.Contains(catalog, row => (string?)row?["id"] == "breadtts/bread-premium-2" && (string?)row?["type"] == "speech");

        using var response = await host.PostAsync("/api/realtime/token/breadtts/bread-stt-1", "{}", Key);
        var token = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("rt_fixture", (string?)token["token"]);
        Assert.Equal("wss://api.breadtts.com/v1/audio/transcriptions/stream", (string?)token["url"]);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var invalid = await host.PostAsync("/api/realtime/token/breadtts/bread-1", "{}", Key);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task Keeps_native_speech_chunks_http_streams_and_reported_cost()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1/audio/speech", request.Path);
            Assert.Equal("bread-1", (string?)request.Body!["model"]);
            if ((string?)request.Body["delivery"] == "json")
            {
                Assert.Equal(2, request.Body["input"]!.AsArray().Count);
                Assert.Equal("bread-idempotency", request.Headers["Idempotency-Key"]);
                return FixtureHost.Json("""{"object":"audio.speech","usage":{"cost_usd":0.00001}}""");
            }
            var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) };
            reply.Content.Headers.ContentType = new("audio/mpeg");
            reply.Headers.Add("X-Cost-USD", "0.00001");
            reply.Headers.Add("X-Billable-Characters", "2");
            reply.Headers.Add("X-Resume-Token", "tr_private");
            return reply;
        }, configureHost: b => b.Services.AddBreadTTS(), additionalHttpClients: ["breadtts"]);

        using var native = await host.PostAsync("/v1/audio/speech", """{"model":"breadtts/bread-1","input":["A","B"],"delivery":"json","timestamps":true}""",
            Key, ("Idempotency-Key", "bread-idempotency"));
        Assert.Contains("audio.speech", await GatewayTests.Success(native));
        using var stream = await host.PostAsync("/api/speech/stream", """{"model":"breadtts/bread-1","text":[{"type":"text","text":"AB"}]}""", Key);
        var events = await GatewayTests.Success(stream);
        Assert.Contains("AQIDBA==", events);
        Assert.Contains("\"inputCharacters\":2", events);
        Assert.Contains("\"cost\":0.00001", events);
        Assert.DoesNotContain("tr_private", events);
        Assert.Equal(true, (bool?)host.Requests.Last().Body!["stream"]);
    }

    [Fact]
    public async Task Passes_through_native_subtitles_and_maps_normalized_batch_transcripts()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.StartsWith("/v1/audio/transcriptions", request.Path);
            Assert.True(request.ContentLength > 0);
            if (request.RawBody?.Contains("srt", StringComparison.Ordinal) == true) return new(HttpStatusCode.OK)
                { Content = new StringContent("1\n00:00:00,000 --> 00:00:01,000\nHello\n", Encoding.UTF8, "application/x-subrip") };
            Assert.Contains("bread-stt-1", request.RawBody);
            Assert.Contains("vocabulary", request.RawBody);
            var response = FixtureHost.Json("""{"text":"Hi","duration":1.2,"segments":[{"start":0,"end":1.2,"text":"Hi"}]}""");
            response.Headers.Add("X-Cost-USD", "0.00014");
            return response;
        }, configureHost: b => b.Services.AddBreadTTS(), additionalHttpClients: ["breadtts"]);
        using var response = await host.PostAsync("/api/transcriptions", """{"model":"breadtts/bread-stt-1","audio":"AQID","mediaType":"audio/wav","providerOptions":{"breadtts":{"vocabulary":["Streaik"]}}}""", Key);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("Hi", (string?)result["text"]);
        Assert.Equal(0.00014m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);

        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3]), "file", "audio.wav");
        form.Add(new StringContent("breadtts/bread-stt-1"), "model");
        form.Add(new StringContent("srt"), "response_format");
        using var subtitles = await host.PostFormAsync("/v1/audio/transcriptions", form, Key);
        Assert.Equal("application/x-subrip", subtitles.Content.Headers.ContentType?.MediaType);
        Assert.Contains("00:00:01,000", await GatewayTests.Success(subtitles));
    }
}
