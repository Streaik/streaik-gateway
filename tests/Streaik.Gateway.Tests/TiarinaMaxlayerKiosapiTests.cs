using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class TiarinaMaxlayerKiosapiTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Raw = """{"flags":[null,false,{"v":3}]}""";
    private const string Pending = """{"id":"run-1","agent_id":"agent-1","thread_id":"thread-1","status":"requires_action","pending_tool_calls":[{"id":"client-1","name":"lookup","arguments":"{\"q\":1}","diagnostic":[null,7]},{"id":"client-2","name":"confirm","arguments":"{}"}]}""";
    private const string Completed = """{"id":"run-1","agent_id":"agent-1","thread_id":"thread-1","status":"succeeded","output":"task finished","diagnostic":[null,false]}""";
    private const string Thread = """{"id":"thread-1","agent_id":"agent-1","diagnostic":[null,1]}""";

    [Fact]
    public async Task Catalogs_keep_native_ids_and_distinguish_models_from_hosted_agents()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.tiarina.id" => FixtureHost.Json("""{"data":[{"id":"vendor/model","name":"Tiarina Chat","owned_by":"vendor","context_window":32768}]}"""),
            "inference.maxlayer.cloud" => FixtureHost.Json(MaxlayerModels),
            "api.kiosapi.id" => FixtureHost.Json("""{"agents":[{"id":"agent-1","name":"Planner","system_prompt":"Plan a trip"}]}"""),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var response = await host.GetAsync("/v1/models", Key("tiarina"), Key("maxlayer"), Key("kiosapi"));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal("language", (string?)models["tiarina/vendor/model"]!["type"]);
        Assert.Equal(32768, (int?)models["tiarina/vendor/model"]!["context_window"]);
        Assert.Equal("embedding", (string?)models["maxlayer/vendor/embed"]!["type"]);
        Assert.Equal("image", (string?)models["maxlayer/vendor/canvas"]!["type"]);
        Assert.Equal("agent", (string?)Assert.Single(models["kiosapi/agent-1"]!["tags"]!.AsArray()));
        Assert.Contains(host.Requests, r => r is { Host: "api.kiosapi.id", Path: "/v1/agents" } && r.Headers["Authorization"] == "Bearer key-kiosapi");
        Assert.Contains(host.Requests, r => r is { Host: "api.tiarina.id", Path: "/v1/models" } && r.Headers["Authorization"] == "Bearer key-tiarina");
        Assert.Contains(host.Requests, r => r is { Host: "inference.maxlayer.cloud", Path: "/v1/models" } && !r.Headers.ContainsKey("Authorization"));
    }

    [Theory]
    [InlineData("tiarina", Chat, false)]
    [InlineData("tiarina", Responses, true)]
    [InlineData("tiarina", Messages, false)]
    [InlineData("tiarina", Vercel, true)]
    [InlineData("maxlayer", Chat, true)]
    [InlineData("maxlayer", Responses, false)]
    [InlineData("maxlayer", Messages, true)]
    [InlineData("maxlayer", Vercel, true)]
    public async Task Compatible_chat_preserves_options_and_provider_response_extensions(string provider, string route, bool stream)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json(MaxlayerModels),
            Chat when request.Stream => FixtureHost.Sse("""{"id":"chat-1","object":"chat.completion.chunk","created":1,"model":"vendor/model","choices":[{"index":0,"delta":{"content":"hello upstream"},"finish_reason":null}],"future_response":{"nested":[false,null]}}""",
                """{"id":"chat-1","object":"chat.completion.chunk","created":1,"model":"vendor/model","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""", "[DONE]"),
            Chat => FixtureHost.Json("""{"id":"chat-1","created":1,"model":"vendor/model","choices":[{"index":0,"message":{"role":"assistant","content":"hello upstream"},"finish_reason":"stop"}],"future_response":{"nested":[false,null]}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        var request = GatewayTests.Request(route, provider + "/vendor/model", stream);
        var options = new JsonObject { ["future_option"] = JsonNode.Parse(Raw), ["MODEL"] = "forged", ["authorization"] = "forged" };
        if (route == Vercel) request["providerMetadata"] = new JsonObject { [provider] = options };
        else request[provider] = options;
        using var response = await host.PostAsync(route, request.ToJsonString(), Key(provider));
        var result = await GatewayTests.Success(response);
        Assert.Contains("hello upstream", result);
        Assert.Contains("future_response", result);
        var sent = Assert.Single(host.Requests, item => item.Method == "POST");
        Assert.Equal(Chat, sent.Path);
        Assert.Equal("Bearer key-" + provider, sent.Headers["Authorization"]);
        Assert.Equal("vendor/model", (string?)sent.Body!["model"]);
        Assert.Equal(stream, (bool?)sent.Body["stream"]);
        Assert.DoesNotContain("forged", sent.RawBody);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), sent.Body["future_option"]));
    }

    [Fact]
    public async Task Maxlayer_embeddings_keep_extensions_and_routing_isolation()
    {
        await using var host = await Start(request => request.Path == "/v1/embeddings" ? FixtureHost.Json("""
            {"object":"list","model":"vendor/embed","data":[{"object":"embedding","index":0,"embedding":[0.25]}],"usage":{"prompt_tokens":1,"total_tokens":1},"diagnostics":{"flags":[null,false]}}
            """) : throw new InvalidOperationException(request.Path));
        using var response = await host.PostAsync("/api/embeddings", """
            {"model":"maxlayer/vendor/embed","values":["text"],"providerOptions":{"maxlayer":{"input":["forged"],"future":[null,false]}}}
            """, Key("maxlayer"));
        var result = await Body(response);
        Assert.Equal(0.25, (double?)result["embeddings"]![0]![0]);
        Assert.Contains("diagnostics", result.ToJsonString());
        var sent = Assert.Single(host.Requests);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[null,false]"), sent.Body!["future"]));
        Assert.DoesNotContain("forged", sent.RawBody);
    }

    [Theory]
    [InlineData("/api/images", false, "data:image/webp;base64,AQID")]
    [InlineData("/v1/images/generations", false, "AQID")]
    [InlineData("/v1/images/generations", true, "image_generation.completed")]
    [InlineData(Vercel, true, "data:image/webp;base64,AQID")]
    public async Task Maxlayer_images_use_native_post_with_inline_output_and_diagnostics(string route, bool stream, string marker)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json(MaxlayerModels),
            "/v1/images" => FixtureHost.Json("""{"created":1,"format":"webp","data":[{"b64_json":"AQID","detail":[null,false]}],"usage":{"input_tokens":2,"output_tokens":3,"total_tokens":5},"diagnostics":{"flags":[null,false]}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        var options = new JsonObject { ["future"] = JsonNode.Parse(Raw), ["prompt"] = "forged" };
        var request = route == Vercel ? GatewayTests.Request(route, "maxlayer/vendor/canvas", stream)
            : new JsonObject { ["model"] = "maxlayer/vendor/canvas", ["prompt"] = "hello" };
        if (route == Vercel || route == "/api/images")
            request[route == Vercel ? "providerMetadata" : "providerOptions"] = new JsonObject { ["maxlayer"] = options };
        else { request["maxlayer"] = options; request["stream"] = stream; }
        using var response = await host.PostAsync(route, request.ToJsonString(), Key("maxlayer"));
        var body = await GatewayTests.Success(response);
        Assert.Contains(marker, body);
        Assert.Contains("diagnostics", body);
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal("/v1/images", sent.Path);
        Assert.Equal("vendor/canvas", (string?)sent.Body!["model"]);
        Assert.Equal("hello", (string?)sent.Body["prompt"]);
        Assert.Equal("b64_json", (string?)sent.Body["response_format"]);
        Assert.Null(sent.Body["stream"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), sent.Body["future"]));
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Chat, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task Kiosapi_forwards_native_thread_and_run_options_and_exposes_pending_tools(string route, bool stream)
    {
        await using var host = await Start(KiosapiReply);
        var request = GatewayTests.Request(route, "kiosapi/agent-1", stream);
        var options = JsonNode.Parse("""{"thread":{"labels":[null,1]},"run":{"nested":[false,null]},"idempotency_key":"once-1","authorization":"wrong","stream":false}""");
        if (route == Vercel) request["providerMetadata"] = new JsonObject { ["kiosapi"] = options };
        else request["kiosapi"] = options;
        using var response = await host.PostAsync(route, request.ToJsonString(), Key("kiosapi"));
        var result = await GatewayTests.Success(response);
        Assert.Contains("client-1", result);
        Assert.Contains("lookup", result);
        Assert.Contains("diagnostic", result);
        Assert.Collection(host.Requests, create =>
        {
            Assert.Equal("/v1/agents/agent-1/threads", create.Path);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[null,1]"), create.Body!["labels"]));
        }, run =>
        {
            Assert.Equal("/v1/threads/thread-1/runs", run.Path);
            Assert.Equal("Bearer key-kiosapi", run.Headers["Authorization"]);
            Assert.Equal("once-1", run.Headers["Idempotency-Key"]);
            Assert.Equal("hello", (string?)run.Body!["input"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[false,null]"), run.Body["nested"]));
            Assert.Null(run.Body["stream"]);
        });
    }

    [Fact]
    public async Task Kiosapi_replays_vercel_receipts_and_submits_all_pending_results()
    {
        await using var host = await Start(KiosapiReply);
        var chat = GatewayTests.Request(Vercel, "kiosapi/agent-1", true);
        using var first = await host.PostAsync(Vercel, chat.ToJsonString(), Key("kiosapi"));
        var parts = GatewayTests.StreamParts(await GatewayTests.Success(first)).ToArray();
        var receiptCall = Assert.Single(parts, p => (string?)p["type"] == "tool-input-available" && (string?)p["toolName"] == "kiosapi_thread");
        var receiptOutput = Assert.Single(parts, p => (string?)p["type"] == "tool-output-available" && (string?)p["toolCallId"] == (string?)receiptCall["toolCallId"]);
        Assert.True((bool?)receiptCall["providerExecuted"]);
        var saved = new JsonArray(Save(receiptCall, receiptOutput["output"]!, receiptOutput["providerMetadata"]));
        foreach (var call in parts.Where(p => (string?)p["type"] == "tool-input-available" && (bool?)p["providerExecuted"] != true))
        {
            var id = (string?)call["toolCallId"];
            var approval = Assert.Single(parts, p => (string?)p["type"] == "tool-approval-request" && (string?)p["toolCallId"] == id);
            var result = Save(call, JsonValue.Create("result-" + id)!, null);
            result["approval"] = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = true,
                ["signature"] = approval["signature"]?.DeepClone() };
            saved.Add(result);
        }
        chat["messages"]!.AsArray().Add(new JsonObject { ["id"] = "turn", ["role"] = "assistant", ["parts"] = saved });

        using var partial = await host.PostAsync(Responses, """
            {"model":"kiosapi/agent-1","input":[{"type":"function_call_output","call_id":"client-1","output":"only one"}],"kiosapi":{"thread_id":"thread-1","run_id":"run-1"}}
            """, Key("kiosapi"));
        Assert.Equal(HttpStatusCode.BadRequest, partial.StatusCode);
        Assert.DoesNotContain(host.Requests, r => r.Path.EndsWith("/tool_outputs", StringComparison.Ordinal));

        using var continued = await host.PostAsync(Vercel, chat.ToJsonString(), Key("kiosapi"));
        Assert.Contains("task finished", await GatewayTests.Success(continued));
        Assert.Single(host.Requests, r => r.Path.EndsWith("/threads", StringComparison.Ordinal));
        var submitted = Assert.Single(host.Requests, r => r.Path == "/v1/runs/run-1/tool_outputs");
        Assert.Equal("result-client-1", (string?)submitted.Body!["outputs"]![0]!["output"]);
        Assert.Equal("result-client-2", (string?)submitted.Body["outputs"]![1]!["output"]);
    }

    [Fact]
    public async Task Kiosapi_polls_and_does_not_submit_outputs_to_a_run_on_another_thread()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/threads/thread-1/runs" => FixtureHost.Json(Completed.Replace("succeeded", "queued")),
            "/v1/runs/run-1" => FixtureHost.Json(Completed),
            _ => KiosapiReply(request)
        });
        using var first = await host.PostAsync(Responses, """
            {"model":"kiosapi/agent-1","input":"test","kiosapi":{"thread_id":"thread-1"}}
            """, Key("kiosapi"));
        Assert.Equal("completed", (string?)(await Body(first))["status"]);
        Assert.Contains(host.Requests, r => r is { Path: "/v1/runs/run-1", Method: "GET" });
        using var wrong = await host.PostAsync(Responses, """
            {"model":"kiosapi/agent-1","input":[{"type":"function_call_output","call_id":"client-1","output":"value"}],"kiosapi":{"thread_id":"wrong-thread","run_id":"run-1"}}
            """, Key("kiosapi"));
        Assert.False(wrong.IsSuccessStatusCode);
        Assert.DoesNotContain(host.Requests, r => r.Path.EndsWith("/tool_outputs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Kiosapi_uses_the_gateway_error_mapping_for_upstream_rejections()
    {
        await using var host = await Start(request => request.Path == "/v1/agents/agent-1/threads"
            ? new(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":{"message":"Rate limited for key-kiosapi"}}""", System.Text.Encoding.UTF8, "application/json"),
                Headers = { RetryAfter = new(TimeSpan.FromSeconds(10)) }
            }
            : throw new InvalidOperationException(request.Path));
        using var response = await host.PostAsync(Responses, """{"model":"kiosapi/agent-1","input":"test"}""", Key("kiosapi"));
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(10), response.Headers.RetryAfter?.Delta);
        Assert.DoesNotContain("key-kiosapi", await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    private const string MaxlayerModels = """{"data":[{"id":"vendor/model"},{"id":"vendor/embed"},{"id":"vendor/canvas","type":"image"}]}""";

    private static JsonObject Save(JsonNode call, JsonNode output, JsonNode? resultMetadata) => new()
    {
        ["type"] = "dynamic-tool", ["state"] = "output-available",
        ["toolCallId"] = call["toolCallId"]!.DeepClone(), ["toolName"] = call["toolName"]!.DeepClone(),
        ["providerExecuted"] = (bool?)call["providerExecuted"] == true, ["input"] = call["input"]!.DeepClone(), ["output"] = output.DeepClone(),
        ["callProviderMetadata"] = call["providerMetadata"]?.DeepClone(), ["resultProviderMetadata"] = resultMetadata?.DeepClone()
    };

    private static HttpResponseMessage KiosapiReply(FixtureHost.UpstreamRequest request) => request.Path switch
    {
        "/v1/agents/agent-1/threads" => FixtureHost.Json(Thread),
        "/v1/threads/thread-1/runs" or "/v1/runs/run-1" => FixtureHost.Json(Pending),
        "/v1/runs/run-1/tool_outputs" => FixtureHost.Json(Completed),
        _ => throw new InvalidOperationException(request.Path)
    };

    private static (string, string) Key(string id) => ($"x-{id}-key", $"key-{id}");

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond)
        => FixtureHost.StartAsync(respond, configure: services => services.AddTiarina().AddMaxlayer().AddKiosapi(),
            additionalHttpClients: ["tiarina", "maxlayer", "maxlayer-assets", "kiosapi"]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
