using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using static Streaik.Gateway.Tests.GatewayTests;

namespace Streaik.Gateway.Tests;

public sealed class PerplexityTests
{
    private static readonly (string, string) Key = ("x-perplexity-key", "fixture-perplexity-key");
    private const string Prefix = "/orchestrator/v1/";
    private const string Model = "perplexity/orchestrator/openai/gpt-fixture";
    private const string ModelList = """
        {"object":"list","data":[{"id":"openai/gpt-fixture","owned_by":"openai","pricing":{"input":5,"output":10,"cache_read":1,"cache_write":6,"unit":"usd_per_1m_tokens"}}]}
        """;

    [Fact]
    public async Task Discovery_cache_is_partitioned_by_feed_and_credential_without_retaining_the_key()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json(ModelList),
            services => services.AddSingleton<IMemoryCache>(cache).AddPerplexity(), additionalHttpClients: ["perplexity"]);
        foreach (var credential in new[] { Key.Item2, Key.Item2, "second-fixture-key" })
        {
            using var response = await host.GetAsync("/v1/models", (Key.Item1, credential));
            Assert.Contains(Model, await Success(response));
        }
        Assert.Equal(4, host.Requests.Count);
        Assert.DoesNotContain(cache.Keys, entry => entry.ToString()!.Contains("fixture-key", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Discovery_uses_each_account_feed_and_lists_operations_and_media()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json(ModelList),
            Prefix + "models" => FixtureHost.Json("""
                {"data":[{"id":"openai/gpt-fixture","pricing":{"input":2,"output":6,"unit":"usd_per_1m_tokens"}},{"id":"bytedance/seedance-2-6"},{"id":"bytedance/seedream-5"},{"id":"openai/gpt-image-2"}]}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("perplexity/", await Success(anonymous));
        Assert.Empty(host.Requests);
        using var authenticated = await host.GetAsync("/v1/models", Key);
        var catalog = (await Body(authenticated))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("video", (string?)catalog["perplexity/orchestrator/bytedance/seedance-2-6"]!["type"]);
        Assert.Equal("image", (string?)catalog["perplexity/orchestrator/bytedance/seedream-5"]!["type"]);
        Assert.Equal(.000002m, (decimal?)catalog[Model]!["pricing"]!["input"]);
        var agent = catalog["perplexity/agent/openai/gpt-fixture"]!;
        Assert.Equal(.000005m, (decimal?)agent["pricing"]!["input"]);
        Assert.Equal("gpt-fixture", (string?)agent["name"]);
        Assert.Equal((string?)catalog[Model]!["name"], (string?)agent["name"]);
        Assert.Equal("agent", (string?)Assert.Single(agent["tags"]!.AsArray()));
        Assert.Contains("perplexity/context", catalog.Keys);
        Assert.Contains("perplexity/search", catalog.Keys);
        Assert.Contains("perplexity/orchestrator/perplexity/auto", catalog.Keys);
        Assert.DoesNotContain("perplexity/orchestrator/openai/gpt-image-2", catalog.Keys);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Auto_streams_text_then_uses_the_served_models_usage_and_tier()
    {
        await using var host = await Start(request =>
        {
            if (request.Path == Prefix + "models") return FixtureHost.Json(ModelList);
            Assert.Equal(Prefix + "chat/completions", request.Path);
            Assert.Equal("perplexity/auto", (string?)request.Body!["model"]);
            Assert.True((bool?)request.Body["stream_options"]!["include_usage"]);
            Assert.NotNull(request.Body["routing"]);
            return FixtureHost.Sse(
                """{"id":"c","model":"openai/gpt-fixture","service_tier":"priority","choices":[{"index":0,"delta":{"content":"partial"},"finish_reason":null}]}""",
                """{"id":"c","model":"openai/gpt-fixture","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""",
                """{"id":"c","model":"openai/gpt-fixture","choices":[],"usage":{"prompt_tokens":12,"completion_tokens":4,"total_tokens":16,"prompt_tokens_details":{"cached_tokens":2}}}""",
                "[DONE]");
        });
        using var response = await host.PostAsync("/v1/chat/completions", """
            {"model":"perplexity/orchestrator/perplexity/auto","messages":[{"role":"user","content":"hello"}],"stream":true,"stream_options":{"include_usage":true},
             "perplexity":{"routing":{"default_model":"openai/gpt-fixture","routes":[{"name":"short","description":"short prompts","model":"openai/gpt-fixture"}]}}}
            """, Key);
        var wire = await Success(response);
        Assert.Contains("partial", wire);
        Assert.Contains(Model, wire);
        Assert.Contains("0.000184", wire);
        Assert.Contains("[DONE]", wire);
    }

    [Theory]
    [InlineData("/v1/responses", Prefix + "responses", Model)]
    [InlineData("/v1/responses", "/v1/agent", "perplexity/agent/openai/gpt-fixture")]
    [InlineData("/api/chat", "/v1/agent", "perplexity/agent/openai/gpt-fixture")]
    public async Task Responses_and_Agent_use_distinct_native_streams(string route, string upstream, string model)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(upstream, request.Path);
            Assert.Equal("openai/gpt-fixture", (string?)request.Body!["model"]);
            return FixtureHost.Sse(
                """{"type":"response.created","sequence_number":0,"response":{"id":"resp_a","model":"openai/gpt-fixture","status":"in_progress","output":[]}}""",
                """{"type":"response.output_text.delta","sequence_number":1,"item_id":"msg_a","output_index":0,"content_index":0,"delta":"native text"}""",
                """{"type":"response.completed","sequence_number":2,"response":{"id":"resp_a","model":"openai/gpt-fixture","status":"completed","output":[],"usage":{"input_tokens":1,"output_tokens":2,"total_tokens":3,"cost":{"currency":"USD","total_cost":0}}}}""");
        });
        using var response = await host.PostAsync(route, Request(route, model, true).ToJsonString(), Key);
        var wire = await Success(response);
        Assert.Contains("native text", wire);
        Assert.Contains("\"cost\":0", wire);
    }

    [Fact]
    public async Task Agent_previous_response_id_is_forwarded_without_enabling_background_or_storage()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/agent", request.Path);
            Assert.Equal("resp_before", (string?)request.Body!["previous_response_id"]);
            Assert.False((bool?)request.Body["store"]);
            Assert.Null(request.Body["multi_agent"]);
            return FixtureHost.Json("""{"id":"resp_next","object":"response","model":"openai/gpt-fixture","status":"completed","output":[]}""");
        });
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"perplexity/agent/openai/gpt-fixture","previous_response_id":"resp_before","input":"Continue"}
            """, Key);
        Assert.Contains("resp_next", await Success(response));
    }

    [Fact]
    public async Task Agent_downloads_shared_files_from_the_documented_same_origin_path()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/agent" => FixtureHost.Sse("""
                {"type":"response.completed","sequence_number":5,"response":{"id":"resp_file","model":"openai/gpt-fixture","status":"completed","output":[{"type":"share_file","file_id":"file_a","filename":"report.bin","size_bytes":3,"url":"https://untrusted.example/test"}]}}
                """),
            "/v1/agent/resp_file/files/file_a/content" => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) },
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/v1/responses", Request("/v1/responses", "perplexity/agent/openai/gpt-fixture", true).ToJsonString(), Key);
        var wire = await Success(response);
        Assert.Contains("download_file", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("report.bin", wire);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Messages_stream_retains_native_deltas_and_stop()
    {
        await using var host = await Start(request =>
        {
            if (request.Path == Prefix + "models") return FixtureHost.Json(ModelList);
            Assert.Equal(Prefix + "messages", request.Path);
            Assert.Equal("openai/gpt-fixture", (string?)request.Body!["model"]);
            return FixtureHost.Sse(
                """{"type":"message_start","message":{"id":"msg_1","type":"message","model":"openai/gpt-fixture","role":"assistant","content":[],"usage":{"input_tokens":1,"output_tokens":0}}}""",
                """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
                """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"native Messages"}}""",
                """{"type":"content_block_stop","index":0}""",
                """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":2}}""",
                """{"type":"message_stop"}""");
        });
        using var response = await host.PostAsync("/v1/messages", Request("/v1/messages", Model, true).ToJsonString(), Key);
        var wire = await Success(response);
        Assert.Contains("native Messages", wire);
        Assert.Contains("message_stop", wire);
        Assert.DoesNotContain("[DONE]", wire);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Chat_in_band_error_or_truncation_does_not_finish_successfully(bool upstreamError)
    {
        const string first = """{"id":"c","model":"openai/gpt-fixture","choices":[{"index":0,"delta":{"content":"partial"},"finish_reason":null}]}""";
        await using var host = await Start(_ => upstreamError
            ? FixtureHost.Sse(first, """{"error":{"message":"fixture failure"}}""", "[DONE]") : FixtureHost.Sse(first));
        using var response = await host.PostAsync("/v1/chat/completions", Request("/v1/chat/completions", Model, true).ToJsonString(), Key);
        var wire = await Success(response);
        Assert.Contains("partial", wire);
        Assert.Contains("error", wire, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Text_to_image_uses_the_Gateway_image_contract_and_edits_do_not_reach_upstream()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(Prefix + "images/generations", request.Path);
            Assert.Equal("bytedance/seedream-5", (string?)request.Body!["model"]);
            Assert.Null(request.Body["stream"]);
            return FixtureHost.Json("""{"created":1,"size":"2k","output_format":"jpeg","data":[{"b64_json":"AQID"}]}""");
        });
        using var response = await host.PostAsync("/v1/images/generations", """
            {"model":"perplexity/orchestrator/bytedance/seedream-5","prompt":"A paper boat","stream":true}
            """, Key);
        var wire = await Success(response);
        Assert.Contains("image_generation.completed", wire);
        Assert.Contains("AQID", wire);
        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"perplexity/orchestrator/bytedance/seedream-5","prompt":"Edit the boat","images":[{"image_url":"data:image/jpeg;base64,AQID"}]}
            """, Key);
        Assert.Equal((HttpStatusCode)422, edit.StatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Search_and_Context_forward_native_options_and_preserve_structured_results()
    {
        await using var host = await Start(request =>
        {
            if (request.Path == "/search")
            {
                Assert.Equal(2, request.Body!["query"]!.AsArray().Count);
                Assert.Equal("fast", (string?)request.Body["search_type"]);
                Assert.Null(request.Body["stream"]);
                return FixtureHost.Json("""{"id":"search-1","results":[{"url":"https://example.com/","title":"Example","snippet":"first result"}]}""");
            }
            Assert.Equal("/v1/context", request.Path);
            Assert.Equal("https://example.com/a", (string?)request.Body!["urls"]![0]);
            Assert.Equal("noul", (string?)request.Body["criteria"]!["relevant"]!["type"]);
            return FixtureHost.Json("""
                {"request_id":"ctx-1","results":[{"url":"https://example.com/a","status":{"type":"ok"},"criteria":{"relevant":{"type":"noul","noul":0.9}}},{"url":"https://example.com/b","status":{"type":"blocked"}}],"usage":{"fetched_urls":1,"criteria":{"input_tokens":120},"cost":{"currency":"USD","total_cost":0.00101}}}
                """);
        });
        using var search = await host.PostAsync("/v1/responses", """
            {"model":"perplexity/search","input":"fallback","perplexity":{"query":["one","two"],"search_type":"fast"}}
            """, Key);
        var searchBody = await Body(search);
        Assert.Equal(.001m, (decimal?)searchBody["metadata"]!["gateway"]!["cost"]);
        using var context = await host.PostAsync("/v1/responses", """
            {"model":"perplexity/context","input":"https://example.com/a https://example.com/b","stream":true,"perplexity":{"criteria":{"relevant":{"type":"noul","instructions":"Is it relevant?"}}}}
            """, Key);
        var wire = await Success(context);
        Assert.Contains("blocked", wire);
        Assert.Contains("0.00101", wire);
        Assert.Contains("response.completed", wire);
    }

    [Fact]
    public async Task Embeddings_decode_signed_int8_and_keep_native_grouping()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/embeddings", request.Path);
            Assert.Equal("base64_int8", (string?)request.Body!["encoding_format"]);
            return request.Body["input"]![0] is JsonArray
                ? FixtureHost.Json("""{"object":"list","data":[{"object":"list","index":0,"data":[{"index":0,"embedding":"/wJ/"}]}],"usage":{"prompt_tokens":3,"total_tokens":3}}""")
                : FixtureHost.Json("""{"object":"list","data":[{"index":0,"embedding":"/wJ/"}],"usage":{"prompt_tokens":3,"total_tokens":3,"cost":{"currency":"USD","total_cost":0.00001}}}""");
        });
        using var native = await host.PostAsync("/v1/embeddings", """
            {"model":"perplexity/pplx-embed-v2-context-0.6b","input":[["chunk"]],"input_type":"document","encoding_format":"base64_int8"}
            """, Key);
        Assert.Equal("/wJ/", (string?)(await Body(native))["data"]![0]!["data"]![0]!["embedding"]);
        using var sdk = await host.PostAsync("/api/embeddings", """
            {"model":"perplexity/pplx-embed-v2-context-0.6b","values":["query"],"providerOptions":{"perplexity":{"input_type":"query"}}}
            """, Key);
        var mapped = await Body(sdk);
        Assert.Equal(-1, (int?)mapped["embeddings"]![0]![0]);
        Assert.Equal(.00001m, (decimal?)mapped["providerMetadata"]!["gateway"]!["cost"]);
    }

    [Fact]
    public async Task Grounded_decisions_preserve_locate_spans_and_bill_reported_invocations()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/decisions", request.Path);
            Assert.Equal("noul", (string?)request.Body!["questions"]!["relevant"]!["type"]);
            Assert.Equal("locate", (string?)request.Body["questions"]!["spot"]!["type"]);
            return FixtureHost.Json("""
                {"model":"pplx-decider-latest","answers":{"relevant":{"type":"noul","noul":0.8},"spot":{"type":"locate","spans":[{"start":0,"end":6,"text":"Sample","score":0.9}]}},
                 "usage":{"input_tokens":100,"output_tokens":2,"tool_calls_details":{"search_web":{"invocation":1}}}}
                """);
        });
        using var response = await host.PostAsync("/api/decisions", """
            {"model":"perplexity/pplx-decider-latest","state":[{"type":"text","text":"Sample state"}],"questions":{"relevant":{"type":"boolean","instructions":"Is it relevant?"}},
             "providerOptions":{"perplexity":{"mode":"web_grounding","questions":{"spot":{"type":"locate","instructions":"Find Sample"}}}}}
            """, Key);
        var body = await Body(response);
        Assert.Equal(.8, (double?)body["answers"]!["relevant"]!["probability"]);
        Assert.Equal("Sample", (string?)body["providerMetadata"]!["perplexity"]!["answers"]!["spot"]!["spans"]![0]!["text"]);
        Assert.Equal(.001002m, (decimal?)body["providerMetadata"]!["gateway"]!["cost"]);
    }

    [Theory]
    [InlineData("/api/chat")]
    [InlineData("/v1/chat/completions")]
    [InlineData("/v1/responses")]
    public async Task Video_stream_is_assembled_inline_without_a_polling_request(string route)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(Prefix + "videos/generations", request.Path);
            Assert.Equal(6, (int?)request.Body!["duration"]);
            Assert.True((bool?)request.Body["stream"]);
            return new(HttpStatusCode.OK) { Content = new StringContent("""
                : keep-alive

                event: video.delta
                data: {"id":"vidgen-a","index":0,"b64_chunk":"AQ"}

                event: video.delta
                data: {"id":"vidgen-a","index":0,"b64_chunk":"ID"}

                event: video.completed
                data: {"id":"vidgen-a","object":"video.generation","media_type":"video/mp4"}

                data: [DONE]


                """, Encoding.UTF8, "text/event-stream") };
        });
        var body = Request(route, "perplexity/orchestrator/bytedance/seedance-2-6", true);
        var options = JsonNode.Parse("""{"perplexity":{"stream":true,"duration":6}}""");
        if (route == "/api/chat") body["providerMetadata"] = options;
        else body["providerOptions"] = options;
        using var response = await host.PostAsync(route, body.ToJsonString(), Key);
        var wire = await Success(response);
        Assert.Contains("generate_video", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("1.5168", wire);
        Assert.DoesNotContain("submitted", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Dedicated_async_video_rejects_Perplexity_before_submission()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Must not submit a video."));
        using var response = await host.PostAsync("/api/videos", """
            {"model":"perplexity/orchestrator/bytedance/seedance-2-6","prompt":"A paper boat"}
            """, Key);
        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await Success(response))!;

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.perplexity.ai", request.Host);
            Assert.Equal("Bearer " + Key.Item2, request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey(Key.Item1));
            return upstream(request);
        }, configure: services => services.AddPerplexity(), additionalHttpClients: ["perplexity"]);
}
