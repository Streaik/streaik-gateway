using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.Providers;
using Streaik.Providers.CARouter;
using Streaik.Providers.CanRouter;

namespace Streaik.Gateway.Tests;

public sealed class RouterInferenceTests
{
    private static readonly (string, string) Ca = ("x-carouter-key", "ca-fixture"), Can = ("x-canrouter-key", "can-fixture"),
        Mix = ("x-mixlayer-key", "mix-fixture");

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, services => services.AddCARouter().AddCanRouter().AddMixlayer().AddStreaikReferences(),
            additionalHttpClients: ["carouter", "canrouter", "canrouter-media", "mixlayer"]);

    [Fact]
    public async Task Discovery_uses_the_authenticated_catalog_and_does_not_publish_CAD_as_USD()
    {
        await using var host = await Start(r => r.Host switch
        {
            "carouter.ai" => FixtureHost.Json("""
                {"data":[{"id":"vendor/kev-4b"},{"id":"pplx-decider-flash-v1.3"},{"id":"bge-m3"},{"id":"bge-multilingual-gemma2"},
                  {"id":"bge-reranker-v2-m3"},{"id":"timestral-123m"},{"id":"qwen3guard-gen-0.6b"},{"id":"carouter-ner-multilingual"},
                  {"id":"new-model","type":"decisions"},{"id":"qwen","pricing":{"input_per_million":1,"output_per_million":2}}]}
                """),
            "api.canrouter.ai" => FixtureHost.Json("""{"data":[{"id":"vendor/whisper","type":"model"},{"id":"old","active":false}]}"""),
            "mixlayer.ai" => FixtureHost.Json("""{"data":[{"id":"lab/text"},{"id":"lab/embed-small"},{"id":"lab/decider"}]}"""),
            _ => throw new InvalidOperationException(r.Host)
        });
        using var response = await host.GetAsync("/v1/models", Ca, Can, Mix);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray().ToDictionary(m => (string)m!["id"]!);
        foreach (var id in new[] { "carouter/vendor/kev-4b", "carouter/pplx-decider-flash-v1.3", "carouter/new-model", "mixlayer/lab/decider" })
            Assert.Equal("decision", (string?)models[id]!["type"]);
        foreach (var id in new[] { "carouter/bge-m3", "carouter/bge-multilingual-gemma2", "mixlayer/lab/embed-small" })
            Assert.Equal("embedding", (string?)models[id]!["type"]);
        Assert.Equal("reranking", (string?)models["carouter/bge-reranker-v2-m3"]!["type"]);
        Assert.Null(models["carouter/qwen"]!["pricing"]);
        Assert.Equal("language", (string?)models["mixlayer/lab/text"]!["type"]);
        Assert.Equal("transcription", (string?)models["canrouter/vendor/whisper"]!["type"]);
        Assert.Equal("translate", (string?)Assert.Single(models["canrouter/vendor/whisper/translate"]!["tags"]!.AsArray()));
        Assert.DoesNotContain("canrouter/old", models.Keys);
        Assert.Equal(7, models.Keys.Count(k => k.StartsWith("carouter/")));
    }

    private sealed class Keys : IProviderCredentials
    {
        public string? GetApiKey(string providerId) => providerId == "carouter" ? Ca.Item2 : null;
    }

    private sealed class CountHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("https://carouter.ai/v1/messages/count_tokens", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer " + Ca.Item2, request.Headers.Authorization?.ToString());
            Assert.Equal("2023-06-01", Assert.Single(request.Headers.GetValues("anthropic-version")));
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            Assert.Equal("vendor/model", (string?)body["model"]);
            Assert.Null(body["stream"]);
            Assert.Null(body["max_tokens"]);
            Assert.Equal("hi", (string?)body["messages"]![0]!["content"]);
            return FixtureHost.Json("""{"input_tokens":12}""");
        }
    }

    [Fact]
    public async Task CARouter_count_is_a_provider_only_prompt_operation()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IProviderCredentials, Keys>().AddCARouter();
        services.AddHttpClient("carouter").ConfigurePrimaryHttpMessageHandler(() => new CountHandler());
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var request = JsonSerializer.Deserialize<MessagesRequest>("""
            {"model":"vendor/model","messages":[{"role":"user","content":"hi"}],"max_tokens":100,"stream":true}
            """, MessagesJson.Default)!;
        var result = await scope.ServiceProvider.GetRequiredService<ICARouterOperations>().CountTokensAsync(request, new Dictionary<string, string>(), default);
        Assert.Equal(12, result.GetProperty("input_tokens").GetInt32());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CARouter_messages_keep_billed_amounts_without_synthesizing_currency(bool stream)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/messages", r.Path);
            Assert.Equal("2023-06-01", r.Headers["anthropic-version"]);
            Assert.Equal("test-beta", r.Headers["anthropic-beta"]);
            if (stream)
            {
                var events = $"data: {FixtureHost.MessageStart}\n\n: X-CArouter-Cost: 0.000123\n\ndata: {FixtureHost.MessageDelta}\n\ndata: {FixtureHost.MessageStop}\n\n";
                return new(HttpStatusCode.OK) { Content = new StringContent(events, System.Text.Encoding.UTF8, "text/event-stream") };
            }
            var response = FixtureHost.Json("""
                {"type":"message","id":"msg_1","role":"assistant","model":"text","content":[{"type":"text","text":"hi"}],
                 "stop_reason":"end_turn","usage":{"input_tokens":9,"output_tokens":2,"cost":0.000123,"cost_details":{"upstream_inference_cost":0.00009}}}
                """);
            response.Headers.Add("X-CArouter-Cost", "0.99");
            return response;
        });
        using var response = await host.PostAsync("/v1/messages", GatewayTests.Request("/v1/messages", "carouter/text", stream).ToJsonString(),
            Ca, ("anthropic-beta", "test-beta"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("\"gateway\":{\"cost\":0.000123", wire);
        Assert.DoesNotContain("currency", wire);
        if (!stream) Assert.Contains("upstream_inference_cost", wire);
    }

    [Fact]
    public async Task CARouter_rejects_more_than_32_questions_before_submission()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("No upstream request expected."));
        var request = new { model = "carouter/kev-4b", input = "test",
            questions = Enumerable.Range(1, 33).Select(i => new { type = "predicate", instructions = $"Question {i}?" }) };
        using var response = await host.PostAsync("/v1/decisions", JsonSerializer.Serialize(request), Ca);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("carouter", "/v1/decisions")]
    [InlineData("mixlayer", "/v1/systemone")]
    public async Task Keyed_decisions_preserve_state_assets_and_usage(string provider, string path)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal(path, r.Path);
            Assert.Equal("noul", (string?)r.Body!["questions"]!["flag"]!["type"]);
            Assert.Equal("scan", (string?)r.Body["state"]!["nested"]![0]);
            if (provider == "mixlayer") Assert.Equal("AQID", (string?)r.Body["assets"]!["scan"]!["data_base64"]);
            var reply = FixtureHost.Json("""{"model":"kev-4b","answers":{"flag":{"type":"noul","noul":0.75}},"usage":{"input_tokens":9,"output_tokens":0,"native":true}}""");
            if (provider == "carouter") reply.Headers.Add("X-CArouter-Cost", "0.000110");
            return reply;
        });
        var request = JsonNode.Parse("""
            {"state":[{"type":"json","value":{"nested":["scan",null]}}],"questions":{"flag":{"type":"boolean","instructions":"Present?"}}}
            """)!;
        request["model"] = provider + "/kev-4b";
        if (provider == "mixlayer") request["providerOptions"] = JsonNode.Parse("""{"mixlayer":{"assets":{"scan":{"format":"png","data_base64":"AQID"}}}}""");
        using var response = await host.PostAsync("/api/decisions", request.ToJsonString(), provider == "carouter" ? Ca : Mix);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(0.75, (double?)result["answers"]!["flag"]!["probability"]);
        var metadata = result["providerMetadata"]!;
        Assert.True((bool?)metadata[provider]!["usage"]!["native"]);
        if (provider == "carouter") Assert.Equal(0.000110m, (decimal?)metadata["gateway"]!["cost"]);
        else Assert.Null(metadata["gateway"]);
    }

    [Theory]
    [InlineData("carouter")]
    [InlineData("mixlayer")]
    public async Task Ordered_decisions_preserve_order_and_use_the_correct_wire_contract(string provider)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/decisions", r.Path);
            if (provider == "mixlayer")
            {
                Assert.Equal("test", (string?)r.Body!["input"]);
                Assert.Equal("predicate", (string?)r.Body["questions"]![0]!["type"]);
                return FixtureHost.Json("""
                    {"model":"decider","answers":[{"name":"b","type":"predicate","probability":0.75},{"name":"a","type":"predicate","probability":0.25}],
                     "usage":{"input_tokens":9,"output_tokens":0,"total_tokens":9,"native":true}}
                    """);
            }
            Assert.Equal("test", (string?)r.Body!["state"]);
            Assert.Equal("noul", (string?)r.Body["questions"]!["b"]!["type"]);
            return FixtureHost.Json("""
                {"model":"decider","answers":{"a":{"type":"noul","noul":0.25},"b":{"type":"noul","noul":0.75}},
                 "usage":{"input_tokens":9,"output_tokens":0,"cost":0,"native":true}}
                """);
        });
        using var response = await host.PostAsync("/v1/decisions", $$"""
            {"model":"{{provider}}/decider","input":"test","questions":[{"type":"predicate","name":"b","instructions":"B?"},{"type":"predicate","name":"a","instructions":"A?"}]}
            """, provider == "carouter" ? Ca : Mix);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(0.75, (double?)result["answers"]![0]!["probability"]);
        Assert.Equal(0.25, (double?)result["answers"]![1]!["probability"]);
        if (provider == "carouter") Assert.Equal(0m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        else Assert.True((bool?)result["usage"]!["native"]);
    }

    [Theory]
    [InlineData("carouter", "0", "0.15", "0")]
    [InlineData("carouter", "-1", "0.15", "0.15")]
    [InlineData("carouter", "null", null, null)]
    [InlineData("mixlayer", "null", null, null)]
    public async Task Embeddings_use_only_billed_cost_and_keep_the_original_receipt(string provider, string cost, string? header, string? expected)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/embeddings", r.Path);
            Assert.Equal("lab/embed", (string?)r.Body!["model"]);
            Assert.Equal("query", (string?)r.Body["input_type"]);
            var reply = FixtureHost.Json($$$"""
                {"model":"lab/embed","data":[{"index":0,"embedding":[1.0]}],"usage":{"prompt_tokens":1,"total_tokens":1,"cost":{{{cost}}},"cost_details":{"upstream_inference_cost":0.04} } }
                """);
            if (header != null) reply.Headers.Add("X-CArouter-Cost", header);
            return reply;
        });
        using var response = await host.PostAsync("/api/embeddings", $$$"""
            {"model":"{{{provider}}}/lab/embed","values":["test"],"providerOptions":{"{{{provider}}}":{"input_type":"query"} } }
            """, provider == "carouter" ? Ca : Mix);
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(expected, body["providerMetadata"]?["gateway"]?["cost"]?.ToJsonString());
        Assert.Equal(0.04m, (decimal?)body["response"]!["body"]!["usage"]!["cost_details"]!["upstream_inference_cost"]);
    }

    [Fact]
    public async Task CanRouter_speech_uses_binary_audio_on_chat()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/audio/speech", r.Path);
            Assert.Equal("vendor/tts-1", (string?)r.Body!["model"]);
            Assert.Null(r.Body["stream_format"]);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/mpeg") } } };
        });
        using var response = await host.PostAsync("/api/chat", GatewayTests.Request("/api/chat", "canrouter/vendor/tts-1", true).ToJsonString(), Can);
        Assert.Contains("AQID", await GatewayTests.Success(response));
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("completed")]
    public async Task CanRouter_video_failure_or_missing_result_is_terminal(string status)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/videos/generations" => FixtureHost.Json("""{"id":"job","status":"queued"}"""),
            "/v1/videos/generations/job" => FixtureHost.Json(JsonSerializer.Serialize(new { status })),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var start = await host.PostAsync("/api/videos", """{"model":"canrouter/veo","prompt":"waves"}""", Can);
        var operation = (string)JsonNode.Parse(await GatewayTests.Success(start))!["operation"]!;
        using var poll = await host.GetAsync("/api/videos/" + operation, Can);
        Assert.Equal("error", (string?)JsonNode.Parse(await GatewayTests.Success(poll))!["status"]);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task CanRouter_translation_strips_the_alias_and_preserves_usage()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/audio/translations", r.Path);
            Assert.Contains("vendor/whisper", r.RawBody);
            Assert.DoesNotContain("/translate", r.RawBody);
            Assert.Contains("name=file", r.RawBody);
            Assert.Equal("Bearer " + Can.Item2, r.Headers["Authorization"]);
            return FixtureHost.Json("""{"text":"hello","usage":{"seconds":7}}""");
        });
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"canrouter/vendor/whisper/translate","audio":"AQID","mediaType":"audio/wav"}
            """, Can);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("hello", (string?)result["text"]);
        Assert.Equal(7, (int?)result["providerMetadata"]!["canrouter"]!["usage"]!["seconds"]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CanRouter_inlines_images_and_converts_inline_edits_to_multipart(bool edit, bool stream)
    {
        var path = edit ? "/v1/images/edits" : "/v1/images/generations";
        await using var host = await Start(r =>
        {
            if (r.Host == "assets.example.com")
            {
                Assert.False(r.Headers.ContainsKey("Authorization"));
                Assert.False(r.Headers.ContainsKey(Can.Item1));
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } } };
            }
            Assert.Equal(path, r.Path);
            if (edit)
            {
                Assert.Contains("image[]", r.RawBody);
                Assert.Contains("name=mask", r.RawBody);
                Assert.DoesNotContain("data:image", r.RawBody);
            }
            return FixtureHost.Json("""{"data":[{"url":"https://assets.example.com/result.png"}],"usage":{"input_tokens":2,"output_tokens":1,"total_tokens":3}}""");
        });
        var request = JsonNode.Parse("""{"model":"canrouter/flux","prompt":"draw"}""")!;
        request["stream"] = stream;
        if (edit)
        {
            request["images"] = JsonNode.Parse("""[{"image_url":"data:image/png;base64,BAUG"}]""");
            request["mask"] = JsonNode.Parse("""{"image_url":"data:image/png;base64,BwgJ"}""");
        }
        using var response = await host.PostAsync(path, request.ToJsonString(), Can);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        Assert.DoesNotContain("assets.example.com", wire);
        Assert.Contains("input_tokens", wire);
    }
}
