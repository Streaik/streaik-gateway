using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers.Infomaniak;
using Streaik.Providers.Kilo;
using Streaik.Providers.LectoAI;

namespace Streaik.Gateway.Tests;

public sealed class KiloLectoAIInfomaniakTests
{
    private static readonly (string, string) Kilo = ("x-kilo-key", "kilo-secret");
    private static readonly (string, string) Lecto = ("x-lectoai-key", "lecto-secret");
    private static readonly (string, string) Infomaniak = ("x-infomaniak-key", "tenant-a-key");
    private static readonly (string, string) OtherTenant = ("x-infomaniak-key", "tenant-b-key");
    private const string ChatUsage = """
        {"prompt_tokens":4,"completion_tokens":2,"total_tokens":6,"cost_details":{"upstream_inference_cost":"0.00125","raw":[true,null]}}
        """;
    private const string Catalog = """
        {"data":[{"name":"vendor/chat","last_updated_at":"2026-01-01T00:00:00Z"},{"name":"photomaker-v2"},
        {"name":"custom-art","type":"image"},{"name":"whisper-1"},{"name":"rerank-v3"}]}
        """;

    [Fact]
    public async Task Models_keep_native_ids_pricing_and_only_selectable_languages()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/gateway/models" => KiloCatalog(request),
            "/v1/translate/languages" => Languages(request),
            "/1/ai/models" => InfomaniakCatalog(request),
            _ => throw Unexpected(request)
        });
        using var response = await host.GetAsync("/v1/models", Kilo, Lecto, Infomaniak);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        Assert.Equal(4096, (int?)models["kilo/vendor/chat"]!["context_window"]);
        var price = models["kilo/vendor/chat"]!["pricing"]!;
        Assert.Equal("0.00000125", price["input"]!.ToString());
        Assert.Equal("0", price["output"]!.ToString());
        Assert.Equal("Translate to German", (string?)models["lectoai/translate/de"]!["name"]);
        Assert.DoesNotContain("lectoai/translate/en", models.Keys);
        Assert.Equal("image", (string?)models["infomaniak/photomaker-v2"]!["type"]);
        Assert.Equal("image", (string?)models["infomaniak/custom-art"]!["type"]);
        Assert.Equal("transcription", (string?)models["infomaniak/whisper-1"]!["type"]);
        Assert.Equal("reranking", (string?)models["infomaniak/rerank-v3"]!["type"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Kilo_chat_keeps_native_fields_and_normalizes_provider_cost(bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.kilo.ai", "/api/gateway/chat/completions"), (request.Host, request.Path));
            Assert.Equal("Bearer kilo-secret", request.Headers["Authorization"]);
            Assert.Equal("vendor/chat", (string?)request.Body!["model"]);
            Assert.Equal(1234567890123456789L, (long?)request.Body["route"]!["trace"]);
            Assert.Null(request.Body["kilo"]);
            Assert.Equal(stream, request.Stream);
            return Chat(request, usage: ChatUsage);
        });
        using var response = await host.PostAsync("/v1/chat/completions", $$$"""
            {"model":"kilo/vendor/chat","messages":[{"role":"user","content":"test"}],"stream":{{{stream.ToString().ToLowerInvariant()}}},
            "kilo":{"route":{"trace":1234567890123456789},"model":"wrong"}}
            """, Kilo);
        var wire = await GatewayTests.Success(response);
        var result = stream ? Events(wire).Single(item => item["usage"] is not null) : JsonNode.Parse(wire)!;
        Assert.Equal(0.00125m, (decimal?)result["metadata"]!["gateway"]!["cost"]);
        Assert.Equal(0.00125m, (decimal?)result["usage"]!["cost"]);
        Assert.Equal("0.00125", (string?)result["usage"]!["cost_details"]!["upstream_inference_cost"]);
        Assert.True((bool?)result["trace"]!["future"]![0]);
        if (stream) Assert.Contains("[DONE]", wire);
    }

    [Theory]
    [InlineData("/v1/responses", """{"input":"hello"}""")]
    [InlineData("/v1/messages", """{"max_tokens":16,"messages":[{"role":"user","content":"hello"}]}""")]
    [InlineData("/api/chat", """{"messages":[{"id":"1","role":"user","parts":[{"type":"text","text":"hello"}]}]}""")]
    public async Task Kilo_chat_bridges_existing_protocols(string path, string input)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/api/gateway/chat/completions", request.Path);
            return Chat(request, usage: ChatUsage);
        });
        var body = JsonNode.Parse(input)!.AsObject();
        body["model"] = "kilo/vendor/chat";
        using var response = await host.PostAsync(path, body.ToJsonString(), Kilo);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("chat output", wire);
        Assert.Contains("0.00125", wire);
    }

    [Theory]
    [InlineData("""{"translations":{"de":["eins","zwei"]},"trace":{"number":8}}""")]
    [InlineData("""{"translations":[{"translated_texts":["eins","zwei"]}],"trace":{"number":8}}""")]
    [InlineData("""{"translations":[{"translated_text":"eins"},{"translated_text":"zwei"}],"trace":{"number":8}}""")]
    public async Task LectoAI_responses_translates_ordered_parts_and_preserves_raw_result(string result)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.lecto.ai", "/v1/translate/text"), (request.Host, request.Path));
            Assert.Equal("lecto-secret", request.Headers["X-API-Key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            Assert.Equal("[\"one\",\"two\"]", request.Body!["texts"]!.ToJsonString());
            Assert.Equal("de", (string?)request.Body["to"]![0]);
            Assert.Null(request.Body["stream"]);
            Assert.Null(request.Body["from"]);
            return FixtureHost.Json(result);
        });
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"lectoai/translate/de","input":[{"role":"user","content":[{"type":"input_text","text":"one"},{"type":"input_text","text":"two"}]}]}
            """, Lecto);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("eins\\nzwei", wire);
        Assert.Contains("\"trace\":{\"number\":8}", wire);
    }

    [Fact]
    public async Task LectoAI_vercel_translates_only_the_latest_user_turn_and_keeps_raw_metadata()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/translate/text", request.Path);
            Assert.Equal("[\"one\",\"two\"]", request.Body!["texts"]!.ToJsonString());
            return FixtureHost.Json("""{"translations":["eins","zwei"],"trace":{"shape":[1,null]},"api_key":"lecto-secret"}""");
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"lectoai/translate/de","messages":[
            {"id":"1","role":"user","parts":[{"type":"text","text":"old turn"}]},
            {"id":"2","role":"assistant","parts":[{"type":"text","text":"old response"}]},
            {"id":"3","role":"user","parts":[{"type":"text","text":"one"},{"type":"text","text":"two"}]}]}
            """, Lecto);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("eins\\nzwei", wire);
        Assert.Contains("\"shape\":[1,null]", wire);
        Assert.DoesNotContain("lecto-secret", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Infomaniak_chat_resolves_products_per_credential_and_keeps_stream_extensions()
    {
        await using var host = await Start(request =>
        {
            var product = ProductFor(request);
            if (request.Path == "/1/ai/models") return FixtureHost.Json(Catalog);
            if (request.Path == "/1/ai") return Product(product);
            Assert.Equal($"/2/ai/{product}/openai/v1/chat/completions", request.Path);
            Assert.Equal("vendor/chat", (string?)request.Body!["model"]);
            Assert.Null(request.Body["tools"]);
            Assert.Equal("low", (string?)request.Body["priority"]);
            return Chat(request);
        });
        const string input = """
            {"model":"infomaniak/vendor/chat","messages":[{"role":"user","content":"test"}],"tools":[],"infomaniak":{"priority":"low"}}
            """;
        var streamInput = JsonNode.Parse(input)!.AsObject();
        streamInput["stream"] = true;
        using var a = await host.PostAsync("/v1/chat/completions", input, Infomaniak);
        using var b = await host.PostAsync("/v1/chat/completions", streamInput.ToJsonString(), OtherTenant);
        Assert.True((bool?)(await Body(a))["trace"]!["future"]![0]);
        var wire = await GatewayTests.Success(b);
        Assert.Contains("[DONE]", wire);
        Assert.Contains("chat output", wire);
        Assert.True((bool?)Events(wire).First()["trace"]!["future"]![0]);
        Assert.Equal(2, host.Requests.Count(request => request.Path == "/1/ai"));
    }

    [Fact]
    public async Task Infomaniak_reranks_through_the_discovered_product()
    {
        await using var host = await Start(request =>
        {
            var product = ProductFor(request);
            if (request.Path == "/1/ai") return Product(product);
            Assert.Equal($"/2/ai/{product}/cohere/v2/rerank", request.Path);
            Assert.Equal("rerank-v3", (string?)request.Body!["model"]);
            Assert.Equal(1, (int?)request.Body["top_n"]);
            Assert.Equal("second", (string?)request.Body["documents"]![1]);
            Assert.Equal(20, (int?)request.Body["max_tokens_per_doc"]);
            Assert.Null(request.Body["authorization"]);
            var reply = FixtureHost.Json("""{"id":"rank-1","results":[{"index":1,"relevance_score":0.8}],"meta":{"billable_units":{"search_units":1}},"api_key":"tenant-a-key"}""");
            reply.Headers.Add("x-request-id", "rerank-trace");
            return reply;
        });
        using var response = await host.PostAsync("/api/rerank", """
            {"model":"infomaniak/rerank-v3","query":"test","documents":{"type":"text","values":["first","second"]},"topN":1,
            "providerOptions":{"infomaniak":{"max_tokens_per_doc":20,"top_n":99,"authorization":"wrong"}}}
            """, Infomaniak);
        var result = await Body(response);
        Assert.Equal(1, (int?)result["ranking"]![0]!["index"]);
        Assert.Equal(0.8, (double?)result["ranking"]![0]!["relevanceScore"]);
        Assert.Equal("rank-1", (string?)result["response"]!["id"]);
        Assert.Equal(1, (int?)result["providerMetadata"]!["infomaniak"]!["meta"]!["billable_units"]!["search_units"]);
        Assert.Contains("rerank-trace", result.ToJsonString());
        Assert.DoesNotContain("tenant-a-key", result.ToJsonString());
    }

    [Theory]
    [InlineData("/api/images", """{"model":"infomaniak/custom-art","prompt":"Subject","size":"128:256","providerOptions":{"infomaniak":{"future":{"tag":7}}}}""", false)]
    [InlineData("/v1/images/edits", """{"model":"infomaniak/photomaker-v2","prompt":"Subject","size":"128x256","images":[{"image_url":"data:image/png;base64,AQID"}],"infomaniak":{"future":{"tag":7}}}""", true)]
    [InlineData("/api/images", """{"model":"infomaniak/photomaker-v2","prompt":"Subject","size":"128:256","files":[{"type":"file","mediaType":"image/png","data":"AQID"}],"providerOptions":{"infomaniak":{"future":{"tag":7}}}}""", true)]
    public async Task Infomaniak_images_preserve_provider_metadata_without_duplicating_image_bytes(string path, string input, bool photoMaker)
    {
        await using var host = await Start(request =>
        {
            var product = ProductFor(request);
            if (request.Path == "/1/ai") return Product(product);
            Assert.Equal(photoMaker ? $"/1/ai/{product}/images/generations/photo_maker" : $"/1/ai/{product}/openai/images/generations", request.Path);
            Assert.Equal(photoMaker ? null : "custom-art", (string?)request.Body!["model"]);
            Assert.Equal("128x256", (string?)request.Body["size"]);
            Assert.Equal("Subject", (string?)request.Body["prompt"]);
            Assert.Equal("b64_json", (string?)request.Body["response_format"]);
            Assert.Equal(7, (int?)request.Body["future"]!["tag"]);
            if (photoMaker) Assert.Equal("AQID", (string?)request.Body["images"]![0]);
            return FixtureHost.Json("""{"data":[{"b64_json":"BAUG","extra":{"seed":91}}],"api_key":"tenant-a-key"}""");
        });
        using var response = await host.PostAsync(path, input, Infomaniak);
        var result = await Body(response);
        Assert.Equal(path == "/api/images" ? "data:image/png;base64,BAUG" : "BAUG",
            path == "/api/images" ? (string?)result["images"]![0] : (string?)result["data"]![0]!["b64_json"]);
        var raw = result["providerMetadata"]!["infomaniak"]!;
        Assert.Equal(91, (int?)raw["data"]![0]!["extra"]!["seed"]);
        Assert.DoesNotContain("BAUG", raw.ToJsonString());
        Assert.DoesNotContain("tenant-a-key", raw.ToJsonString());
    }

    [Fact]
    public async Task Infomaniak_emits_a_completed_image_on_the_existing_stream()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/1/ai" => Product(ProductFor(request)),
            "/1/ai/11/openai/images/generations" => FixtureHost.Json("""{"data":[{"b64_json":"BAUG"}],"trace":123}"""),
            _ => throw Unexpected(request)
        });
        using var response = await host.PostAsync("/v1/images/generations", """
            {"model":"infomaniak/custom-art","prompt":"Subject","stream":true}
            """, Infomaniak);
        var wire = await GatewayTests.Success(response);
        var completed = Assert.Single(Events(wire));
        Assert.Equal("image_generation.completed", (string?)completed["type"]);
        Assert.Equal("BAUG", (string?)completed["b64_json"]);
        Assert.Equal(123, (int?)completed["providerMetadata"]!["infomaniak"]!["trace"]);
    }

    [Fact]
    public async Task Infomaniak_polls_batch_transcription_and_keeps_native_diagnostics()
    {
        var polls = 0;
        await using var host = await Start(request =>
        {
            var product = ProductFor(request);
            if (request.Path == "/1/ai") return Product(product);
            if (request.Method == "POST")
            {
                Assert.Equal($"/1/ai/{product}/openai/audio/transcriptions", request.Path);
                Assert.Equal("whisper-1", (string?)request.Body!["model"]);
                Assert.Equal("AQID", (string?)request.Body["file"]);
                Assert.Equal("fr", (string?)request.Body["language"]);
                Assert.Equal("segment", (string?)request.Body["timestamp_granularities"]![0]);
                return FixtureHost.Json("""{"batch_id":"job-1","submit_info":{"queue":"fast"}}""");
            }
            Assert.Equal($"/1/ai/{product}/results/job-1", request.Path);
            return Interlocked.Increment(ref polls) == 1 ? FixtureHost.Json("""{"status":"pending"}""")
                : FixtureHost.Json("""
                    {"status":"success","data":"{\"text\":\"bonjour\",\"language\":\"fr\",\"duration\":1.5,\"segments\":[{\"start\":0,\"end\":1.5,\"text\":\"bonjour\"}]}","trace":{"worker":3}}
                    """);
        });
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"infomaniak/whisper-1","audio":"AQID","mediaType":"audio/wav",
            "providerOptions":{"infomaniak":{"language":"fr","timestamp_granularities":["segment"],"file":"wrong"}}}
            """, Infomaniak);
        var result = await Body(response);
        Assert.Equal("bonjour", (string?)result["text"]);
        Assert.Equal("fr", (string?)result["language"]);
        Assert.Equal(1.5, (double?)result["segments"]![0]!["endSecond"]);
        Assert.Equal(3, (int?)result["response"]!["body"]!["trace"]!["worker"]);
        Assert.Equal("fast", (string?)result["providerMetadata"]!["infomaniak"]!["submission"]!["submit_info"]!["queue"]);
        Assert.Equal(2, polls);
    }

    [Fact]
    public async Task Infomaniak_no_active_product_does_not_send_a_generation_request()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/1/ai", request.Path);
            return FixtureHost.Json("""{"result":"success","data":[{"status":"disabled","product_id":11}]}""");
        });
        using var response = await host.PostAsync("/v1/images/generations", """
            {"model":"infomaniak/custom-art","prompt":"test"}
            """, Infomaniak);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Single(host.Requests);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddKilo().AddLectoAI().AddInfomaniak(),
            additionalHttpClients: ["kilo", "lectoai", "infomaniak"]);

    private static HttpResponseMessage KiloCatalog(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal("api.kilo.ai", request.Host);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        return FixtureHost.Json("""
            {"data":[{"id":"vendor/chat","name":"Kilo chat","context_length":4096,"pricing":{"prompt":"0.00000125","completion":"0"}}]}
            """);
    }

    private static HttpResponseMessage Languages(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal("lecto-secret", request.Headers["X-API-Key"]);
        return FixtureHost.Json("""
            {"languages":[{"language_code":"de","display_name":"German","support_target":true},{"language_code":"en","support_target":false}]}
            """);
    }

    private static HttpResponseMessage InfomaniakCatalog(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal(11, ProductFor(request));
        return FixtureHost.Json(Catalog);
    }

    private static int ProductFor(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal("api.infomaniak.com", request.Host);
        return request.Headers["Authorization"] switch
        {
            "Bearer tenant-a-key" => 11,
            "Bearer tenant-b-key" => 42,
            _ => throw Unexpected(request)
        };
    }

    private static HttpResponseMessage Product(int id)
        => FixtureHost.Json($$"""{"result":"success","data":[{"status":"disabled","product_id":99},{"status":"ok","product_id":{{id}}}]}""");

    private static HttpResponseMessage Chat(FixtureHost.UpstreamRequest request, string usage = ChatUsage) => request.Stream
        ? FixtureHost.Sse("""
            {"id":"chat-1","object":"chat.completion.chunk","created":1,"model":"vendor/chat","choices":[{"index":0,"delta":{"role":"assistant","content":"chat output"},"finish_reason":"stop"}],"trace":{"future":[true,null]}}
            """, $$$"""
            {"id":"chat-1","object":"chat.completion.chunk","created":1,"model":"vendor/chat","choices":[],"usage":{{{usage}}},"trace":{"future":[true,null]}}
            """, "[DONE]")
        : FixtureHost.Json($$$"""
            {"id":"chat-1","object":"chat.completion","created":1,"model":"vendor/chat","choices":[{"index":0,"message":{"role":"assistant","content":"chat output"},"finish_reason":"stop"}],"usage":{{{usage}}},"trace":{"future":[true,null]}}
            """);

    private static IEnumerable<JsonNode> Events(string wire) => wire.Split('\n').Where(line => line.StartsWith("data: {") || line.StartsWith("data:{"))
        .Select(line => JsonNode.Parse(line[5..])!);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static Exception Unexpected(FixtureHost.UpstreamRequest request) => new InvalidOperationException($"Unexpected {request.Host}{request.Path}");
}
