using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class OlaverseAlemPlusAvernicTests
{
    private static readonly (string, string) Ola = ("X-OlaverseLab-Key", "olaverse-fixture-key");
    private static readonly (string, string) Avernic = ("X-Avernic-Key", "avernic-fixture-key");
    private const string Models = """
        {"object":"list","data":[
          {"id":"purplemist-mini-2.0","status":"available","endpoint":"/v1/decide","billing_unit":"token","pricing":{"unit":"token","input":0.02,"output":0,"prompt":"0.00000002","completion":"0"}},
          {"id":"mist-tts-mini-1.0","status":"available","endpoint":"/v1/speech","voices":{"yor":["yetunde"]},"billing_unit":"character","pricing":{"unit":"character","price":10,"per":1000000}},
          {"id":"mist-tts-1.1","status":"available","endpoint":"/v1/speech","billing_unit":"character","pricing":{"unit":"character","price":15,"per":1000000}},
          {"id":"mist-qg-1.1","status":"available","chat_completions":true,"billing_unit":"token","pricing":{"unit":"token","input":0.1,"output":0.4,"prompt":"0.0000001","completion":"0.0000004"}},
          {"id":"mist-qg-instruct-1.0","status":"available","chat_completions":true},
          {"id":"mist-extract-1.0","status":"available","chat_completions":true},
          {"id":"lid-lite-608","status":"available","endpoint":"/v1/language-id","chat_completions":false},
          {"id":"disabled","status":"unavailable","chat_completions":true}]}
        """;

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> upstream, bool publicListing = false)
        => StartAsync(upstream, configure: s => s.AddOlaverseLab().AddAvernic(),
            configureHost: b => b.Configuration["Providers:olaverselab:AllowKeylessModelListing"] = publicListing.ToString(),
            additionalHttpClients: ["olaverselab", "avernic"], fixtureProviderSettings: false);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Completion(string model, string usage) => Json($$$"""
        {"id":"chat-test","model":"{{{model}}}","object":"chat.completion","created":1700000000,"choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{{{usage}}}}
        """);

    [Fact]
    public async Task Discovery_uses_public_Olaverse_and_authenticated_Avernic_without_duplicate_prefixes()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/models", r.Path);
            if (r.Host == "api.olaverselab.com")
            {
                Assert.False(r.Headers.ContainsKey("Authorization"));
                return Json(Models);
            }
            Assert.Equal("api.avernic.com", r.Host);
            Assert.Equal("Bearer avernic-fixture-key", r.Headers["Authorization"]);
            return Json("""{"data":[{"id":"avernic/atlas-72b"},{"id":"avernic/embed-1"}]}""");
        }, publicListing: true);
        using var response = await host.GetAsync("/v1/models", Avernic);
        var models = (await Body(response))["data"]!.AsArray().OfType<JsonObject>().ToDictionary(m => (string)m["id"]!);
        Assert.Equal(6, models.Keys.Count(k => k.StartsWith("olaverselab/")));
        Assert.Equal("decision", (string?)models["olaverselab/purplemist-mini-2.0"]["type"]);
        Assert.Equal(0.0000001m, (decimal?)models["olaverselab/mist-qg-1.1"]["pricing"]?["input"]);
        Assert.Null(models["olaverselab/mist-tts-mini-1.0"]["pricing"]);
        Assert.Contains("yetunde", (string?)models["olaverselab/mist-tts-mini-1.0"]["description"]);
        Assert.Equal("embedding", (string?)models["avernic/embed-1"]["type"]);
        Assert.Equal("language", (string?)models["avernic/atlas-72b"]["type"]);
    }

    [Theory]
    [InlineData("mist-qg-1.1", true)]
    [InlineData("mist-extract-1.0", false)]
    public async Task Olaverse_chat_uses_live_token_rates_only_when_present(string model, bool priced)
    {
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/models")
            {
                Assert.False(r.Headers.ContainsKey("Authorization"));
                return Json(Models);
            }
            Assert.Equal("/v1/chat/completions", r.Path);
            Assert.Equal("Bearer olaverse-fixture-key", r.Headers["Authorization"]);
            Assert.Equal(model, (string?)r.Body?["model"]);
            return Completion(model, """{"prompt_tokens":12,"completion_tokens":3,"total_tokens":15,"documents":1}""");
        });
        using var response = await host.PostAsync("/v1/chat/completions", $$$"""{"model":"olaverselab/{{{model}}}","messages":[{"role":"user","content":"text"}]}""", Ola);
        var body = await Body(response);
        Assert.Equal(1, (int?)body["usage"]?["documents"]);
        Assert.Equal(priced ? 0.0000024m : (decimal?)null, (decimal?)body["metadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task Olaverse_System_One_preserves_native_answers_images_and_meter()
    {
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/models") return Json(Models);
            Assert.Equal("/v1/systemone", r.Path);
            Assert.Equal("noul", (string?)r.Body?["questions"]?["ok"]?["type"]);
            Assert.Equal("data:image/png;base64,AQID", (string?)r.Body?["images"]?[0]);
            return Json("""{"model":"purplemist-mini-2.0","answers":{"ok":{"type":"noul","noul":0.97}},"usage":{"input_tokens":312,"output_tokens":0,"decisions":1}}""");
        });
        using var response = await host.PostAsync("/api/decisions", """
            {"model":"olaverselab/purplemist-mini-2.0","state":[{"type":"text","text":"receipt"}],"questions":{"ok":{"type":"boolean","instructions":"Paid?"}},"providerOptions":{"olaverselab":{"images":["data:image/png;base64,AQID"]}}}
            """, Ola);
        var result = await Body(response);
        Assert.Equal(0.97, (double?)result["answers"]?["ok"]?["probability"]);
        Assert.Equal(1, (int?)result["providerMetadata"]?["olaverselab"]?["usage"]?["decisions"]);
        Assert.Equal(0.00000624m, (decimal?)result["providerMetadata"]?["gateway"]?["cost"]);

        using var native = await host.PostAsync("/v1/decisions", """
            {"model":"olaverselab/purplemist-mini-2.0","input":"receipt","images":["data:image/png;base64,AQID"],
             "questions":[{"type":"predicate","name":"ok","instructions":"Paid?"}]}
            """, Ola);
        var translated = await Body(native);
        Assert.Equal(0.97, (double?)translated["answers"]?[0]?["probability"]);
        Assert.Equal(312, (int?)translated["usage"]?["total_tokens"]);
        Assert.Equal(1, (int?)translated["providerMetadata"]?["olaverselab"]?["usage"]?["decisions"]);
        Assert.Equal(0.00000624m, (decimal?)translated["providerMetadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task Speech_preserves_native_usage_and_charges_reported_characters_not_script_length()
    {
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/models") return Json(Models);
            Assert.Equal("/v1/speech", r.Path);
            Assert.Equal("yor", (string?)r.Body?["language"]);
            Assert.Equal("yetunde", (string?)r.Body?["voice"]);
            Assert.Equal("Hello", (string?)r.Body?["text"]);
            Assert.False((bool?)r.Body?["stream"]);
            return Json("""{"audio":"AQID","format":"mp3","model":"mist-tts-mini-1.0","warnings":["note"],"usage":{"characters":24}}""");
        });
        using var response = await host.PostAsync("/api/speech", """{"model":"olaverselab/mist-tts-mini-1.0","text":"Hello","voice":"yetunde","language":"yor"}""", Ola);
        var body = await Body(response);
        Assert.Equal("AQID", (string?)body["audio"]?["base64"]);
        Assert.Equal(24, (int?)body["usage"]?["characters"]);
        Assert.Equal("note", (string?)body["providerMetadata"]?["olaverselab"]?["warnings"]?[0]);
        Assert.Equal(0.00024m, (decimal?)body["providerMetadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task Speech_stream_preserves_sentence_boundaries_and_charges_only_the_final_meter()
    {
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/models") return Json(Models);
            Assert.True((bool?)r.Body?["stream"]);
            Assert.Equal("One. Two.", (string?)r.Body?["text"]);
            return Sse("""{"index":0,"audio":"AQ==","format":"mp3"}""", """{"index":1,"audio":"Ag==","format":"mp3"}""",
                """{"done":true,"model":"mist-tts-1.1","usage":{"characters":55}}""");
        });
        using var response = await host.PostAsync("/api/speech/stream", """
            {"model":"olaverselab/mist-tts-1.1","voice":"grace","text":[{"type":"text","text":"One. "},{"type":"text","text":"Two."}]}
            """, Ola);
        var events = await GatewayTests.Success(response);
        Assert.Contains("AQ==", events);
        Assert.True(events.IndexOf("Ag==", StringComparison.Ordinal) > events.IndexOf("AQ==", StringComparison.Ordinal));
        Assert.Contains("\"inputCharacters\":55", events);
        Assert.Contains("\"cost\":0.000825", events);
    }

    [Fact]
    public async Task Speech_chat_preserves_the_audio_tool_result_without_estimating_missing_characters()
    {
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/models") return Json(Models);
            Assert.Equal("/v1/speech", r.Path);
            Assert.Equal("grace", (string?)r.Body?["voice"]);
            Assert.Equal("wav", (string?)r.Body?["format"]);
            return Json("""{"model":"mist-tts-1.1","audio":"AQIDBA==","format":"wav","duration":1.25}""");
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"olaverselab/mist-tts-1.1","messages":[{"role":"user","parts":[{"type":"text","text":"Hello"}]}],
             "providerMetadata":{"olaverselab":{"voice":"grace","format":"wav"}}}
            """, Ola);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("synthesize_speech", wire);
        Assert.Contains("\"providerExecuted\":true", wire);
        Assert.Contains("AQIDBA==", wire);
        Assert.DoesNotContain("\"cost\":", wire);
    }

    [Fact]
    public async Task Speech_returns_success_without_cost_when_public_pricing_is_down()
    {
        await using var host = await Start(r => r.Path == "/v1/models" ? Json("{}", HttpStatusCode.ServiceUnavailable)
            : Json("""{"audio":"AQID","format":"mp3","model":"mist-tts-mini-1.0","usage":{"characters":24}}"""));
        using var response = await host.PostAsync("/api/speech", """{"model":"olaverselab/mist-tts-mini-1.0","text":"Hello","voice":"grace"}""", Ola);
        var body = await Body(response);
        Assert.Equal(24, (int?)body["usage"]?["characters"]);
        Assert.Null(body["providerMetadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task AlemPlus_filters_static_models_and_never_uses_another_services_key()
    {
        await using var host = await StartAsync(r =>
        {
            Assert.Equal("llm.alem.ai", r.Host);
            var model = (string)r.Body!["model"]!;
            Assert.Equal($"Bearer fixture-{model}", r.Headers["Authorization"]);
            return r.Path switch
            {
                "/chat/completions" when model == "gpt-oss" => Completion(model, """{"prompt_tokens":4,"completion_tokens":2,"total_tokens":6}"""),
                "/v1/chat/completions" when model == "deepseek-ocr" => Completion(model, "null"),
                "/v1/embeddings" => Json("""{"data":[{"index":0,"embedding":[0.5]}],"usage":{"prompt_tokens":2,"total_tokens":2}}"""),
                "/v1/rerank" when (int?)r.Body["top_n"] == 1 => Json("""{"results":[{"index":0,"relevance_score":0.8,"document":{"text":"doc"}}]}"""),
                _ => throw new InvalidOperationException(r.Path)
            };
        }, configure: s => s.AddAlemPlus(), headerAuth: false, additionalHttpClients: ["alemplus"], configureHost: b =>
        {
            foreach (var model in new[] { "gpt-oss", "deepseek-ocr", "text-1024", "reranker" })
                b.Configuration[$"Providers:alemplus:Models:{model}:ApiKey"] = "fixture-" + model;
        });
        using var listing = await host.GetAsync("/v1/models");
        Assert.Equal(4, (await Body(listing))["data"]!.AsArray().Count(m => ((string?)m?["id"])?.StartsWith("alemplus/") == true));
        foreach (var model in new[] { "gpt-oss", "deepseek-ocr" })
        {
            using var chat = await host.PostAsync("/v1/chat/completions", $$$"""{"model":"alemplus/{{{model}}}","messages":[{"role":"user","content":"text"}]}""");
            Assert.Null((await Body(chat))["metadata"]?["gateway"]?["cost"]);
        }
        using var embed = await host.PostAsync("/v1/embeddings", """{"model":"alemplus/text-1024","input":["text"]}""");
        Assert.Equal(0.5, (double?)(await Body(embed))["data"]?[0]?["embedding"]?[0]);
        using var rank = await host.PostAsync("/api/rerank", """{"model":"alemplus/reranker","query":"q","documents":{"type":"text","values":["doc"]},"topN":1}""");
        Assert.Equal("doc", (string?)(await Body(rank))["providerMetadata"]?["alemplus"]?["results"]?[0]?["document"]?["text"]);
        using var missing = await host.PostAsync("/v1/chat/completions", """{"model":"alemplus/kazllm","messages":[{"role":"user","content":"text"}]}""");
        Assert.False(missing.IsSuccessStatusCode);
        Assert.Equal(4, host.Requests.Count);
    }

    [Fact]
    public async Task Provider_wide_key_does_not_authorize_an_Alem_service()
    {
        await using var host = await StartAsync(configure: s => s.AddAlemPlus(), headerAuth: false, additionalHttpClients: ["alemplus"],
            configureHost: b => b.Configuration["Providers:alemplus:ApiKey"] = "never-use-provider-wide-key");
        using var response = await host.PostAsync("/v1/chat/completions", """{"model":"alemplus/alemllm","messages":[{"role":"user","content":"Hi"}]}""");
        Assert.False(response.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Avernic_embedding_keeps_native_namespace_and_unpriced_usage()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/embeddings", r.Path);
            Assert.Equal("avernic/embed-1", (string?)r.Body?["model"]);
            return Json("""{"object":"list","model":"avernic/embed-1","data":[{"object":"embedding","embedding":[0.5],"index":0}],"usage":{"prompt_tokens":12,"total_tokens":12}}""");
        });
        using var response = await host.PostAsync("/api/embeddings", """{"model":"avernic/embed-1","values":["text"]}""", Avernic);
        var result = await Body(response);
        Assert.Equal(12, (int?)result["response"]?["body"]?["usage"]?["prompt_tokens"]);
        Assert.Null(result["providerMetadata"]?["gateway"]?["cost"]);
    }

    [Theory]
    [InlineData("avernic", "avernic/atlas-72b")]
    [InlineData("olaverselab", "mist-qg-1.1")]
    public async Task Streaming_chat_keeps_usage_on_the_terminal_chunk(string provider, string native)
    {
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/models") return Json(Models);
            Assert.Equal("/v1/chat/completions", r.Path);
            Assert.True((bool?)r.Body?["stream"]);
            Assert.Equal(native, (string?)r.Body?["model"]);
            return Sse($$$"""{"id":"c","object":"chat.completion.chunk","model":"{{{native}}}","created":1,"choices":[{"index":0,"delta":{"role":"assistant","content":"hello"},"finish_reason":"stop"}]}""",
                $$$"""{"id":"c","object":"chat.completion.chunk","model":"{{{native}}}","created":1,"choices":[],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11,"cached_tokens":2}}""", "[DONE]");
        });
        var model = provider == "avernic" ? native : provider + "/" + native;
        using var response = await host.PostAsync("/v1/chat/completions", $$$"""
            {"model":"{{{model}}}","stream":true,"stream_options":{"include_usage":true},"messages":[{"role":"user","content":"Hi"}]}
            """, provider == "avernic" ? Avernic : Ola);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("\"cached_tokens\":2", wire);
        Assert.Contains("[DONE]", wire);
        Assert.Equal(1, wire.Split("\"cost\":").Length - 1);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(9, false)]
    [InlineData(null, false)]
    public async Task Avernic_preserves_options_and_only_prices_consistent_cache_counts(int? cached, bool priced)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/chat/completions", r.Path);
            Assert.Equal("avernic/atlas-72b", (string?)r.Body?["model"]);
            Assert.Equal("high", (string?)r.Body?["reasoning_effort"]);
            Assert.Equal("json_object", (string?)r.Body?["response_format"]?["type"]);
            var usage = new JsonObject { ["prompt_tokens"] = 8, ["completion_tokens"] = 3, ["total_tokens"] = 11 };
            if (cached.HasValue) usage["cached_tokens"] = cached.Value;
            return Completion("avernic/atlas-72b", usage.ToJsonString());
        });
        using var response = await host.PostAsync("/v1/chat/completions", """
            {"model":"avernic/atlas-72b","messages":[{"role":"user","content":"json"}],"reasoning_effort":"high","response_format":{"type":"json_object"}}
            """, Avernic);
        var body = await Body(response);
        Assert.Equal(cached, (int?)body["usage"]?["cached_tokens"]);
        Assert.Equal(priced ? 0.0000111m : (decimal?)null, (decimal?)body["metadata"]?["gateway"]?["cost"]);
    }
}
