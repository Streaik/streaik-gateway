using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers.ShunyaLabs;
using Streaik.Providers.Trelis;

namespace Streaik.Gateway.Tests;

public sealed class ShunyaLabsTrelisTests
{
    private static readonly (string, string) Shunya = ("X-ShunyaLabs-Key", "fixture-shunya-key");
    private static readonly (string, string) OtherShunya = ("X-ShunyaLabs-Key", "other-shunya-key");
    private static readonly (string, string) Trelis = ("X-Trelis-Key", "fixture-trelis-key");

    [Fact]
    public async Task Lists_models_through_public_catalogs_without_disclosing_credentials()
    {
        await using var host = await Start(request => request switch
        {
            { Host: "asrv2prod.shunyalabs.ai", Path: "/languages" } => FixtureHost.Json("""
                {"models":[{"id":"horizon-indic","name":"Horizon Indic","languages":[{"streaming":true}]}]}
                """),
            { Host: "ttsv2.shunyalabs.ai", Path: "/v1/models" } => FixtureHost.Json("""{"data":[{"id":"radiance-indic","batch":true}]}"""),
            { Host: "api.trelis.com", Path: "/v1/models" } => FixtureHost.Json("""
                {"data":[{"id":"tts","latest_version":"tts-1"},{"id":"streaming-transcription","latest_version":"streaming-transcription-1"},
                {"id":"streaming-multispeaker-transcription"},{"id":"streaming-text"},{"id":"speaker-separation"},
                {"id":"gemma-4-e4b-conversational","context_length":16384,"max_output_tokens":2048,"pricing":{"prompt":"0.00000015","completion":"0.00000045"}}]}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Shunya, Trelis);
        var models = (await Json(response))["data"]!.AsArray().ToDictionary(card => (string)card!["id"]!);
        Assert.Equal("speech", (string?)models["shunyalabs/radiance-indic"]!["type"]);
        Assert.Equal("transcription", (string?)models["shunyalabs/horizon-indic"]!["type"]);
        Assert.Equal("realtime", (string?)Assert.Single(models["shunyalabs/horizon-indic"]!["tags"]!.AsArray()));
        Assert.Equal("speech", (string?)models["trelis/tts-1"]!["type"]);
        Assert.Equal("transcription", (string?)models["trelis/streaming-transcription-1"]!["type"]);
        Assert.Equal("language", (string?)models["trelis/gemma-4-e4b-conversational"]!["type"]);
        Assert.DoesNotContain("trelis/streaming-multispeaker-transcription", models.Keys);
        Assert.DoesNotContain("trelis/streaming-text", models.Keys);
        Assert.DoesNotContain("trelis/speaker-separation", models.Keys);
        Assert.DoesNotContain(models, entry => entry.Key != "shunyalabs/horizon-indic"
            && entry.Value?["tags"]?.AsArray().Any(tag => (string?)tag == "realtime") == true);
        Assert.Equal([("api.trelis.com", "/v1/models"), ("asrv2prod.shunyalabs.ai", "/languages"), ("ttsv2.shunyalabs.ai", "/v1/models")],
            host.Requests.Select(request => (request.Host, request.Path)).Order());
        Assert.All(host.Requests, request =>
        {
            Assert.Equal("GET", request.Method);
            Assert.Empty(request.Headers);
        });
    }

    [Fact]
    public async Task Shunya_mints_a_short_lived_Horizon_realtime_token_without_returning_the_API_key()
    {
        var expiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300;
        await using var host = await Start(_ => FixtureHost.Json($$"""
            {"token":"ephemeral-horizon","expires_at":{{expiresAt}},"expires_in":300}
            """));
        using var response = await host.PostAsync("/api/realtime/token/shunyalabs/horizon-indic", """
            {"sessionConfig":{"providerOptions":{"shunyalabs":{"expires_in":300}}}}
            """, Shunya);
        var wire = await GatewayTests.Success(response);
        var token = JsonNode.Parse(wire)!;
        Assert.Equal("ephemeral-horizon", (string?)token["token"]);
        Assert.Equal(expiresAt, (long?)token["expiresAt"]);
        Assert.Equal("wss://asrv2prod.shunyalabs.ai/v1/realtime", (string?)token["url"]);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.DoesNotContain(Shunya.Item2, wire);

        var upstream = Assert.Single(host.Requests);
        Assert.Equal(("POST", "asrv2prod.shunyalabs.ai", "/auth/token"), (upstream.Method, upstream.Host, upstream.Path));
        Assert.Equal($"Bearer {Shunya.Item2}", upstream.Headers["Authorization"]);
        Assert.Equal(300, (int?)upstream.Body!["expires_in"]);
        Assert.Single(upstream.Body.AsObject());
    }

    [Fact]
    public async Task Trelis_rejects_realtime_token_requests_without_an_upstream_call()
    {
        await using var host = await Start(request => throw new InvalidOperationException(request.Path));
        using var response = await host.PostAsync("/api/realtime/token/trelis/streaming-transcription", "{}", Trelis);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Shunya_keeps_tokens_server_side_retries_an_uploaded_file_once_and_isolates_keys()
    {
        var minted = 0;
        await using var host = await Start(request => request switch
        {
            { Host: "app.shunyalabs.ai", Path: "/api/auth/token", Method: "POST" } => FixtureHost.Json($$"""
                {"token":"ephemeral-{{Interlocked.Increment(ref minted)}}","expires_in":900}
                """),
            { Host: "asrv2prod.shunyalabs.ai", Path: "/v1/audio/transcriptions" } when request.Headers["Authorization"] == "Bearer ephemeral-1"
                => FixtureHost.Json("""{"detail":"expired"}""", HttpStatusCode.Unauthorized),
            { Host: "asrv2prod.shunyalabs.ai", Path: "/v1/audio/transcriptions" } => Transcript(),
            { Host: "ttsv2.shunyalabs.ai", Path: "/v1/audio/speech" } => Audio(),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var form = new MultipartFormDataContent { { new StringContent("shunyalabs/horizon-indic"), "model" },
            { new StringContent("hi"), "language_code" }, { new StringContent("verbose_json"), "response_format" } };
        form.Add(Audio().Content, "file", "clip.wav");
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, Shunya);
        Assert.Equal("shunya-request", native.Headers.GetValues("X-Request-Id").Single());
        Assert.Equal("SPEAKER_00", (string?)(await Json(native))["segments"]![0]!["speaker"]);
        using var sdk = await host.PostAsync("/api/speech", """
            {"model":"shunyalabs/radiance-indic","text":"Hello","voice":"Meera","language":"hi","providerOptions":{"shunyalabs":{"quality":"high","future_option":{"version":2}}}}
            """, Shunya);
        Assert.Equal("AQID", (string?)(await Json(sdk))["audio"]!["base64"]);
        using var other = await host.PostAsync("/v1/audio/speech", """
            {"model":"shunyalabs/radiance-indic","input":"Hello","voice":"Meera"}
            """, OtherShunya);
        Assert.Equal(new byte[] { 1, 2, 3 }, await other.Content.ReadAsByteArrayAsync());
        Assert.Equal(3, minted);
        var outbound = host.Requests.ToArray();
        var mint = outbound.Where(request => request.Host == "app.shunyalabs.ai").ToArray();
        Assert.Equal(new[] { Shunya.Item2, Shunya.Item2, OtherShunya.Item2 }, mint.Select(req => req.Headers["api-key"]));
        Assert.All(mint, req => Assert.False(req.Headers.ContainsKey("Authorization")));
        var asr = outbound.Where(request => request.Host == "asrv2prod.shunyalabs.ai").ToArray();
        Assert.Equal(asr[0].RawBody, asr[1].RawBody);
        Assert.Contains("horizon-indic", asr[1].RawBody);
        Assert.DoesNotContain("shunyalabs/horizon-indic", asr[1].RawBody);
        var speech = outbound.Where(request => request.Host == "ttsv2.shunyalabs.ai").ToArray();
        Assert.Equal("Bearer ephemeral-2", speech[0].Headers["Authorization"]);
        Assert.Equal("hi", (string?)speech[0].Body!["language"]);
        Assert.Equal(2, (int?)speech[0].Body!["future_option"]!["version"]);
        Assert.Equal("Bearer ephemeral-3", speech[1].Headers["Authorization"]);
        Assert.All(asr.Concat(speech), req => Assert.False(req.Headers.ContainsKey("api-key")));
    }

    [Fact]
    public async Task Shunya_preserves_URL_input_and_projects_rich_metadata_to_SDK_and_chat()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/auth/token" => FixtureHost.Json("""{"token":"ephemeral","expires_in":900}"""),
            "/v1/audio/transcriptions" => Transcript(),
            "/v1/audio/speech" => Audio(),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var url = new MultipartFormDataContent { { new StringContent("shunyalabs/horizon-indic"), "model" },
            { new StringContent("https://example.test/clip.wav"), "url" } };
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", url, Shunya);
        native.EnsureSuccessStatusCode();
        using var sdk = await host.PostAsync("/api/transcriptions", """
            {"model":"shunyalabs/horizon-indic","audio":"AQID","mediaType":"audio/wav",
             "providerOptions":{"shunyalabs":{"language_code":"hi","intent_choices":["greeting"],"emotion":true}}}
            """, Shunya);
        var result = await Json(sdk);
        Assert.Equal("hi", (string?)result["language"]);
        Assert.Equal(0.1, (double?)result["segments"]![0]!["startSecond"]);
        Assert.Equal("greeting", (string?)result["providerMetadata"]!["shunyalabs"]!["nlp_analysis"]!["intent"]);
        var headers = result["response"]!["headers"]!.AsObject();
        Assert.Equal("shunya-request", (string?)headers.Single(header => header.Key.Equals("X-Request-Id", StringComparison.OrdinalIgnoreCase)).Value);
        using var chat = await host.PostAsync("/api/chat", """
            {"model":"shunyalabs/radiance-indic","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}],
             "providerMetadata":{"shunyalabs":{"voice":"Meera","response_format":"wav"}}}
            """, Shunya);
        chat.EnsureSuccessStatusCode();
        var events = await chat.Content.ReadAsStringAsync();
        Assert.Contains("synthesize_speech", events);
        Assert.Contains("AQID", events);
        Assert.DoesNotContain("ephemeral", events);
        var transcriptions = host.Requests.Where(request => request.Path == "/v1/audio/transcriptions").ToArray();
        Assert.Equal(2, transcriptions.Length);
        Assert.Contains("name=url\r\n\r\nhttps://example.test/clip.wav\r\n", transcriptions[0].RawBody);
        var sdkForm = transcriptions[1].RawBody;
        Assert.Contains("name=file; filename=", sdkForm);
        Assert.Contains("name=language_code\r\n\r\nhi\r\n", sdkForm);
        Assert.Contains("name=intent_choices\r\n\r\n[\"greeting\"]\r\n", sdkForm);
        Assert.Contains("name=emotion\r\n\r\ntrue\r\n", sdkForm);
        Assert.Contains("name=response_format\r\n\r\nverbose_json\r\n", sdkForm);
        var speech = Assert.Single(host.Requests, request => request.Path == "/v1/audio/speech");
        Assert.Equal("Meera", (string?)speech.Body!["voice"]);
    }

    [Fact]
    public async Task Shunya_does_not_send_an_already_expired_token_or_retry_a_refused_API_key()
    {
        await using var host = await Start(request => request switch
        {
            { Path: "/api/auth/token" } when request.Headers["api-key"] == Shunya.Item2 => FixtureHost.Json("""
                {"token":"ephemeral-expired","expires_in":900,"expires_at":"2000-01-01T00:00:00Z"}
                """),
            { Path: "/api/auth/token" } => FixtureHost.Json("""{"detail":"other-shunya-key was refused"}""", HttpStatusCode.Forbidden),
            _ => throw new InvalidOperationException(request.Path)
        });
        const string speech = """{"model":"shunyalabs/radiance-indic","input":"Hello","voice":"Meera"}""";
        using var expired = await host.PostAsync("/v1/audio/speech", speech, Shunya);
        using var refused = await host.PostAsync("/v1/audio/speech", speech, OtherShunya);
        Assert.False(expired.IsSuccessStatusCode);
        Assert.False(refused.IsSuccessStatusCode);
        Assert.DoesNotContain("ephemeral-expired", await expired.Content.ReadAsStringAsync());
        Assert.DoesNotContain(OtherShunya.Item2, await refused.Content.ReadAsStringAsync());
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, req => Assert.Equal("/api/auth/token", req.Path));
    }

    [Fact]
    public async Task Trelis_native_jobs_and_binary_streams_are_not_polled_or_rewritten()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/audio/transcriptions" => FixtureHost.Json("""{"job_id":"stt-1","status":"queued","status_url":"/v1/jobs/stt-1"}""", HttpStatusCode.Accepted),
            "/v1/audio/speech" when (bool?)request.Body!["async_mode"] == true
                => FixtureHost.Json("""{"job_id":"tts-1","status":"queued","status_url":"/v1/jobs/tts-1"}""", HttpStatusCode.Accepted),
            "/v1/audio/speech" => Audio(),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var form = new MultipartFormDataContent { { new StringContent("trelis/multispeaker-transcription"), "model" },
            { new StringContent("upload-1"), "upload_id" }, { new StringContent("json,srt,vtt"), "response_format" } };
        using var transcript = await host.PostFormAsync("/v1/audio/transcriptions", form, Trelis);
        Assert.Equal(HttpStatusCode.Accepted, transcript.StatusCode);
        Assert.Equal("/v1/jobs/stt-1", (string?)(await Json(transcript))["status_url"]);
        using var job = await host.PostAsync("/v1/audio/speech", """
            {"model":"trelis/tts-1","input":"Hola","language":"es","async_mode":true,"response_format":"wav","future":{"value":7}}
            """, Trelis);
        Assert.Equal(HttpStatusCode.Accepted, job.StatusCode);
        Assert.Equal("tts-1", (string?)(await Json(job))["job_id"]);
        using var sse = await host.PostAsync("/v1/audio/speech", """
            {"model":"trelis/streaming-text-to-speech-en","input":"Hello","voice":"aoife","response_format":"wav","stream_format":"sse"}
            """, Trelis);
        sse.EnsureSuccessStatusCode();
        Assert.Equal("text/event-stream", sse.Content.Headers.ContentType?.MediaType);
        Assert.Contains("AQID", await sse.Content.ReadAsStringAsync());
        using var invalidCombination = await host.PostAsync("/v1/audio/speech", """
            {"model":"trelis/tts-1","input":"Hola","async_mode":true,"stream_format":"sse"}
            """, Trelis);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalidCombination.StatusCode);
        Assert.Equal(3, host.Requests.Count);
        Assert.Contains("upload-1", host.Requests.First().RawBody);
        Assert.Contains("json,srt,vtt", host.Requests.First().RawBody);
        Assert.Equal(7, (int?)host.Requests.ElementAt(1).Body!["future"]!["value"]);
        Assert.Null(host.Requests.Last().Body!["stream_format"]);
        Assert.All(host.Requests, req => Assert.Equal("Bearer fixture-trelis-key", req.Headers["Authorization"]));
    }

    [Fact]
    public async Task Trelis_compatibility_resolves_jobs_on_the_authenticated_artifact_endpoint()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/audio/transcriptions" => FixtureHost.Json("""{"job_id":"stt-1","status":"queued","status_url":"https://unrelated.invalid/"}""", HttpStatusCode.Accepted),
            "/v1/jobs/stt-1" => FixtureHost.Json("""
                {"job_id":"stt-1","status":"completed","cost_usd":0.002,"input_duration_s":2.1,"artifacts":[{"name":"transcript.json","content_type":"application/json","download_url":"https://unrelated.invalid/"}]}
                """),
            "/v1/jobs/stt-1/artifacts/transcript.json" => FixtureHost.Json("""
                {"text":"Hi!","language":"en","segments":[{"text":"Hi!","start_s":0.2,"end_s":1.0,"speaker":"A"}]}
                """),
            "/v1/audio/speech" => FixtureHost.Json("""{"job_id":"tts-1","status":"queued"}""", HttpStatusCode.Accepted),
            "/v1/jobs/tts-1" => FixtureHost.Json("""{"job_id":"tts-1","status":"completed","artifacts":[{"name":"speech.wav","content_type":"audio/wav"}]}"""),
            "/v1/jobs/tts-1/artifacts/speech.wav" => Audio(),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var stt = await host.PostAsync("/api/transcriptions", """
            {"model":"trelis/multispeaker-transcription","audio":"AQID","mediaType":"audio/wav"}
            """, Trelis);
        var transcript = await Json(stt);
        Assert.Equal("Hi!", (string?)transcript["text"]);
        Assert.Equal(2.1, (double?)transcript["durationInSeconds"]);
        Assert.Equal("completed", (string?)transcript["providerMetadata"]!["trelis"]!["job"]!["status"]);
        Assert.Equal("A", (string?)transcript["providerMetadata"]!["trelis"]!["transcript"]!["segments"]![0]!["speaker"]);
        using var tts = await host.PostAsync("/api/speech", """
            {"model":"trelis/tts","text":"Hola","outputFormat":"wav","providerOptions":{"trelis":{"async_mode":true}}}
            """, Trelis);
        var speech = await Json(tts);
        Assert.Equal("AQID", (string?)speech["audio"]!["base64"]);
        Assert.Equal("completed", (string?)speech["providerMetadata"]!["trelis"]!["job"]!["status"]);
        Assert.All(host.Requests, req => Assert.Equal("api.trelis.com", req.Host));
    }

    [Fact]
    public async Task Trelis_uses_its_native_chat_completions_with_streaming_and_provider_options()
    {
        await using var host = await Start(request => request.Path == "/v1/chat/completions" ? FixtureHost.Reply(request)
            : throw new InvalidOperationException(request.Path));
        const string model = "trelis/gemma-4-e4b-conversational";
        using var reply = await host.PostAsync("/v1/chat/completions", $$"""
            {"model":"{{model}}","messages":[{"role":"user","content":"Hello"}],"trelis":{"future_option":true} }
            """, Trelis);
        Assert.Equal(model, (string?)(await Json(reply))["model"]);
        using var chat = await host.PostAsync("/api/chat", $$"""
            {"model":"{{model}}","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}]}
            """, Trelis);
        chat.EnsureSuccessStatusCode();
        Assert.Contains("text-delta", await chat.Content.ReadAsStringAsync());
        var calls = host.Requests.ToArray();
        Assert.Equal(true, (bool?)calls[0].Body!["future_option"]);
        Assert.Equal("gemma-4-e4b-conversational", (string?)calls[0].Body!["model"]);
        Assert.True(calls[1].Stream);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddShunyaLabs().AddTrelis(),
            additionalHttpClients: ["shunyalabs", "shunyalabs-radiance", "shunyalabs-auth", "trelis"]);

    private static HttpResponseMessage Audio() => new(HttpStatusCode.OK)
    { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } } };

    private static HttpResponseMessage Transcript()
    {
        var response = FixtureHost.Json("""
            {"text":"Namaste","detected_language":"hi","audio_duration":1.2,"segments":[{"text":"Namaste","start":0.1,"end":1.2,"speaker":"SPEAKER_00"}],"nlp_analysis":{"intent":"greeting"}}
            """);
        response.Headers.Add("X-Request-Id", "shunya-request");
        return response;
    }

    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
