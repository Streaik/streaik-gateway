using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers.Haimaker;
using Streaik.Providers.Infermatic;
using Streaik.Providers.Vapi;

namespace Streaik.Gateway.Tests;

public sealed class HaimakerInfermaticVapiTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Hub = "/public/model_hub";
    private const string NativeResponses = "/chat/responses";
    private static readonly (string, string) Hai = ("X-Haimaker-Key", "hai-fixture");
    private static readonly (string, string) Infer = ("X-Infermatic-Key", "infer-fixture");
    private static readonly (string, string) Vapi = ("X-Vapi-Key", "vapi-fixture");
    private const string ModelHub = """
        [{"model_group":"vendor/text","mode":"chat"},{"model_group":"vendor/response","mode":"responses","providers":["Vendor"],"max_input_tokens":64000,"max_output_tokens":2048,"input_cost_per_token":"0.000002","output_cost_per_token":0.000003},{"mode":"responses"}]
        """;
    private const string ModelList = """{"data":[{"id":"vendor/text","owned_by":"vendor","created":42},{"id":null}]}""";
    private const string Result = """
        {"id":"resp_fixture","object":"response","created_at":1,"model":"vendor/text","status":"completed",
         "output":[{"id":"msg_1","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":"fixture reply","annotations":[]}]}],
         "usage":{"input_tokens":1,"output_tokens":2,"total_tokens":3},"metadata":{"vendor_stamp":{"flags":[null,false,0]}},"vendor_result":{"flags":[null,false,0]}}
        """;

    [Fact]
    public async Task Discovery_uses_the_public_hub_the_authenticated_directory_and_the_language_catalog()
    {
        await using var host = await Start(request => request.Path switch
        {
            Hub => FixtureHost.Json(ModelHub),
            "/v1/models" when request.Host == "api.totalgpt.ai" => FixtureHost.Json(ModelList),
            _ => throw new InvalidOperationException("Unexpected discovery request")
        });
        using var anonymous = await host.GetAsync("/v1/models");
        var noKey = await GatewayTests.Success(anonymous);
        Assert.DoesNotContain("vapi/", noKey);
        Assert.DoesNotContain("infermatic/", noKey);
        Assert.DoesNotContain(host.Requests, request => request.Host is "api.totalgpt.ai" or "api.vapi.ai");
        using var response = await host.GetAsync("/v1/models", Hai, Infer, Vapi);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray()
            .ToDictionary(item => (string)item!["id"]!, item => item!);
        var model = models["haimaker/vendor/response"];
        Assert.Equal(64000, (int)model["context_window"]!);
        Assert.Equal(2048, (int)model["max_tokens"]!);
        Assert.Equal("Vendor", (string?)model["owned_by"]);
        Assert.Equal(0.000002m, model["pricing"]!["input"]!.GetValue<decimal>());
        Assert.Equal(0.000003m, model["pricing"]!["output"]!.GetValue<decimal>());
        Assert.Equal(42, (int)models["infermatic/vendor/text"]["created"]!);
        Assert.Equal("language", (string?)models["vapi/Anthropic/claude-3-opus-20240229"]["type"]);
        Assert.DoesNotContain(models.Keys, id => id.StartsWith("vapi/DeepgramTranscriber/", StringComparison.Ordinal));
        Assert.All(host.Requests.Where(request => request.Path == Hub), request => Assert.DoesNotContain("Authorization", request.Headers));
        Assert.Equal("Bearer infer-fixture", Assert.Single(host.Requests, request => request.Host == "api.totalgpt.ai").Headers["Authorization"]);
    }

    [Theory]
    [InlineData(Chat, false)] [InlineData(Chat, true)]
    [InlineData(Responses, false)] [InlineData(Responses, true)]
    [InlineData(Messages, false)] [InlineData(Messages, true)]
    public async Task Haimaker_explicit_routes_use_the_native_dialect_and_preserve_extensions(string route, bool stream)
    {
        await using var host = await Start(request => Reply(request, route));
        using var response = await host.PostAsync(route, Turn(route, "haimaker", "vendor/text", stream), Hai,
            ("anthropic-version", "2025-01-30"), ("anthropic-beta", "fixture-beta"));
        Assert.Contains("vendor_result", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests);
        Assert.Equal("api.haimaker.ai", sent.Host);
        Assert.Equal(route, sent.Path);
        CheckForwarded(sent, "hai-fixture", stream);
        Assert.Equal("vendor/text", (string?)sent.Body!["model"]);
        if (route == Messages)
        {
            Assert.Equal("2025-01-30", sent.Headers["anthropic-version"]);
            Assert.Equal("fixture-beta", sent.Headers["anthropic-beta"]);
        }
    }

    [Theory]
    [InlineData("vendor/response", false, Responses)]
    [InlineData("vendor/text", false, Chat)]
    [InlineData("vendor/unknown", false, Chat)]
    [InlineData("vendor/response", true, Chat)]
    public async Task Haimaker_only_uses_model_hub_modes_on_Vercel_chat(string model, bool unavailable, string path)
    {
        await using var host = await Start(request => request.Path == Hub
            ? FixtureHost.Json(unavailable ? "{}" : ModelHub, unavailable ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
            : Reply(request, path));
        using var response = await host.PostAsync(Vercel, Turn(Vercel, "haimaker", model, true), Hai);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("fixture reply", wire);
        Assert.Contains("vendor_result", wire);
        if (path == Responses) Assert.Contains("vendor_stamp", wire);
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(path, sent.Path);
        Assert.Equal(model, (string?)sent.Body!["model"]);
        CheckForwarded(sent, "hai-fixture", true);
    }

    [Theory]
    [InlineData(Chat, false)] [InlineData(Chat, true)]
    [InlineData(Responses, false)] [InlineData(Responses, true)]
    [InlineData(Messages, false)] [InlineData(Messages, true)] [InlineData(Vercel, true)]
    public async Task Infermatic_uses_compatible_chat_for_all_chat_surfaces(string route, bool stream)
    {
        await using var host = await Start(request => Reply(request, Chat));
        using var response = await host.PostAsync(route, Turn(route, "infermatic", "Vendor/CaseSensitive", stream), Infer);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("fixture reply", wire);
        Assert.Contains("vendor_result", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("api.totalgpt.ai", sent.Host);
        Assert.Equal(Chat, sent.Path);
        Assert.Equal("Vendor/CaseSensitive", (string?)sent.Body!["model"]);
        CheckForwarded(sent, "infer-fixture", stream);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Infermatic_supports_both_embedding_contracts(bool sdk)
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"object":"list","model":"vendor/embed","data":[{"object":"embedding","embedding":[0.125,-0.5],"index":0}],"usage":{"prompt_tokens":2,"total_tokens":2},"vendor_result":{"flags":[null,false,0]}}
            """));
        using var response = await host.PostAsync(sdk ? "/api/embeddings" : "/v1/embeddings", sdk
            ? """{"model":"infermatic/vendor/embed","values":["hi"],"providerOptions":{"infermatic":{"future":{"flags":[null,false,0]},"model":"other","api_key":"wrong"}}}"""
            : """{"model":"infermatic/vendor/embed","input":"hi","infermatic":{"future":{"flags":[null,false,0]},"model":"other","api_key":"wrong"}}""", Infer);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("0.125", wire);
        var result = JsonNode.Parse(wire)!;
        if (sdk) Assert.Equal("[null,false,0]", result["response"]!["body"]!["vendor_result"]!["flags"]!.ToJsonString());
        else Assert.Equal("infermatic/vendor/embed", (string?)result["model"]); // The OpenAI embedding response has no extension slot.
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/embeddings", sent.Path);
        Assert.Equal("vendor/embed", (string?)sent.Body!["model"]);
        CheckForwarded(sent, "infer-fixture", false);
    }

    [Theory]
    [InlineData(Responses, false)] [InlineData(Responses, true)]
    [InlineData(Chat, false)] [InlineData(Chat, true)]
    [InlineData(Messages, false)] [InlineData(Messages, true)] [InlineData(Vercel, true)]
    public async Task Vapi_uses_chat_responses_and_cleans_up_transient_chats(string route, bool stream)
    {
        await using var host = await Start(request => request.Method == "DELETE"
            ? new(HttpStatusCode.NoContent) : Reply(request, NativeResponses));
        using var response = await host.PostAsync(route, Turn(route, "vapi", "AnthropicBedrock/CaseSensitive", stream), Vapi);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("fixture reply", wire);
        Assert.Contains("vendor_result", wire);
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(NativeResponses, sent.Path);
        Assert.Equal("api.vapi.ai", sent.Host);
        Assert.Equal("anthropic-bedrock", (string?)sent.Body!["assistant"]!["model"]!["provider"]);
        Assert.Equal("CaseSensitive", (string?)sent.Body["assistant"]!["model"]!["model"]);
        Assert.Equal("vapi-assistant-option", (string?)sent.Body["assistant"]!["future_assistant"]);
        Assert.False(sent.Body.AsObject().ContainsKey("model"));
        Assert.False(sent.Body.AsObject().ContainsKey("previousChatId"));
        CheckForwarded(sent, "vapi-fixture", stream);
        var cleanup = Assert.Single(host.Requests, r => r.Method == "DELETE");
        Assert.Equal("/chat/transient-42", cleanup.Path);
        Assert.Equal("Bearer vapi-fixture", cleanup.Headers["Authorization"]);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Vapi_retries_only_the_known_transcript_validation_error(bool stream)
    {
        await using var host = await Start(request => request.Method == "DELETE" ? new(HttpStatusCode.NoContent)
            : (string?)request.Body!["input"]![0]!["message"] == "hi"
                ? FixtureHost.Json("""{"message":["input.0.property message should not exist"]}""", HttpStatusCode.BadRequest)
                : Reply(request, NativeResponses));
        using var response = await host.PostAsync(Responses, $$"""
            {"model":"vapi/gpt-4o","input":[{"role":"user","content":"hi"}],"stream":{{(stream ? "true" : "false")}}}
            """, Vapi);
        Assert.Contains("fixture reply", await GatewayTests.Success(response));
        var attempts = host.Requests.Where(r => r.Method == "POST").ToArray();
        Assert.Equal(2, attempts.Length);
        Assert.Equal("hi", (string?)attempts[0].Body!["input"]![0]!["message"]);
        Assert.Equal("hi", (string?)attempts[1].Body!["input"]![0]!["content"]);
        Assert.Null(attempts[1].Body!["input"]![0]!["secondsFromStart"]);
        Assert.Single(host.Requests, r => r.Method == "DELETE");
    }

    [Theory]
    [InlineData(400, "unrelated validation error")]
    [InlineData(503, "input.property message should not exist")]
    public async Task Vapi_does_not_repeat_other_failed_requests(int status, string message)
    {
        await using var host = await Start(_ => FixtureHost.Json($$"""{"message":"{{message}}"}""", (HttpStatusCode)status));
        using var response = await host.PostAsync(Responses, """
            {"model":"vapi/gpt-4o","input":[{"role":"user","content":"hi"}]}
            """, Vapi);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal("POST", Assert.Single(host.Requests).Method);
    }

    [Fact]
    public async Task Vapi_Cleanup_failure_does_not_discard_output_or_existing_metadata()
    {
        await using var host = await Start(r => r.Method == "DELETE" ? FixtureHost.Json("{}", HttpStatusCode.ServiceUnavailable) : Reply(r, NativeResponses));
        using var response = await host.PostAsync(Responses, Turn(Responses, "vapi", "gpt-4o", false), Vapi);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("cleanup_failed", (string?)result["metadata"]!["warnings"]![0]!["type"]);
        Assert.Equal("[null,false,0]", result["metadata"]!["vendor_stamp"]!["flags"]!.ToJsonString());
    }

    [Fact]
    public async Task Vapi_cleans_up_when_a_stream_fails_after_creation()
    {
        await using var host = await Start(r => r.Method == "DELETE" ? new(HttpStatusCode.NoContent) : FixtureHost.Sse(
            """{"type":"response.created","sequence_number":0,"response":{"id":"resp_fixture","model":"native","status":"in_progress","output":[]},"chat":{"id":"chat-to-clean"}}"""));
        using var response = await host.PostAsync(Responses, Turn(Responses, "vapi", "gpt-4o", true), Vapi);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("response.created", wire);
        Assert.Contains("event: error", wire);
        Assert.Equal("/chat/chat-to-clean", Assert.Single(host.Requests, r => r.Method == "DELETE").Path);
        Assert.Single(host.Requests, r => r.Method == "POST");
    }

    private static void CheckForwarded(FixtureHost.UpstreamRequest sent, string key, bool stream)
    {
        Assert.Equal("Bearer " + key, sent.Headers["Authorization"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal("[null,false,0]", sent.Body!["future"]!["flags"]!.ToJsonString());
        Assert.False(sent.Body.AsObject().ContainsKey("api_key"));
    }

    private static string Turn(string route, string provider, string model, bool stream)
    {
        var options = JsonNode.Parse("""
            {"future":{"flags":[null,false,0]},"model":"wrong-model","stream":false,"api_key":"wrong-key"}
            """)!;
        if (provider == "vapi")
        {
            options["assistant"] = JsonNode.Parse("""{"model":{"model":"wrong","provider":"wrong"},"future_assistant":"vapi-assistant-option"}""");
            options["previousChatId"] = "wrong-chat";
        }
        var body = new JsonObject { ["model"] = provider + "/" + model };
        if (route == Vercel)
        {
            body["messages"] = JsonNode.Parse("""[{"id":"m","role":"user","parts":[{"type":"text","text":"hi"}]}]""");
            body["providerMetadata"] = new JsonObject { [provider] = options };
        }
        else
        {
            body["stream"] = stream;
            body[provider] = options;
            if (route == Responses) body["input"] = "hi";
            else
            {
                body["max_tokens"] = 20;
                body["messages"] = JsonNode.Parse("""[{"role":"user","content":"hi"}]""");
            }
        }
        return body.ToJsonString();
    }

    private static HttpResponseMessage Reply(FixtureHost.UpstreamRequest request, string route)
    {
        if (route == Chat) return request.Stream ? FixtureHost.Sse(
            """{"id":"chat_1","created":1,"model":"vendor/text","choices":[{"index":0,"delta":{"role":"assistant","content":"fixture reply"}}]}""",
            """{"id":"chat_1","created":1,"model":"vendor/text","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"vendor_result":{"flags":[null,false,0]}}""", "[DONE]")
            : FixtureHost.Json("""{"id":"chat_1","object":"chat.completion","created":1,"model":"vendor/text","choices":[{"index":0,"message":{"role":"assistant","content":"fixture reply"},"finish_reason":"stop"}],"vendor_result":{"flags":[null,false,0]}}""");
        if (route == Messages)
        {
            const string msg = """{"id":"msg_test","type":"message","role":"assistant","model":"native","content":[{"type":"text","text":"fixture reply"}],"stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":1},"vendor_result":{"flags":[null,false,0]}}""";
            return request.Stream ? FixtureHost.Sse("{\"type\":\"message_start\",\"message\":" + msg + "}", """{"type":"message_stop"}""") : FixtureHost.Json(msg);
        }
        var result = route == NativeResponses ? "{\"chatId\":\"transient-42\"," + Result[1..] : Result;
        if (!request.Stream) return FixtureHost.Json(result);
        var created = "{\"type\":\"response.created\",\"sequence_number\":0,\"response\":" + result.ReplaceLineEndings(" ") + "}";
        var completed = "{\"type\":\"response.completed\",\"sequence_number\":2,\"response\":" + result.ReplaceLineEndings(" ") + "}";
        const string delta = """{"type":"response.output_text.delta","sequence_number":1,"item_id":"msg_1","output_index":0,"content_index":0,"delta":"fixture reply"}""";
        if (route != NativeResponses) return FixtureHost.Sse(created, delta, completed);
        return new(HttpStatusCode.OK)
        {
            Content = new StringContent($"data: {created}\n\nevent: response.output_text.delta\ndata: {delta.Replace("\"type\":\"response.output_text.delta\",", "")}\n\ndata: {completed}\n\n",
                System.Text.Encoding.UTF8, "text/event-stream")
        };
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddHaimaker().AddInfermatic().AddVapi(),
            additionalHttpClients: ["haimaker", "infermatic", "vapi"]);
}
