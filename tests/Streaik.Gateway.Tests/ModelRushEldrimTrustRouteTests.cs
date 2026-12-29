using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Streaik.Providers;
using Xunit;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class ModelRushEldrimTrustRouteTests
{
    private static readonly (string, string) Rush = ("X-ModelRush-Key", "rush-private");
    private static readonly (string, string) Eldrim = ("X-Eldrim-Key", "eldrim-private");
    private static readonly (string, string) Trust = ("X-TrustRoute-Key", "trust-private");
    private static readonly (string, string) Sensitive = ("X-Data-Classification", "client-identifying");
    private const string Models = "/v1/models";
    private const string Chat = "/v1/chat/completions";
    private const string RushCatalog = """
        {"data":[{"id":"modelrush/text","operations":[{"api_type":"chat-completions","limits":{"contextWindowTokens":8000,"maxOutputTokens":256}}]},
        {"id":"modelrush/image","operations":[{"api_type":"image-generation","input_schema":{"properties":{"width":{},"height":{}}}},{"api_type":"image-editing"}]},
        {"id":"modelrush/wan3","operations":[{"api_type":"video-generation","input_schema":{"properties":{"duration":{},"first_frame":{}}}}]},
        {"id":"modelrush/wan-animate","operations":[{"api_type":"video-generation"}]},
        {"id":"modelrush/say","operations":[{"api_type":"text-to-speech"}]},{"id":"modelrush/asr","operations":[{"api_type":"audio-transcription"}]},
        {"id":"modelrush/enroll","operations":[{"api_type":"voice-management"}]}]}
        """;
    private const string Prices = """
        {"models":[{"modelId":"modelrush/text","billingEnabled":true,"currency":"USD","inputMicrousdPerMillion":500000,"outputMicrousdPerMillion":2000000,"region":"eu-frankfurt"}],
         "operations":[{"apiType":"text-to-speech","billingEnabled":true,"modelId":"modelrush/say","billingUnit":"character","customerRateMicrousd":14}]}
        """;
    private const string EldrimCatalog = """
        {"data":[{"id":"chat","endpoint":"/v1/chat/completions","endpoints":["/v1/chat/completions","/v1/embeddings"],"aliases":["vendor/alias"],"context_tokens":8192,
          "pricing":{"source":"contract","currency":"USD","input_micro_usd_per_million_tokens":1000000,"output_micro_usd_per_million_tokens":2000000}},
        {"id":"msg","endpoints":["/v1/messages"],"pricing":{"source":"list","currency":"SEK","input_ore_per_million_tokens":100}},
        {"id":"resp","endpoints":["/v1/responses"]},{"id":"decide","endpoints":["/v1/systemone"]},{"id":"text","endpoints":["/v1/completions"]},
        {"id":"eldrim-default","endpoints":["/v1/chat/completions"],"pricing":{"source":"campaign","currency":"SEK"}}]}
        """;
    private const string TrustCatalog = """
        {"data":[{"id":"apertus","trustroute":{"kind":"chat","name":"Apertus","context_length":65536,"sovereignty_tier":"sovereign",
          "sovereign_throughout":true,"processing_scope":"in-region","provider":"Infomaniak","jurisdiction":"CH","fallbacks":1,
          "currency":"CHF","price_in_per_mtok":"1.20","price_out_per_mtok":"1.20"}},
          {"id":"art","trustroute":{"kind":"image"}},{"id":"whisper","trustroute":{"kind":"speech"}}]}
        """;

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> respond)
        => StartAsync(request =>
        {
            if (request.Host == "media.example.com")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                Assert.False(request.Headers.ContainsKey("Idempotency-Key"));
                Assert.False(request.Headers.ContainsKey(Sensitive.Item1));
            }
            else
            {
                var key = request.Host switch
                {
                    "api.trustroute.ch" => Trust, "api.eldrim.net" => Eldrim, "api.modelrush.ai" or "modelrush.ai" => Rush,
                    _ => throw new InvalidOperationException(request.Host)
                };
                Assert.Equal("Bearer " + key.Item2, request.Headers["Authorization"]);
                Assert.DoesNotContain(request.Headers.Keys, name => name.EndsWith("-Key", StringComparison.OrdinalIgnoreCase) && name != "Idempotency-Key");
                if (request.Host != "api.trustroute.ch") Assert.False(request.Headers.ContainsKey(Sensitive.Item1));
            }
            return respond(request);
        }, configure: services => services.AddModelRush().AddEldrim().AddTrustRoute().AddStreaikReferences(),
            additionalHttpClients: ["modelrush", "modelrush-assets", "eldrim", "trustroute", "trustroute-assets"], fixtureProviderSettings: false);

    private static async Task<JsonNode> Body(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonNode.Parse(text)!;
    }

    private static HttpResponseMessage Media(string type) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(type) } } };

    [Fact]
    public async Task Discovery_is_authenticated_per_key_and_keeps_only_reliable_rates()
    {
        await using var host = await Start(r => (r.Host, r.Path) switch
        {
            ("api.modelrush.ai", Models) => Json(RushCatalog), ("modelrush.ai", "/api/model-pricing") => Json(Prices),
            ("api.eldrim.net", Models) => Json(EldrimCatalog), ("api.trustroute.ch", Models) => Json(TrustCatalog),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var anonymous = await host.GetAsync(Models);
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync(Models, Rush, Eldrim, Trust, Sensitive);
        var rows = (await Body(response))["data"]!.AsArray().OfType<JsonObject>().ToList();
        JsonObject One(string id) => Assert.Single(rows, row => (string?)row["id"] == id);
        Assert.Equal(0.0000005m, (decimal?)One("modelrush/modelrush/text")["pricing"]?["input"]);
        Assert.Equal(8000, (int?)One("modelrush/modelrush/text")["context_window"]);
        Assert.Equal("image", (string?)One("modelrush/modelrush/image")["type"]);
        Assert.DoesNotContain(rows, row => ((string?)row["id"]) is "modelrush/modelrush/wan-animate" or "modelrush/modelrush/enroll" or "eldrim/text");
        Assert.Equal(2, rows.Count(row => (string?)row["id"] == "eldrim/chat"));
        Assert.Equal(0m, (decimal?)One("eldrim/eldrim-default")["pricing"]?["input"]);
        Assert.Null(One("eldrim/msg")["pricing"]);
        Assert.Null(One("trustroute/apertus")["pricing"]);
        Assert.Contains("jurisdiction: CH", (string?)One("trustroute/apertus")["description"]);
        Assert.Equal(Sensitive.Item2, Assert.Single(host.Requests, r => r.Host == "api.trustroute.ch").Headers[Sensitive.Item1]);
        Assert.Equal(4, host.Requests.Count);
    }

    [Fact]
    public async Task Eldrim_uses_only_advertised_native_protocols_and_preserves_stream_terminals()
    {
        await using var host = await Start(r => r.Path switch
        {
            Models => Json(EldrimCatalog),
            "/v1/messages" when (string?)r.Body?["model"] == "msg" => Sse(
                """{"type":"message_start","message":{"id":"msg_x","model":"msg","type":"message","role":"assistant","content":[],"usage":{"input_tokens":4,"output_tokens":0}}}""",
                """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":2}}""", """{"type":"message_stop"}"""),
            "/v1/responses" when (string?)r.Body?["model"] == "resp" => Sse(
                """{"type":"response.completed","sequence_number":1,"response":{"id":"resp_1","model":"resp","object":"response","status":"completed","output":[],"usage":{"input_tokens":4,"output_tokens":2,"total_tokens":6}}}"""),
            Chat when (string?)r.Body?["model"] == "vendor/alias" => Json("""
                {"id":"c","object":"chat.completion","model":"chat","choices":[{"index":0,"message":{"role":"assistant","content":"hi"},"finish_reason":"stop"}],"usage":{"prompt_tokens":4,"completion_tokens":2,"total_tokens":6}}
                """),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var msg = await host.PostAsync("/v1/messages", """{"model":"eldrim/msg","max_tokens":32,"messages":[{"role":"user","content":"hi"}],"stream":true}""", Eldrim);
        Assert.Contains("message_stop", await msg.Content.ReadAsStringAsync());
        using var resp = await host.PostAsync("/v1/responses", """{"model":"eldrim/resp","input":"test","stream":true,"store":false}""", Eldrim);
        Assert.Contains("response.completed", await resp.Content.ReadAsStringAsync());
        using var translated = await host.PostAsync("/v1/responses", """{"model":"eldrim/vendor/alias","input":"hi"}""", Eldrim);
        Assert.Equal(4, (int?)(await Body(translated))["usage"]?["input_tokens"]);
        using var wrong = await host.PostAsync(Chat, """{"model":"eldrim/decide","messages":[{"role":"user","content":"hi"}]}""", Eldrim);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.StatusCode);
        Assert.Equal(3, host.Requests.Count(r => r.Method == "POST"));
    }

    [Fact]
    public async Task Eldrim_decisions_and_embeddings_use_native_usage_without_account_calls()
    {
        await using var host = await Start(r => r.Path switch
        {
            Models => Json(EldrimCatalog),
            "/v1/systemone" when (string?)r.Body?["state"] == "signed" && (string?)r.Body?["questions"]?["check"]?["type"] == "noul"
                => Json("""{"model":"decide","answers":{"check":{"type":"noul","noul":0.9}},"usage":{"input_tokens":9,"output_tokens":2}}"""),
            "/v1/embeddings" => Json("""{"object":"list","model":"chat","data":[{"object":"embedding","index":0,"embedding":[0.5]}],"usage":{"prompt_tokens":8,"total_tokens":8}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var decision = await host.PostAsync("/v1/decisions", """{"model":"eldrim/decide","input":"signed","questions":[{"name":"check","type":"predicate","instructions":"Is it signed?"}]}""", Eldrim);
        Assert.Contains("0.9", (await Body(decision)).ToJsonString());
        using var vectors = await host.PostAsync("/api/embeddings", """{"model":"eldrim/chat","values":["test"]}""", Eldrim);
        Assert.Equal(0.000008m, (decimal?)(await Body(vectors))["providerMetadata"]?["gateway"]?["cost"]);
        Assert.DoesNotContain(host.Requests, r => r.Path.StartsWith("/v1/eldrim/"));
    }

    [Fact]
    public async Task TrustRoute_preserves_classification_preset_reasoning_sovereignty_and_policy_errors()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal(Chat, r.Path);
            Assert.Equal("@preset/claims", (string?)r.Body?["model"]);
            var answer = r.Headers[Sensitive.Item1] switch
            {
                "client-identifying" => Sse("""{"id":"c","choices":[{"index":0,"delta":{"reasoning_content":"plan"}}]}""",
                    """{"id":"c","choices":[{"index":0,"delta":{"content":"hi"},"finish_reason":"stop"}]}""",
                    """{"id":"c","choices":[],"usage":{"total_tokens":12}}""", "[DONE]"),
                "internal" => Json("""{"id":"c","model":"apertus","choices":[{"index":0,"message":{"role":"assistant","content":"hi"},"finish_reason":"stop"}],"trustroute":{"sovereign":true,"jurisdiction":"CH"},"trustroute_healed":true}"""),
                _ => Json("""{"error":{"message":"No permitted provider","type":"policy_error","code":"sovereignty_policy_denied"}}""", HttpStatusCode.Forbidden)
            };
            answer.Headers.Add("X-TrustRoute-Request-Id", "tr_req_1");
            if (answer.IsSuccessStatusCode) answer.Headers.Add("X-TrustRoute-Sovereign", "true");
            return answer;
        });
        const string request = """{"model":"trustroute/@preset/claims","messages":[{"role":"user","content":"hi"}],"thinking":{"type":"enabled"}}""";
        using var chat = await host.PostAsync(Chat, request, Trust, (Sensitive.Item1, "internal"));
        var body = await Body(chat);
        Assert.Equal("CH", (string?)body["trustroute"]?["jurisdiction"]);
        Assert.True((bool?)body["trustroute_healed"]);
        using var stream = await host.PostAsync(Chat, request.Replace("\"messages\"", "\"stream\":true,\"messages\""), Trust, Sensitive);
        Assert.Equal("true", Assert.Single(stream.Headers.GetValues("X-TrustRoute-Sovereign")));
        var text = await stream.Content.ReadAsStringAsync();
        Assert.Contains("reasoning_content", text);
        Assert.Contains("\"total_tokens\":12", text);
        Assert.Contains("[DONE]", text);
        using var denied = await host.PostAsync(Chat, request, Trust, (Sensitive.Item1, "secret"));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains("sovereignty_policy_denied", await denied.Content.ReadAsStringAsync());
        Assert.Equal("tr_req_1", Assert.Single(denied.Headers.GetValues("X-TrustRoute-Request-Id")));
        Assert.Equal(3, host.Requests.Count);
    }

    [Fact]
    public async Task TrustRoute_rerank_and_transcription_forward_the_native_policy()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal(Sensitive.Item2, r.Headers[Sensitive.Item1]);
            return r.Path switch
            {
                "/v1/rerank" when (int?)r.Body?["top_n"] == 1 => Json("""{"results":[{"index":1,"relevance_score":0.8}],"trustroute":{"jurisdiction":"CH"}}"""),
                "/v1/audio/transcriptions" when r.RawBody!.Contains("whisper") => Json("""{"text":"hello","trustroute":{"sovereign":true}}"""),
                _ => throw new InvalidOperationException(r.Path)
            };
        });
        using var rank = await host.PostAsync("/api/rerank", """{"model":"trustroute/rank","query":"hi","topN":1,"documents":{"type":"text","values":["a","b"]}}""", Trust, Sensitive);
        Assert.Equal(1, (int?)(await Body(rank))["ranking"]?[0]?["index"]);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("trustroute/whisper"), "model");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        using var transcript = await host.PostFormAsync("/v1/audio/transcriptions", form, Trust, Sensitive);
        Assert.True((bool?)(await Body(transcript))["trustroute"]?["sovereign"]);
    }

    [Fact]
    public async Task ModelRush_polls_images_and_videos_without_resubmitting_or_leaking_headers()
    {
        var polls = 0;
        await using var host = await Start(r => r.Path switch
        {
            Models => Json(RushCatalog), "/api/model-pricing" => Json(Prices),
            "/v1/images/generations" when (int?)r.Body?["width"] == 768 && r.Body?["size"] == null
                => Json("""{"id":"p1","poll_url":"https://api.modelrush.ai/v1/predictions/p1"}""", HttpStatusCode.Accepted),
            "/v1/predictions/p1" => Json("""{"id":"p1","status":"succeeded","outputs":["https://media.example.com/a.png"]}"""),
            "/a.png" => Media("image/png"),
            "/v1/videos/generations" when (string?)r.Body?["ratio"] == "16:9" && (bool?)r.Body?["audio"] == false
                => Json("""{"id":"v1","status":"queued","poll_url":"/v1/videos/generations/v1","billing":{"maximum_charge_cents":20}}""", HttpStatusCode.Accepted),
            "/v1/videos/generations/v1" when ++polls == 1 => Json("""{"id":"v1","model":"modelrush/wan3","status":"in_progress"}"""),
            "/v1/videos/generations/v1" => Json("""{"id":"v1","model":"modelrush/wan3","status":"completed","video_url":"https://media.example.com/a.mp4"}"""),
            "/a.mp4" => Media("video/mp4"), _ => throw new InvalidOperationException(r.Path)
        });
        using var image = await host.PostAsync("/v1/images/generations", """{"model":"modelrush/modelrush/image","prompt":"draw","size":"768x1024"}""", Rush);
        Assert.Equal("AQID", (string?)(await Body(image))["data"]?[0]?["b64_json"]);
        using var start = await host.PostAsync("/api/videos", """{"model":"modelrush/modelrush/wan3","prompt":"wave","duration":5,"generateAudio":false,"aspectRatio":"16:9"}""", Rush, ("Idempotency-Key", "test-request"));
        var job = await Body(start);
        Assert.Null(job["providerMetadata"]?["gateway"]?["cost"]);
        var path = "/api/videos/" + (string?)job["operation"];
        using var pending = await host.GetAsync(path, Rush);
        Assert.Equal("pending", (string?)(await Body(pending))["status"]);
        using var done = await host.GetAsync(path, Rush);
        Assert.Equal("AQID", (string?)(await Body(done))["videos"]?[0]?["data"]);
        Assert.Equal(2, host.Requests.Count(r => r.Method == "POST"));
    }

    [Fact]
    public async Task Eldrim_native_completions_are_backend_only_and_require_the_advertised_endpoint()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Providers:eldrim:ApiKey"] = Eldrim.Item2 }).Build());
        services.AddEldrim();
        services.AddHttpClient("eldrim").ConfigurePrimaryHttpMessageHandler(() => new CompletionHandler());
        await using var container = services.BuildServiceProvider();
        await using var scope = container.CreateAsyncScope();
        var native = scope.ServiceProvider.GetRequiredService<EldrimCompletions>();
        var request = JsonSerializer.SerializeToElement(new { model = "text", prompt = "Hi", max_tokens = 8 });
        var completion = await native.CompleteAsync(request);
        Assert.Equal("ok", completion.GetProperty("choices")[0].GetProperty("text").GetString());
        var frames = await native.StreamAsync(request).ToListAsync();
        Assert.Equal(2, frames.Count);
        Assert.Equal(5, frames[1].GetProperty("usage").GetProperty("total_tokens").GetInt32());
        await Assert.ThrowsAsync<ProviderRequestException>(() => native.CompleteAsync(JsonSerializer.SerializeToElement(new { model = "msg", prompt = "Hi" })));
    }

    private sealed class CompletionHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("Bearer " + Eldrim.Item2, request.Headers.Authorization?.ToString());
            if (request.RequestUri!.AbsolutePath == Models) return Json(EldrimCatalog);
            Assert.Equal("/v1/completions", request.RequestUri.AbsolutePath);
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            Assert.Equal("Hi", (string?)body["prompt"]);
            Assert.Null(body["messages"]);
            const string text = """{"model":"text","choices":[{"index":0,"text":"ok","finish_reason":"stop"}]}""";
            return (bool?)body["stream"] == true ? Sse(text, """{"choices":[],"usage":{"prompt_tokens":4,"completion_tokens":1,"total_tokens":5}}""", "[DONE]") : Json(text);
        }
    }

    [Theory]
    [InlineData("eldrim/chat", "0.000008")]
    [InlineData("modelrush/modelrush/text", "0.000006")]
    public async Task Chat_compatibility_requests_usage_and_prices_the_final_empty_choice_frame(string model, string cost)
    {
        var key = model.StartsWith("eldrim/") ? Eldrim : Rush;
        await using var host = await Start(r => r.Path switch
        {
            Models => Json(key == Eldrim ? EldrimCatalog : RushCatalog), "/api/model-pricing" => Json(Prices),
            Chat when (bool?)r.Body?["stream_options"]?["include_usage"] == true => Sse(
                """{"id":"c","choices":[{"index":0,"delta":{"content":"hi"},"finish_reason":"stop"}]}""",
                """{"id":"c","choices":[],"usage":{"prompt_tokens":4,"completion_tokens":2,"total_tokens":6}}""", "[DONE]"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/chat", $$"""{"model":"{{model}}","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}""", key);
        var stream = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"cost\":" + cost, stream);
        Assert.Contains("[DONE]", stream);
    }

    [Fact]
    public async Task ModelRush_does_not_guess_a_regional_price_or_override_native_tools()
    {
        await using var host = await Start(r => r.Path switch
        {
            Models => Json(RushCatalog),
            "/api/model-pricing" => Json("""
                {"models":[{"modelId":"modelrush/text","billingEnabled":true,"currency":"USD","inputMicrousdPerMillion":500000,"outputMicrousdPerMillion":2000000,"region":"eu-frankfurt"},
                  {"modelId":"modelrush/text","billingEnabled":true,"currency":"USD","inputMicrousdPerMillion":600000,"outputMicrousdPerMillion":2500000,"region":"sg-singapore"}]}
                """),
            Chat when (string?)r.Body?["tools"]?[0]?["function"]?["name"] == "search" => Json("""
                {"id":"c","model":"modelrush/text","choices":[{"index":0,"message":{"role":"assistant","tool_calls":[{"id":"call_1","type":"function","function":{"name":"search","arguments":"{}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":4,"completion_tokens":2,"total_tokens":6}}
                """),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync(Chat, """
            {"model":"modelrush/modelrush/text","messages":[{"role":"user","content":"search"}],"tools":[{"type":"function","function":{"name":"search","parameters":{"type":"object"}}}]}
            """, Rush);
        var result = await Body(response);
        Assert.Equal("call_1", (string?)result["choices"]?[0]?["message"]?["tool_calls"]?[0]?["id"]);
        Assert.Null(result["metadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task ModelRush_prices_only_the_returned_region_and_preserves_free_evaluations()
    {
        var calls = 0;
        await using var host = await Start(r => r.Path switch
        {
            Models => Json(RushCatalog),
            "/api/model-pricing" => Json("""
                {"models":[{"modelId":"modelrush/text","billingEnabled":false,"currency":"USD","inputMicrousdPerMillion":500000,"outputMicrousdPerMillion":2000000,"region":"eu-frankfurt"},
                  {"modelId":"modelrush/text","billingEnabled":true,"currency":"USD","inputMicrousdPerMillion":600000,"outputMicrousdPerMillion":2500000,"region":"sg-singapore"}]}
                """),
            Chat => Json($$$"""
                {"id":"c","model":"modelrush/text","modelrush_region":"{{{(++calls == 1 ? "sg-singapore" : "eu-frankfurt")}}}","choices":[{"index":0,"message":{"role":"assistant","content":"hi"},"finish_reason":"stop"}],"usage":{"prompt_tokens":4,"completion_tokens":2,"total_tokens":6}}
                """),
            _ => throw new InvalidOperationException(r.Path)
        });
        const string input = """{"model":"modelrush/modelrush/text","messages":[{"role":"user","content":"hi"}]}""";
        using var paid = await host.PostAsync(Chat, input, Rush);
        Assert.Equal(0.0000074m, (decimal?)(await Body(paid))["metadata"]?["gateway"]?["cost"]);
        using var free = await host.PostAsync(Chat, input, Rush);
        Assert.Equal(0m, (decimal?)(await Body(free))["metadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task ModelRush_speech_and_transcription_preserve_audio_and_native_options()
    {
        await using var host = await Start(r => r.Path switch
        {
            Models => Json(RushCatalog), "/api/model-pricing" => Json(Prices),
            "/v1/audio/speech" when (string?)r.Body?["voice"] == "Cherry" => Media("audio/wav"),
            "/v1/audio/transcriptions" when r.RawBody!.Contains("enable_itn") => Json("""{"text":"hello","generation_request_id":"g1","modelrush_region":"sg-singapore"}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var speech = await host.PostAsync("/v1/audio/speech", """{"model":"modelrush/modelrush/say","voice":"Cherry","input":"Hi","response_format":"wav"}""", Rush);
        Assert.Equal(new byte[] { 1, 2, 3 }, await speech.Content.ReadAsByteArrayAsync());
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("modelrush/modelrush/asr"), "model");
        form.Add(new StringContent("true"), "enable_itn");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        using var transcript = await host.PostFormAsync("/v1/audio/transcriptions", form, Rush);
        Assert.Equal("g1", (string?)(await Body(transcript))["generation_request_id"]);
    }

    [Theory]
    [InlineData("predictions", "expired")]
    [InlineData("videos/generations", "completed")]
    public async Task ModelRush_expired_jobs_are_terminal_and_never_resubmitted(string path, string state)
    {
        await using var host = await Start(r => r.Path switch
        {
            Models => Json(RushCatalog),
            "/v1/videos/generations" => Json($$"""{"id":"job","status":"queued","poll_url":"/v1/{{path}}/job"}""", HttpStatusCode.Accepted),
            _ when r.Path == $"/v1/{path}/job" => Json($$"""{"id":"job","model":"modelrush/wan3","status":"{{state}}","output_expired":true}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var start = await host.PostAsync("/api/videos", """{"model":"modelrush/modelrush/wan3","prompt":"wave"}""", Rush);
        using var status = await host.GetAsync("/api/videos/" + (string?)(await Body(start))["operation"], Rush);
        Assert.Equal("error", (string?)(await Body(status))["status"]);
        Assert.Single(host.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task ModelRush_rejects_untrusted_polling_and_unsigned_Wan_Animate()
    {
        await using var host = await Start(r => r.Path == Models ? Json(RushCatalog)
            : Json("""{"id":"v1","poll_url":"https://attacker.example/v1/videos/generations/v1"}""", HttpStatusCode.Accepted));
        using var blocked = await host.PostAsync("/api/videos", """{"model":"modelrush/modelrush/wan-animate","prompt":"test"}""", Rush);
        Assert.False(blocked.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
        using var bad = await host.PostAsync("/api/videos", """{"model":"modelrush/modelrush/wan3","prompt":"test"}""", Rush);
        Assert.False(bad.IsSuccessStatusCode);
        Assert.Single(host.Requests, r => r.Method == "POST");
    }
}
