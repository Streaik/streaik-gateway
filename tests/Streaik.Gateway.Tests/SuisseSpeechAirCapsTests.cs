using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class SuisseSpeechAirCapsTests
{
    private const string SuisseKey = "sv_test_server_fixture";
    private const string AirKey = "aircaps_sk_server_fixture";
    private const string SuisseToken = "sat_0123456789_abcdefghijklmnopqrstu";
    private const string AirToken = "aircaps_rt_fixture";

    [Fact]
    public async Task Discovery_keeps_only_the_supported_media_and_account_voice_models()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/capabilities" => FixtureHost.Json("""
                {"agent":{"enabled_for_your_account":true},"text_to_speech":{"models":[{"id":"studio","modes":["batch"]},{"id":"swift","modes":[{"id":"realtime"}]}]}}
                """),
            "/v1/tts/voices" => FixtureHost.Json("""{"voices":[{"id":"anna","name":"Anna"}],"languages":[],"formats":[],"default_voice":"anna"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var models = await host.GetAsync("/v1/models");
        var catalog = (await Read(models))["data"]!.AsArray();
        Assert.Contains(catalog, item => (string?)item?["id"] == "suissespeech/studio/anna" && (string?)item["type"] == "speech");
        Assert.Contains(catalog, item => (string?)item?["id"] == "suissespeech/voice-agent-realtime" && (string?)item["type"] == "audio");
        Assert.DoesNotContain(catalog, item => ((string?)item?["id"])?.StartsWith("suissespeech/swift", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(catalog, item => (string?)item?["id"] is "suissespeech/text-to-speech-realtime" or "suissespeech/speech-to-text-realtime");
        Assert.Contains(catalog, item => (string?)item?["id"] == "aircapsai/aircaps-live-1" && (string?)item["type"] == "transcription");
        Assert.Contains(catalog, item => (string?)item?["id"] == "aircapsai/a5s-streaming-v1" && (string?)item["type"] == "transcription");
        Assert.All(host.Requests, request => Assert.Equal(SuisseKey, request.Headers["X-API-Key"]));
    }

    [Fact]
    public async Task The_existing_broker_returns_only_short_lived_credentials()
    {
        var expiry = DateTimeOffset.UtcNow.AddSeconds(50);
        await using var host = await Start(request =>
        {
            if (request.Path == "/v1/agent/tokens")
            {
                Assert.Equal(SuisseKey, request.Headers["X-API-Key"]);
                Assert.True((bool?)request.Body?["lock"]);
                Assert.Equal("bern", (string?)request.Body?["session"]?["dialect"]);
                return FixtureHost.Json(new JsonObject { ["token"] = SuisseToken, ["expires_at"] = expiry.ToString("O"), ["expires_in"] = 50,
                    ["internal"] = SuisseKey }.ToJsonString(), HttpStatusCode.Created);
            }
            Assert.Equal("/v1/realtime/token", request.Path);
            Assert.Equal("Bearer " + AirKey, request.Headers["Authorization"]);
            Assert.Equal(60, (int?)request.Body?["expires_in"]);
            return FixtureHost.Json(new JsonObject { ["object"] = "realtime_token", ["token"] = AirToken, ["expires_at"] = expiry.ToString("O"),
                ["expires_in"] = 50 }.ToJsonString(), HttpStatusCode.Created);
        });
        using var suisse = await host.PostAsync("/api/realtime/token/suissespeech/voice-agent-realtime", """
            {"sessionConfig":{"providerOptions":{"suissespeech":{"session":{"dialect":"bern"},"lock":true}}}}
            """);
        Assert.True(suisse.Headers.CacheControl?.NoStore == true);
        var speech = await Read(suisse);
        Assert.Equal(SuisseToken, (string?)speech["token"]);
        Assert.Equal("wss://api.suisse-speech.ch/v1/agent/stream", (string?)speech["url"]);
        Assert.DoesNotContain(SuisseKey, speech.ToJsonString());
        using var air = await host.PostAsync("/api/realtime/token/aircapsai/aircaps-live-1", "{}");
        Assert.True(air.Headers.CacheControl?.NoStore == true);
        var stt = await Read(air);
        Assert.Equal(AirToken, (string?)stt["token"]);
        Assert.Equal("wss://api.aircaps.com/v1/realtime", (string?)stt["url"]);
        using var invalid = await host.PostAsync("/api/realtime/token/aircapsai/a5s-async-v1", "{}");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Suisse_batch_speech_and_transcription_preserve_native_metadata()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(SuisseKey, request.Headers["X-API-Key"]);
            if (request.Path == "/v1/tts")
            {
                Assert.Equal("studio", (string?)request.Body?["model"]);
                Assert.Equal("anna", (string?)request.Body?["voice"]);
                Assert.Equal("bern", (string?)request.Body?["dialect"]);
                Assert.Equal("Grüezi", (string?)request.Body?["text"]);
                return FixtureHost.Json("""
                    {"request_id":"req_fixture","marks":[{"name":"x","offset_seconds":0.01}],"audio":{"data":"AQIDBA==","encoding":"mp3","media_type":"audio/mpeg","sample_rate_hz":44100,"duration_seconds":0.2}}
                    """);
            }
            Assert.Equal("/v1/stt", request.Path);
            Assert.Contains("name=audio", request.RawBody);
            Assert.Contains("de-CH-bern", request.RawBody);
            return FixtureHost.Json("""
                {"text":"Grüezi","lang":"de-CH-bern","duration_s":1.2,"words":[{"w":"Grüezi","start":0.1,"end":0.3,"conf":0.9}],"variety":{"spoken":"swiss_german"}}
                """);
        });
        using var speech = await host.PostAsync("/api/speech", """
            {"model":"suissespeech/studio/anna","text":"Grüezi","providerOptions":{"suissespeech":{"dialect":"bern","output":"json"}}}
            """);
        var audio = await Read(speech);
        Assert.Equal("AQIDBA==", (string?)audio["audio"]?["base64"]);
        Assert.Equal("req_fixture", (string?)audio["providerMetadata"]?["suissespeech"]?["request_id"]);
        using var stt = await host.PostAsync("/api/transcriptions", """
            {"model":"suissespeech/speech-to-text-batch","audio":"AQIDBA==","mediaType":"audio/mpeg","providerOptions":{"suissespeech":{"lang":"de-CH-bern"}}}
            """);
        var transcript = await Read(stt);
        Assert.Equal("Grüezi", (string?)transcript["text"]);
        Assert.Equal(1.2, (double?)transcript["durationInSeconds"]);
        Assert.Equal("swiss_german", (string?)transcript["providerMetadata"]?["suissespeech"]?["variety"]?["spoken"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AirCaps_captures_the_completed_result_before_deleting_only_its_own_upload(bool deleted)
    {
        var calls = new List<string>();
        const string job = "/v1/transcripts/tr_server_created";
        await using var host = await Start(request =>
        {
            Assert.Equal("Bearer " + AirKey, request.Headers["Authorization"]);
            calls.Add(request.Method + " " + request.Path);
            if (request.Method == "POST")
            {
                Assert.Equal("/v1/transcribe?wait=10", request.Path);
                Assert.Contains("name=file", request.RawBody);
                Assert.DoesNotContain("tr_caller_owned", request.RawBody);
                return FixtureHost.Json("""{"id":"tr_server_created","status":"processing"}""", HttpStatusCode.Accepted);
            }
            if (request.Method == "GET") return FixtureHost.Json("""
                {"id":"tr_server_created","status":"completed","text":"complete","audio_duration":0.8,"language_code":"en","utterances":[{"speaker":"speaker_0","text":"complete","start":0,"end":0.7}]}
                """);
            Assert.Equal(job, request.Path);
            return deleted ? FixtureHost.Json("""{"id":"tr_server_created","deleted":true}""") : FixtureHost.Json("{}", HttpStatusCode.ServiceUnavailable);
        });
        using var file = new ByteArrayContent([1, 2, 3, 4]);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
        using var form = new MultipartFormDataContent { { file, "file", "clip.mp3" }, { new StringContent("aircapsai/a5s-async-v1"), "model" },
            { new StringContent("tr_caller_owned"), "id" } };
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form);
        var result = await Read(response);
        Assert.Equal("complete", (string?)result["text"]);
        Assert.Equal("speaker_0", (string?)result["utterances"]?[0]?["speaker"]);
        Assert.Equal(deleted, (bool?)result["providerMetadata"]?["aircapsai"]?["cleanup"]?["deleted"]);
        Assert.Equal(new[] { "POST /v1/transcribe?wait=10", "GET " + job + "?wait=10", "DELETE " + job }, calls);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond) => FixtureHost.StartAsync(respond,
        headerAuth: false, additionalHttpClients: ["suissespeech", "aircapsai"], configureHost: builder =>
        {
            builder.Configuration["Providers:suissespeech:ApiKey"] = SuisseKey;
            builder.Configuration["Providers:aircapsai:ApiKey"] = AirKey;
            builder.Services.AddSuisseSpeech().AddAirCapsAI();
        });

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
