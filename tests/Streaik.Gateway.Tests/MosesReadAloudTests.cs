using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class MosesReadAloudTests
{
    private static readonly (string, string) MosesKey = ("X-Moses-Key", "mk_fixture");
    private static readonly (string, string) ReadAloudKey = ("X-Readaloudai-Key", "rtts_fixture");

    [Fact]
    public async Task Moses_discovers_voices_and_reuses_HTTP_speech_chat_and_native_subtitles()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("moses-ai.com", request.Host);
            Assert.Equal("Bearer mk_fixture", request.Headers["Authorization"]);
            if (request.Path == "/tts/v1/voices")
                return FixtureHost.Json("""{"voices":[{"id":"german/juergen","label":"Jürgen","language":"de"}]}""");
            if (request.Path == "/tts/v1/audio/speech")
            {
                Assert.Equal("tts", (string?)request.Body!["model"]);
                Assert.Equal("german/juergen", (string?)request.Body["voice"]);
                Assert.Equal(false, (bool?)request.Body["normalize"]);
                return Audio();
            }
            Assert.Equal("/stt/v1/audio/transcriptions", request.Path);
            if (request.RawBody!.Contains("srt", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = new StringContent("1\n00:00:00,000 --> 00:00:01,000\nHallo\n", Encoding.UTF8, "application/x-subrip") };
            Assert.Contains("timestamp_granularities[]", request.RawBody);
            Assert.Contains("ai_detection", request.RawBody);
            return FixtureHost.Json("""{"text":"Hallo","language":"de","duration":1,"ai_speech":{"verdict":"real"},"words":[{"word":"Hallo","start":0,"end":1}]}""");
        }, configureHost: b => b.Services.AddMoses(), additionalHttpClients: ["moses"]);

        using var models = await host.GetAsync("/v1/models", MosesKey);
        var catalog = JsonNode.Parse(await GatewayTests.Success(models))!["data"]!.AsArray();
        Assert.Contains(catalog, row => (string?)row?["id"] == "moses/tts/german/juergen");
        Assert.DoesNotContain(catalog.Where(row => ((string?)row?["id"])?.StartsWith("moses/", StringComparison.Ordinal) == true),
            row => row?["tags"]?.AsArray().Any(tag => (string?)tag == "realtime") == true);
        using var speech = await host.PostAsync("/api/speech/stream", """{"model":"moses/tts/german/juergen","text":[{"type":"text","text":"Hallo"}],"providerOptions":{"moses":{"normalize":false}}}""", MosesKey);
        Assert.Contains("AQIDBA==", await GatewayTests.Success(speech));
        using var chat = await host.PostAsync("/api/chat", """{"model":"moses/tts/german/juergen","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hallo"}]}],"providerMetadata":{"moses":{"normalize":false}}}""", MosesKey);
        Assert.Contains("AQIDBA==", await GatewayTests.Success(chat));
        using var transcript = await host.PostAsync("/api/transcriptions", """{"model":"moses/stt","audio":"AQID","mediaType":"audio/wav","providerOptions":{"moses":{"ai_detection":true,"timestamp_granularities":["word"]}}}""", MosesKey);
        var batch = JsonNode.Parse(await GatewayTests.Success(transcript))!;
        Assert.Equal("real", (string?)batch["providerMetadata"]!["moses"]!["ai_speech"]!["verdict"]);
        using var form = FileForm("moses/stt");
        form.Add(new StringContent("srt"), "response_format");
        using var subtitles = await host.PostFormAsync("/v1/audio/transcriptions", form, MosesKey);
        Assert.Equal("application/x-subrip", subtitles.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Hallo", await GatewayTests.Success(subtitles));
    }

    [Theory]
    [InlineData("ws://api.readaloudai.org/tts", "short-lived")]
    [InlineData("wss://api.readaloudai.org.invalid/tts", "short-lived")]
    [InlineData("wss://api.readaloudai.org/tts?token=other", "short-lived")]
    [InlineData("wss://api.readaloudai.org/tts", "rtts_fixture")]
    public async Task ReadAloud_broker_rejects_untrusted_leases_without_exposing_credentials(string url, string accessToken)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/tts/authorize", request.Path);
            Assert.Equal("live", (string?)request.Body!["engine"]);
            return FixtureHost.Json(System.Text.Json.JsonSerializer.Serialize(new { token = accessToken, url }));
        }, configureHost: b => b.Services.AddReadAloudAI(), additionalHttpClients: ["readaloudai"]);
        using var response = await host.PostAsync("/api/realtime/token/readaloudai/live", "{}", ReadAloudKey);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var error = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("rtts_fixture", error);
        Assert.DoesNotContain(accessToken, error);
    }

    [Fact]
    public async Task ReadAloud_uses_native_voice_tiers_broker_and_fixed_host_batch_STT()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.readaloudai.org", request.Host);
            switch (request.Path)
            {
                case "/v1/voices":
                    Assert.Equal("rtts_fixture", request.Headers["xi-api-key"]);
                    return FixtureHost.Json("""{"voices":[{"voice_id":"aria","name":"Aria","tier":"live"},{"voice_id":"studio_voice","labels":{"tier":"studio"}},{"voice_id":"unknown","tier":"unknown"}]}""");
                case "/tts/authorize":
                    Assert.Equal("rtts_fixture", (string?)request.Body!["key"]);
                    Assert.Equal("studio", (string?)request.Body["engine"]);
                    return FixtureHost.Json("""{"token":"ephemeral-fixture","url":"wss://api.readaloudai.org/tts"}""");
                case "/v1/audio/speech":
                    Assert.Equal("Bearer rtts_fixture", request.Headers["Authorization"]);
                    Assert.Equal("aria", (string?)request.Body!["voice"]);
                    Assert.Equal("opus", (string?)request.Body["response_format"]);
                    return Audio();
                case "/v1/speech-to-text":
                    Assert.Equal("rtts_fixture", request.Headers["xi-api-key"]);
                    Assert.Contains("scribe_v3", request.RawBody);
                    Assert.Contains("language_code", request.RawBody);
                    return FixtureHost.Json("""{"text":"Hi","language_code":"eng","audio_duration_secs":1.25,"words":[{"text":"Hi","start":0,"end":1.25}]}""");
                default: throw new InvalidOperationException(request.Path);
            }
        }, configureHost: b => b.Services.AddReadAloudAI(), additionalHttpClients: ["readaloudai"]);

        using var models = await host.GetAsync("/v1/models", ReadAloudKey);
        var catalog = JsonNode.Parse(await GatewayTests.Success(models))!["data"]!.AsArray();
        Assert.Contains(catalog, row => (string?)row?["id"] == "readaloudai/studio/studio_voice");
        Assert.DoesNotContain(catalog, row => ((string?)row?["id"])?.EndsWith("/unknown", StringComparison.Ordinal) == true);
        using var token = await host.PostAsync("/api/realtime/token/readaloudai/studio/studio_voice", "{}", ReadAloudKey);
        var lease = await GatewayTests.Success(token);
        Assert.Contains("ephemeral-fixture", lease);
        Assert.DoesNotContain("rtts_fixture", lease);
        Assert.True(token.Headers.CacheControl?.NoStore);
        using var speech = await host.PostAsync("/v1/audio/speech", """{"model":"readaloudai/live/aria","input":"Hi","voice":"ignored","response_format":"opus"}""", ReadAloudKey);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await speech.Content.ReadAsByteArrayAsync());
        using var form = FileForm("readaloudai/speech-to-text");
        form.Add(new StringContent("eng"), "language");
        form.Add(new StringContent("verbose_json"), "response_format");
        using var transcription = await host.PostFormAsync("/v1/audio/transcriptions", form, ReadAloudKey);
        var result = JsonNode.Parse(await GatewayTests.Success(transcription))!;
        Assert.Equal(1.25, (double?)result["duration"]);
        Assert.Equal("Hi", (string?)result["words"]![0]!["word"]);
        Assert.Equal("eng", (string?)result["language_code"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadAloud_native_transcription_follows_only_same_origin_303(bool trusted)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.readaloudai.org", request.Host);
            if (request.Path == "/stt/authorize")
            {
                Assert.Equal("rtts_fixture", (string?)request.Body!["key"]);
                return FixtureHost.Json("""{"token":"stt-ephemeral","url":"https://api.readaloudai.org"}""");
            }
            Assert.Equal("Bearer stt-ephemeral", request.Headers["Authorization"]);
            if (request.Path == "/v1/stt")
            {
                Assert.Contains("diarize", request.RawBody);
                var redirect = new HttpResponseMessage(HttpStatusCode.SeeOther);
                redirect.Headers.Location = new(trusted ? "/fixture-result" : "https://untrusted.invalid/fixture-result", UriKind.RelativeOrAbsolute);
                return redirect;
            }
            Assert.Equal("/fixture-result", request.Path);
            return FixtureHost.Json("""{"text":"Hi","duration":1,"speakers":{"count":1,"utterances":[{"speaker":0,"text":"Hi","start":0,"end":1}]}}""");
        }, configureHost: b => b.Services.AddReadAloudAI(), additionalHttpClients: ["readaloudai"]);
        using var response = await host.PostAsync("/api/transcriptions", """{"model":"readaloudai/speech-to-text","audio":"AQID","mediaType":"audio/wav","providerOptions":{"readaloudai":{"diarize":true}}}""", ReadAloudKey);
        if (trusted) Assert.Contains("utterances", await GatewayTests.Success(response));
        else Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(trusted ? 3 : 2, host.Requests.Count);
    }

    private static MultipartFormDataContent FileForm(string model)
    {
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3]), "file", "audio.wav");
        form.Add(new StringContent(model), "model");
        return form;
    }

    private static HttpResponseMessage Audio()
    {
        var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) };
        reply.Content.Headers.ContentType = new("audio/mpeg");
        return reply;
    }
}
