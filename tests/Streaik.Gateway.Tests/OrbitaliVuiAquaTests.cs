using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class OrbitaliVuiAquaTests
{
    private static readonly (string, string) Aqua = ("X-AquaVoice-Key", "aqk_fixture"), Luna = ("X-VUILabs-Key", "luna-key"), Orb = ("X-Orbitali-Key", "orb_live_fixture");
    private const string Agent = "9dbf0d0b-2b55-45de-8c41-7a2d9b0ce8e9";
    private const string Ticket = "/api/realtime/token/";
    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> handler, bool byok = true)
        => StartAsync(handler, services => services.AddOrbitali().AddVUILabs().AddAquaVoice(byok),
            configureHost: builder =>
            {
                builder.Configuration["Providers:aquavoice:ApiKey"] = "aqk_host";
                builder.Configuration["Providers:orbitali:ApiKey"] = "orb_live_host";
                builder.Configuration["Providers:vuilabs:ApiKey"] = "luna-host";
            }, headerAuth: byok, fixtureProviderSettings: false, additionalHttpClients: ["aquavoice", "vuilabs", "orbitali"]);

    [Fact]
    public async Task Discovery_filters_agents_canonicalizes_Avalon_and_walks_both_voice_sources()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/public/v1/agents" => Json($$"""
                [{"id":"{{Agent}}","name":"Desk","status":"active","serverSecret":"private"},
                 {"id":"d243a618-010a-4a60-bf98-a262333aa131","status":"draft"},{"id":"bad","status":"active"}]
                """),
            "/v1/models" => Json("""{"data":[{"id":"avalon-v1.5"},{"id":"avalon-2"}]}"""),
            "/v1/voices?source=all&model_id=luna-tts-1.5&page_size=100" => Json("""{"voices":[{"voice_id":"one","name":"One"}],"has_more":true,"next_cursor":"a+b&c"}"""),
            "/v1/voices?source=all&model_id=luna-tts-1.5&page_size=100&cursor=a%2Bb%26c" => Json("""{"voices":[{"voice_id":"two","name":"Two"}],"has_more":false}"""),
            "/v1/voices?source=personal&model_id=luna-tts-1.5&page_size=100" => Json("""{"voices":[{"voice_id":"two"},{"voice_id":"mine","name":"Mine"}],"has_more":false}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        var wire = await GatewayTests.Success(await host.GetAsync("/v1/models", Orb, Aqua, Luna));
        var ids = JsonNode.Parse(wire)!["data"]!.AsArray().Select(m => (string)m!["id"]!).ToArray();
        Assert.Equal("orbitali/agents/" + Agent, Assert.Single(ids.Where(id => id.StartsWith("orbitali/"))));
        Assert.DoesNotContain("private", wire);
        Assert.Contains("aquavoice/dictation", ids); Assert.Contains("aquavoice/avalon-2", ids); Assert.DoesNotContain("avalon-v1.5", wire);
        Assert.Equal(4, ids.Count(id => id.StartsWith("vuilabs/")));
        Assert.Contains("vuilabs/luna-tts-1.5/mine", ids);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Orbitali_preserves_signed_regional_url_and_uses_only_selected_key(bool byok)
    {
        var url = $"wss://us-west.orbitali.ai/ws/agents/{Agent}?token=short&region=a%2Bb";
        await using var host = await Start(r =>
        {
            Assert.Equal("/public/v1/agents/" + Agent + "/realtime-sessions", r.Path);
            Assert.Equal("Bearer " + (byok ? Orb.Item2 : "orb_live_host"), r.Headers["Authorization"]);
            Assert.Equal("es-ES", (string?)r.Body!["context"]!["locale"]);
            return Json(JsonSerializer.Serialize(new { token = "short", websocketUrl = url, expiresAt = DateTimeOffset.UtcNow.AddSeconds(55) }));
        }, byok);
        var path = Ticket + "orbitali/agents/" + Agent;
        Assert.False((await host.PostAsync(path, """{"sessionConfig":{"providerOptions":{"orbitali":{"context":{"locale":"bad"}}}}}""", Orb)).IsSuccessStatusCode);
        Assert.Empty(host.Requests);
        using var response = await host.PostAsync(path, """{"sessionConfig":{"providerOptions":{"orbitali":{"context":{"scenario":"law-firms","locale":"es-ES"}}}}}""", Orb);
        var wire = await GatewayTests.Success(response);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal(url, (string?)JsonNode.Parse(wire)!["url"]);
        Assert.DoesNotContain("orb_live_", wire); Assert.DoesNotContain("cost", wire);
    }

    [Theory]
    [InlineData("app")]
    [InlineData("user")]
    public async Task Aqua_mints_only_dictation_secrets_and_binds_only_app_keys(string type)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("Bearer aqk_fixture", r.Headers["Authorization"]);
            if (r.Path == "/v1/me") return Json(JsonSerializer.Serialize(new { credential = new { type, id = "key_test" } }));
            Assert.Equal("/v1/auth/client-secrets", r.Path);
            Assert.Equal(type == "app", r.Body!["end_user"] != null);
            Assert.Equal(60, (int)r.Body["expires_in_seconds"]!);
            return Json(JsonSerializer.Serialize(new { value = "aqcs_short", expires_at = DateTimeOffset.UtcNow.AddSeconds(55) }));
        });
        Assert.False((await host.PostAsync(Ticket + "aquavoice/avalon-2", "{}", Aqua)).IsSuccessStatusCode);
        Assert.Empty(host.Requests);
        var wire = await GatewayTests.Success(await host.PostAsync(Ticket + "aquavoice/dictation", "{}", Aqua));
        Assert.Contains("aqcs_short", wire); Assert.DoesNotContain("aqk_", wire); Assert.DoesNotContain("cost", wire);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Luna_preserves_header_quantity_and_uses_only_documented_controls(bool stream)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/text-to-speech" + (stream ? "/stream" : ""), r.Path);
            Assert.Equal("luna-key", r.Headers["X-API-Key"]); Assert.False(r.Headers.ContainsKey("Authorization"));
            Assert.Equal("one", (string?)r.Body!["voice_id"]); Assert.Equal("luna-tts-1.5", (string?)r.Body["model_id"]);
            Assert.Equal(!stream, r.Body["volume"] != null); Assert.False((bool)r.Body["text_normalization"]!);
            var response = new HttpResponseMessage { Content = new ByteArrayContent([1,2,3,4]) };
            response.Content.Headers.ContentType = new("audio/pcm");
            response.Headers.Add("X-Audio-Sample-Rate", "44100"); response.Headers.Add("X-Audio-Channels", "2");
            response.Headers.Add("X-Audio-Bit-Depth", "16"); response.Headers.Add("X-Luna-Billable-Characters", "14");
            return response;
        });
        var wire = await GatewayTests.Success(await host.PostAsync(stream ? "/api/speech/stream" : "/api/speech", stream
            ? """{"model":"vuilabs/luna-tts-1.5/one","text":[{"text":"Hi"}],"outputFormat":{"type":"pcm"},"providerOptions":{"vuilabs":{"volume":2,"text_normalization":false}}}"""
            : """{"model":"vuilabs/luna-tts-1.5","voice":"one","text":"Hi","outputFormat":"pcm","providerOptions":{"vuilabs":{"volume":2,"text_normalization":false}}}""", Luna));
        Assert.Contains("AQIDBA==", wire); Assert.Contains("44100", wire);
        Assert.Contains("\"billable_characters\":14", wire); Assert.Contains("\"cost\":0.00021", wire);
    }

    [Fact]
    public async Task Luna_rejects_business_errors_and_missing_voice()
    {
        await using var host = await Start(_ => Json("""{"succeed":false,"error_code":10023}"""));
        Assert.False((await host.PostAsync("/api/speech", """{"model":"vuilabs/luna-tts-1.5","text":"Hi"}""", Luna)).IsSuccessStatusCode);
        Assert.Empty(host.Requests);
        Assert.False((await host.PostAsync("/api/speech", """{"model":"vuilabs/luna-tts-1.5/one","text":"Hi"}""", Luna)).IsSuccessStatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Chat_uses_media_results_without_fabricating_Luna_usage()
    {
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/audio/transcriptions") return Json(Diarized);
            Assert.Equal("/v1/text-to-speech", r.Path);
            var response = new HttpResponseMessage { Content = new ByteArrayContent([1, 2, 3]) };
            response.Content.Headers.ContentType = new("audio/wav");
            return response;
        });
        var speech = await GatewayTests.Success(await host.PostAsync("/api/chat", """
            {"model":"vuilabs/luna-tts-1.5/one","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}]}
            """, Luna));
        Assert.Contains("synthesize_speech", speech); Assert.Contains("AQID", speech); Assert.DoesNotContain("\"cost\"", speech);
        var transcript = await GatewayTests.Success(await host.PostAsync("/api/chat", """
            {"model":"aquavoice/avalon-2","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,QUJD"}]}]}
            """, Aqua));
        Assert.Contains("transcribe_audio", transcript); Assert.Contains("spk_1", transcript); Assert.Contains("speaker_confidence", transcript);
    }

    [Fact]
    public async Task Native_routes_preserve_pcm_headers_and_Avalon_job_errors()
    {
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/text-to-speech/stream")
            {
                var response = new HttpResponseMessage { Content = new ByteArrayContent([1,2,3,4]) };
                response.Content.Headers.ContentType = new("audio/pcm");
                response.Headers.Add("X-Audio-Sample-Rate", "48000"); response.Headers.Add("X-Audio-Channels", "2");
                response.Headers.Add("X-Audio-Bit-Depth", "16"); response.Headers.Add("X-Luna-Billable-Characters", "5");
                return response;
            }
            if (r.Path == "/v1/audio/transcription-jobs") return Json("""{"id":"req_2","status":"queued"}""");
            if (r.Path.EndsWith("/req_2")) return Json("""{"id":"req_2","status":"succeeded"}""");
            Assert.EndsWith("/req_2/result", r.Path);
            var expired = Json("""{"error":{"code":"job_result_expired"}}""", HttpStatusCode.Gone);
            expired.Headers.Add("x-should-retry", "false");
            return expired;
        });
        using var audio = await host.PostAsync("/v1/audio/speech", """
            {"model":"vuilabs/luna-tts-1.5/one","input":"Hello","response_format":"pcm","stream_format":"audio"}
            """, Luna);
        Assert.Equal("48000", audio.Headers.GetValues("X-Audio-Sample-Rate").Single());
        Assert.Equal("5", audio.Headers.GetValues("X-Luna-Billable-Characters").Single());
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await audio.Content.ReadAsByteArrayAsync());
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("aquavoice/avalon-2"), "model"); form.Add(new StringContent("true"), "job");
        var file = new ByteArrayContent([1,2]); file.Headers.ContentType = new("audio/wav"); form.Add(file, "file", "test.wav");
        using var result = await host.PostFormAsync("/v1/audio/transcriptions", form, Aqua);
        Assert.Equal(HttpStatusCode.Gone, result.StatusCode); Assert.Contains("job_result_expired", await result.Content.ReadAsStringAsync());
        Assert.Equal("false", result.Headers.GetValues("x-should-retry").Single());
    }

    // Schema fixture supplied for Avalon 2, not a live response.
    private const string Diarized = """
        {"task":"transcribe","language":"en","duration":3.2,"text":"Hello. Hi.",
         "speakers":[{"id":"spk_0","first_seen":0.4},{"id":"spk_1","first_seen":1.8}],
         "turns":[{"speaker":"spk_0","start":0.4,"end":0.9,"text":"Hello.","words":[{"text":"Hello.","start":0.4,"end":0.9,"speaker_confidence":0.97,"overlap":false}]},
                  {"speaker":"spk_1","start":1.8,"end":2.2,"text":"Hi.","words":[{"text":"Hi.","start":1.8,"end":2.2,"speaker_confidence":0.99,"overlap":false}]}],
         "warnings":[],"usage":{"type":"duration","seconds":3.2}}
        """;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Avalon_diarization_preserves_native_usage_and_recovers_without_resubmitting(bool job, bool timeout)
    {
        const string jobs = "/v1/audio/transcription-jobs";
        await using var host = await Start(r =>
        {
            Assert.Equal("api.aquavoice.com", r.Host);
            if (r.Path == jobs + "/req_1") return Json("""{"id":"req_1","status":"succeeded","result_url":"https://invalid.example/"}""");
            if (r.Path == jobs + "/req_1/result") return Json(Diarized);
            Assert.Equal(job ? jobs : "/v1/audio/transcriptions", r.Path);
            Assert.Equal("same-key", r.Headers["Idempotency-Key"]);
            Assert.Contains("diarize", r.RawBody); Assert.DoesNotContain("name=job", r.RawBody);
            return timeout ? Json("""{"error":{"code":"request_timeout","job_id":"req_1"}}""", HttpStatusCode.GatewayTimeout)
                : job ? Json("""{"id":"req_1","status":"queued"}""") : Json(Diarized);
        });
        var wire = await GatewayTests.Success(await host.PostAsync("/api/transcriptions", JsonSerializer.Serialize(new
        {
            model = "aquavoice/avalon-2", audio = "QUJD", mediaType = "audio/wav",
            providerOptions = new { aquavoice = new { job, diarize = true, max_speakers = 2 } }
        }), Aqua, ("Idempotency-Key", "same-key")));
        var body = JsonNode.Parse(wire)!;
        Assert.Equal(3.2, (double)body["usage"]!["seconds"]!);
        Assert.Equal(1.8, (double)body["segments"]![1]!["startSecond"]!);
        Assert.Equal(0.9, (double)body["words"]![0]!["endSecond"]!);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Diarized), body["providerMetadata"]!["aquavoice"]));
        Assert.Equal(10m * .39m / 3600m, (decimal)body["providerMetadata"]!["gateway"]!["cost"]!, 12);
        Assert.Single(host.Requests.Where(r => r.Method == "POST"));
        Assert.Equal(job || timeout ? 3 : 1, host.Requests.Count);
    }
}
