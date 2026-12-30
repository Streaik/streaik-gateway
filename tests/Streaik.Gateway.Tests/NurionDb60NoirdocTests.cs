using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class NurionDb60NoirdocTests
{
    private const string Agent = "9c2e1d7a-0b3f-4e6a-8f1d-5a7b9c0e2d44", Call = "6b1f0c52-4d7e-4b8a-9d3e-2a1c8e7f0a11";
    private const string Socket = "wss://api.60db.ai/ws/agents/stream/" + Call;
    private const string Key = "sk_fixture_server_only";
    private static readonly (string, string) Db = ("X-db60-Key", Key), Noir = ("X-noirdoc-Key", "px-test"), Nur = ("X-nurion-Key", "nur-test");
    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> respond) => StartAsync(request =>
    {
        var key = request.Host switch { "api.nurion.com" => Nur.Item2, "api.noirdoc.de" => Noir.Item2,
            "api.60db.ai" => Key, _ => throw new InvalidOperationException(request.Host) };
        Assert.Equal("Bearer " + key, request.Headers["Authorization"]);
        Assert.False(request.Headers.ContainsKey("x-api-key"));
        return respond(request);
    }, configure: s => s.AddNurion().AddDb60().AddNoirdoc().AddStreaikReferences(),
        additionalHttpClients: ["nurion", "db60", "noirdoc"], fixtureProviderSettings: false);

    private static async Task<JsonNode> Read(HttpResponseMessage response)
    {
        var value = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {value}");
        Assert.DoesNotContain(Key, value);
        return JsonNode.Parse(value)!;
    }

    private static HttpResponseMessage Catalog(UpstreamRequest r) => (r.Host, r.Path) switch
    {
        ("api.nurion.com", "/v1/models") => Json("""{"data":[{"id":"vendor/text","type":"language"},{"id":"judge","type":"decision"},{"id":"unknown-jev","object":"model"}]}"""),
        ("api.noirdoc.de", "/v1/models") => Json("""{"data":[{"id":"vendor/text","endpoint_family":"chat"},{"id":"vendor/vec","endpoint_family":"embeddings"},{"id":"rank","endpoint_family":"rerank"},{"id":"judge","endpoint_family":"decision"},{"id":"vendor/tts","endpoint_family":"tts"},{"id":"stt","endpoint_family":"stt"},{"id":"vendor/img","endpoint_family":"image_gen"},{"id":"skip","endpoint_family":"other"}]}"""),
        (_, "/v1/models") => Json("""{"data":[{"id":"vendor/text"},{"id":"60db-glm-5.3-flash"}]}"""),
        (_, "/judge/models") => Json("""{"data":{"models":[{"name":"custom-judge"}]}}"""),
        (_, "/v1/tts/models") => Json("""{"data":[{"id":"fast-native","category":"cloned"},{"id":"quality-native","category":"professional"}]}"""),
        (_, "/voices?model=quality" or "/voices?model=fast") => Json($$$"""{"data":[{"voice_id":"{{{Agent}}}","name":"Demo"}]}"""),
        (_, "/stt/models") => Json("""{"data":[{"id":"native-stt"}]}"""),
        (_, "/agents?limit=100&offset=0") => Json($$$$"""{"data":{"agents":[{"id":"{{{{Agent}}}}","name":"Desk","script":"private script"}],"total":2}}"""),
        (_, "/agents?limit=100&offset=1") => Json($$$$"""{"data":{"agents":[{"id":"{{{{Call}}}}","name":"Second"}],"total":2}}"""),
        _ => throw new InvalidOperationException(r.Path)
    };

    [Fact]
    public async Task Authenticated_discovery_preserves_explicit_types_and_paginates_without_agent_secrets()
    {
        await using var host = await Start(Catalog);
        using var response = await host.GetAsync("/v1/models", Db, Nur, Noir);
        var list = (await Read(response))["data"]!.AsArray();
        Assert.DoesNotContain("private script", list.ToJsonString());
        var models = list.ToDictionary(row => (string)row!["id"]!, row => (string)row!["type"]!);
        Assert.DoesNotContain("nurion/unknown-jev", models.Keys);
        Assert.Equal("decision", models["nurion/judge"]);
        Assert.Equal("decision", models["db60/custom-judge"]);
        Assert.Equal("transcription", models["db60/native-stt"]);
        Assert.Equal("audio", models["db60/agents/" + Call]);
        Assert.Equal("speech", models["db60/fast-native/" + Agent]);
        Assert.Equal("speech", models["db60/quality-native/" + Agent]);
        Assert.Equal("embedding", models["noirdoc/vendor/vec"]);
        Assert.Equal("image", models["noirdoc/vendor/img"]);
        Assert.Equal(7, models.Keys.Count(k => k.StartsWith("noirdoc/")));
    }

    [Theory]
    [InlineData("nurion")]
    [InlineData("db60")]
    [InlineData("noirdoc")]
    public async Task Text_and_both_decision_protocols(string id)
    {
        var header = id == "nurion" ? Nur : id == "db60" ? Db : Noir;
        await using var host = await Start(r =>
        {
            if (r.Method == "GET") return Catalog(r);
            if (r.Path == "/v1/systemone")
            {
                Assert.Equal("noul", (string?)r.Body?["questions"]?["check"]?["type"]);
                Assert.NotNull(r.Body?["state"]);
                return Json("""{"model":"resolved","answers":{"check":{"type":"noul","noul":0.72}},"usage":{"input_tokens":8,"output_tokens":2,"extra":17},"metadata":{"escalated_questions":1}}""");
            }
            Assert.Equal("vendor/text", (string?)r.Body?["model"]);
            if (r.Path == "/v1/messages") Assert.Equal("2023-06-01", r.Headers["anthropic-version"]);
            return Reply(r);
        });
        foreach (var route in new[] { "chat/completions", "messages" })
        {
            using var response = await host.PostAsync("/v1/" + route, $$$"""{"model":"{{{id}}}/vendor/text","max_tokens":10,"messages":[{"role":"user","content":"Hi"}]}""", header);
            Assert.Contains("hello", (await Read(response)).ToJsonString());
            Assert.Equal("/v1/" + route, host.Requests.Last().Path);
        }
        using var chat = await host.PostAsync("/api/chat", $$$"""{"model":"{{{id}}}/vendor/text","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}""", header);
        Assert.Contains("hello", await chat.Content.ReadAsStringAsync());
        Assert.Equal("/v1/chat/completions", host.Requests.Last().Path);
        var judge = id == "db60" ? "custom-judge" : "judge";
        using var decision = await host.PostAsync("/v1/decisions", $$$"""{"model":"{{{id}}}/{{{judge}}}","input":"report","questions":[{"name":"check","type":"predicate","instructions":"Signed?"}]}""", header);
        var answer = await Read(decision);
        Assert.Equal(2, (int?)answer["usage"]?["output_tokens"]);
        Assert.Equal(17, (int?)answer["providerMetadata"]?[id]?["usage"]?["extra"]);
        Assert.Null(answer["providerMetadata"]?["gateway"]?["cost"]);
        using var sdk = await host.PostAsync("/api/decisions", $$$$"""{"model":"{{{{id}}}}/{{{{judge}}}}","state":[{"type":"json","value":{"report":1}}],"questions":{"check":{"type":"boolean","instructions":"Signed?"}}}""", header);
        Assert.Equal(1, (int?)(await Read(sdk))["providerMetadata"]?[id]?["metadata"]?["escalated_questions"]);
    }

    [Fact]
    public async Task Noirdoc_native_routes_preserve_usage_and_model_namespaces()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models" => Catalog(r), "/v1/responses" => Reply(r),
            "/v1/embeddings" => Json("""{"object":"list","model":"vendor/vec","data":[{"object":"embedding","index":0,"embedding":[0.3]}],"usage":{"prompt_tokens":8,"total_tokens":8}}"""),
            "/v1/rerank" => Json("""{"results":[{"index":0,"relevance_score":0.94,"document":{"text":"hi"}}],"usage":{"total_tokens":7}}"""),
            "/v1/images/generations" => Json("""{"created":1,"data":[{"b64_json":"AQID"}]}"""),
            "/v1/audio/speech" when r.Stream => Sse("""{"type":"speech.audio.delta","audio":"AQID"}""", """{"type":"speech.audio.done","usage":{"input_tokens":1,"output_tokens":2,"total_tokens":3}}"""),
            "/v1/audio/speech" => new() { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/mpeg") } } },
            "/v1/audio/transcriptions" => Json("""{"text":"hello"}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/v1/responses", """{"model":"noirdoc/vendor/text","input":"hello","store":false}""", Noir);
        Assert.Equal(11, (int?)(await Read(response))["usage"]?["total_tokens"]);
        Assert.Equal("/v1/responses", host.Requests.Last().Path);
        using var vectors = await host.PostAsync("/v1/embeddings", """{"model":"noirdoc/vendor/vec","input":"hi"}""", Noir);
        Assert.Equal(8, (int?)(await Read(vectors))["usage"]?["total_tokens"]);
        Assert.Equal("vendor/vec", (string?)host.Requests.Last().Body?["model"]);
        using var rank = await host.PostAsync("/api/rerank", """{"model":"noirdoc/rank","query":"hi","documents":{"type":"text","values":["hi"]},"topN":1,"providerOptions":{"noirdoc":{"return_documents":true}}}""", Noir);
        Assert.Equal(7, (int?)(await Read(rank))["providerMetadata"]?["noirdoc"]?["usage"]?["total_tokens"]);
        Assert.True((bool?)host.Requests.Last().Body?["return_documents"]);
        using var image = await host.PostAsync("/v1/images/generations", """{"model":"noirdoc/vendor/img","prompt":"draw"}""", Noir);
        Assert.Equal("AQID", (string?)(await Read(image))["data"]?[0]?["b64_json"]);
        using var audio = await host.PostAsync("/v1/audio/speech", """{"model":"noirdoc/vendor/tts","voice":"alloy","input":"hi"}""", Noir);
        Assert.Equal(new byte[] { 1, 2, 3 }, await audio.Content.ReadAsByteArrayAsync());
        Assert.Equal("vendor/tts", (string?)host.Requests.Last().Body?["model"]);
        using var events = await host.PostAsync("/v1/audio/speech", """{"model":"noirdoc/vendor/tts","voice":"alloy","input":"hi","stream_format":"sse"}""", Noir);
        Assert.Contains("output_tokens", await events.Content.ReadAsStringAsync());
        using var transcript = await host.PostFormAsync("/v1/audio/transcriptions", Upload("noirdoc/stt"), Noir);
        Assert.Equal("hello", (string?)(await Read(transcript))["text"]);
    }

    private static MultipartFormDataContent Upload(string model) => new()
    {
        { new StringContent(model), "model" }, { new StringContent("en"), "language" },
        { new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "audio.wav" }
    };

    [Fact]
    public async Task Db60_http_media_uses_complete_files_ndjson_and_native_transcript_warnings()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/tts-synthesize" => Json("""{"success":true,"audio_base64":"UklGRg==","audioContent":"AAAA","encoding":"LINEAR16","duration_seconds":2.1}"""),
            "/tts-stream" => new() { Content = new StringContent("{\"result\":{\"audioContent\":\"AQID\"}}\n{\"result\":{\"audioContent\":\"BAUG\"}}", Encoding.UTF8, "application/x-ndjson") },
            "/stt" => Json("""{"text":"","language":null,"duration_sec":0.5,"segments":[],"warning_codes":["no_speech_detected"]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var wav = await host.PostAsync("/api/speech", $$$$"""{"model":"db60/quality-native/{{{{Agent}}}}","text":"hello","providerOptions":{"db60":{"direction":"calm"}}}""", Db);
        Assert.Equal("UklGRg==", (string?)(await Read(wav))["audio"]?["base64"]);
        Assert.Equal(Agent, (string?)host.Requests.Last().Body?["voice_id"]);
        Assert.Equal("calm", (string?)host.Requests.Last().Body?["direction"]);
        using var stream = await host.PostAsync("/v1/audio/speech", $$$"""{"model":"db60/fast-native","voice":"{{{Agent}}}","input":"hi","stream_format":"sse"}""", Db);
        var frames = await stream.Content.ReadAsStringAsync();
        Assert.Contains("AQID", frames);
        Assert.Contains("BAUG", frames);
        using var upload = Upload("db60/native-stt");
        upload.Add(new StringContent("true"), "diarize");
        using var transcript = await host.PostFormAsync("/v1/audio/transcriptions", upload, Db);
        var result = await Read(transcript);
        Assert.Equal("", (string?)result["text"]);
        Assert.Equal("no_speech_detected", (string?)result["warning_codes"]?[0]);
        Assert.Contains("diarize", host.Requests.Last().RawBody);
        Assert.DoesNotContain("native-stt", host.Requests.Last().RawBody);
    }

    [Fact]
    public async Task Vyas_stream_preserves_native_lifecycle_and_explicit_function_definitions()
    {
        await using var host = await Start(r =>
        {
            if (r.Method == "GET") return Json("""{"data":[{"id":"vyas"}]}""");
            Assert.Equal("/v1/chat/completions", r.Path);
            Assert.True((bool?)r.Body?["stream_options"]?["include_usage"]);
            Assert.Equal("lookup", (string?)r.Body?["tool"]?[0]?["name"]);
            Assert.Null(r.Body?["tools"]);
            return Sse("""{"type":"chat_id","chat_id":"session-42"}""",
                """{"id":"turn","choices":[{"index":0,"delta":{"content":"hello"}}]}""",
                """{"choices":[],"usage":{"prompt_tokens":8,"completion_tokens":2,"total_tokens":10,"prompt_tokens_details":{"cached_tokens":0}}}""",
                """{"type":"done","response_time_ms":1250}""", "[DONE]");
        });
        using var response = await host.PostAsync("/v1/chat/completions", """
            {"model":"db60/vyas","stream":true,"stream_options":{"include_usage":true},"messages":[{"role":"user","content":"Hi"}],
             "tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object","properties":{}}}}]}
            """, Db);
        var frames = await response.Content.ReadAsStringAsync();
        Assert.Contains("session-42", frames);
        Assert.Contains("hello", frames);
        Assert.Contains("cached_tokens", frames);
        Assert.Contains("response_time_ms", frames);
        Assert.Contains("[DONE]", frames);
    }

    [Fact]
    public async Task Cached_usage_is_priced_only_with_consistent_counts_and_a_matching_rate()
    {
        const string model = "60db-glm-5.3-flash";
        var usage = new JsonObject { ["prompt_tokens"] = 100, ["completion_tokens"] = 10, ["total_tokens"] = 110,
            ["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = 40 }, ["native_extra"] = 17 };
        await using var host = await Start(r => r.Method == "GET" ? Catalog(r) : Json(new JsonObject
        {
            ["model"] = model, ["id"] = "turn", ["choices"] = new JsonArray(), ["usage"] = usage.DeepClone()
        }.ToJsonString()));
        async Task<decimal?> Cost(string provider)
        {
            using var response = await host.PostAsync("/v1/chat/completions", $$$"""{"model":"{{{provider}}}/{{{model}}}","messages":[{"role":"user","content":"Hi"}]}""",
                provider == "db60" ? Db : Noir);
            var body = await Read(response);
            Assert.Equal(17, (int?)body["usage"]?["native_extra"]);
            return (decimal?)body["metadata"]?["gateway"]?["cost"];
        }
        Assert.Equal(0.000016m, await Cost("db60"));
        Assert.Null(await Cost("noirdoc"));
        usage["total_tokens"] = 109;
        Assert.Null(await Cost("db60"));
        usage["total_tokens"] = 110;
        usage.Remove("prompt_tokens_details");
        Assert.Null(await Cost("db60"));
    }

    [Fact]
    public async Task Api_chat_speech_uses_discovery_and_returns_an_inline_tool_result()
    {
        await using var host = await Start(r => r.Method == "GET" ? Catalog(r) : r.Path switch
        {
            "/tts-synthesize" => Json("""{"success":true,"audio_base64":"UklGRg==","encoding":"LINEAR16","duration_seconds":0.7}"""),
            "/v1/audio/speech" => new() { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/mpeg") } } },
            _ => throw new InvalidOperationException(r.Path)
        });
        foreach (var (model, key) in new[] { ("db60/quality-native/" + Agent, Db), ("noirdoc/vendor/tts", Noir) })
        {
            using var response = await host.PostAsync("/api/chat", $$$$"""{"model":"{{{{model}}}}","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}],"providerMetadata":{"noirdoc":{"voice":"alloy"}}}""", key);
            Assert.Contains("synthesize_speech", await response.Content.ReadAsStringAsync());
            if (key == Noir) Assert.Equal("alloy", (string?)host.Requests.Last().Body?["voice"]);
        }
        using var rejected = await host.PostAsync("/api/chat", """{"model":"db60/custom-judge","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}""", Db);
        Assert.Equal(422, (int)rejected.StatusCode);
    }

    [Theory]
    [InlineData("wss://untrusted.example/", "temporary", 55)]
    [InlineData(Socket, Key, 55)]
    [InlineData(Socket, "temporary", 0)]
    [InlineData(Socket, "temporary&key=secret", 55)]
    public async Task Rejects_invalid_broker_replies_without_leaking_or_retrying(string url, string value, int ttl)
    {
        await using var host = await Start(_ => Json(new JsonObject { ["success"] = true, ["data"] = new JsonObject
        {
            ["call"] = new JsonObject { ["id"] = Call }, ["url"] = url + "?token=" + value, ["expires_in"] = ttl
        } }.ToJsonString()));
        using var response = await host.PostAsync("/api/realtime/token/db60/agents/" + Agent, "{}", Db);
        Assert.False(response.IsSuccessStatusCode);
        Assert.DoesNotContain(value, await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Brokers_only_provision_agent_calls_and_never_expose_private_call_fields()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("POST", r.Method);
            var data = new JsonObject { ["call"] = new JsonObject { ["id"] = Call, ["agent_id"] = Agent, ["private"] = Key } };
            if (r.Path == $"/agents/{Agent}/stream-calls")
            {
                Assert.Equal("Hi", (string?)r.Body?["overrides"]?["greeting"]);
                data["url"] = Socket + "?token=short-lived";
                data["expires_in"] = 55;
            }
            else
            {
                Assert.Equal($"/agents/{Agent}/web-calls", r.Path);
                Assert.Single(r.Body!.AsObject());
                Assert.Contains("m=audio", (string?)r.Body["offer"]);
                data["answer"] = "v=0\r\nanswer";
            }
            return Json(new JsonObject { ["success"] = true, ["data"] = data }.ToJsonString());
        });
        using var invalid = await host.PostAsync("/api/realtime/token/db60/native-stt", "{}", Db);
        Assert.False(invalid.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
        using var ticket = await host.PostAsync("/api/realtime/token/db60/agents/" + Agent,
            """{"sessionConfig":{"providerOptions":{"db60":{"overrides":{"greeting":"Hi"}}}}}""", Db);
        var lease = await Read(ticket);
        Assert.True(ticket.Headers.CacheControl?.NoStore);
        Assert.Equal(Socket, (string?)lease["url"]);
        Assert.Equal("short-lived", (string?)lease["token"]);
        Assert.True((long?)lease["expiresAt"] > DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        using var session = await host.PostAsync("/api/realtime/session/db60/agents/" + Agent,
            """{"sdp":"v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n"}""", Db);
        Assert.Equal("v=0\r\nanswer", (string?)(await Read(session))["sdp"]);
        Assert.True(session.Headers.CacheControl?.NoStore);
        Assert.Equal(2, host.Requests.Count);
    }
}
