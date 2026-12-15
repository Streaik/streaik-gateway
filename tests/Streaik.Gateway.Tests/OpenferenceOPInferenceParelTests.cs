using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class OpenferenceOPInferenceParelTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string FixtureKey = "port-fixture-secret";
    private const string SessionMessages = "/sessions/session-1/messages";
    private const string Raw = """{"flags":[false,0,null],"map":{"empty":null}}""";

    [Theory]
    [InlineData(Chat, Chat, false)]
    [InlineData(Chat, Chat, true)]
    [InlineData(Responses, Responses, false)]
    [InlineData(Responses, Responses, true)]
    [InlineData(Messages, Messages, false)]
    [InlineData(Messages, Messages, true)]
    [InlineData(Vercel, Chat, true)]
    public async Task Openference_uses_native_routes_with_scoped_options(string route, string native, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var body = GatewayTests.Request(route, "openference/vendor/Model", stream);
        SetOptions(body, route, "openference");
        using var response = await host.PostAsync(route, body.ToJsonString(), Key("openference"), GatewayTests.AnthropicVersion, ("X-OPInference-Key", "other-secret"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (route != Vercel) Assert.Contains(route == Messages && stream ? "future_content" : "future_response", wire);
        var request = Assert.Single(host.Requests);
        Check(request, "api.openference.com", native);
        Assert.Equal(stream, request.Stream);
        Assert.Equal("vendor/Model", (string?)request.Body!["model"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), request.Body["native_option"]));
        Assert.Null(request.Body["authorization"]);
        Assert.Null(request.Body["openference"]);
        if (route == Messages) Assert.Equal(GatewayTests.AnthropicVersion.Item2, request.Headers["anthropic-version"]);
    }

    [Theory]
    [InlineData("/v1/embeddings", false)]
    [InlineData("/api/embeddings", true)]
    public async Task Openference_keeps_embeddings_and_raw_response_extensions(string route, bool vercel)
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"object":"list","model":"vendor/vector","data":[{"object":"embedding","index":0,"embedding":[0.25]}],"usage":{"prompt_tokens":2,"total_tokens":2},"native_trace":{"trace":[1,null]}}
            """));
        var input = JsonNode.Parse(vercel ? """{"model":"openference/vendor/vector","values":["text"]}"""
            : """{"model":"openference/vendor/vector","input":"text"}""")!.AsObject();
        var options = JsonNode.Parse($$"""{"openference":{"native_option":{{Raw}},"input":"ignore","model":"ignore"} }""");
        if (vercel) input["providerOptions"] = options;
        else input["openference"] = options!["openference"]!.DeepClone();
        using var response = await host.PostAsync(route, input.ToJsonString(), Key("openference"));
        Assert.Contains("0.25", await GatewayTests.Success(response));
        if (vercel) Assert.Contains("native_trace", await response.Content.ReadAsStringAsync());
        var request = Assert.Single(host.Requests);
        Check(request, "api.openference.com", "/v1/embeddings");
        Assert.Equal("vendor/vector", (string?)request.Body!["model"]);
        Assert.DoesNotContain("ignore", request.Body.ToJsonString());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), request.Body["native_option"]));
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task OPInference_bridges_to_chat_and_preserves_scoped_json(string route, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var body = GatewayTests.Request(route, "opinference/vendor/Model", stream);
        SetOptions(body, route, "opinference");
        using var response = await host.PostAsync(route, body.ToJsonString(), Key("opinference"), ("X-Openference-Key", "other-secret"));
        Assert.Contains("hello", await GatewayTests.Success(response));
        var request = Assert.Single(host.Requests);
        Check(request, "api.opinference.com", Chat);
        Assert.Equal("vendor/Model", (string?)request.Body!["model"]);
        Assert.Equal(stream, request.Stream);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), request.Body["native_option"]));
        Assert.Null(request.Body["authorization"]);
        if (stream) Assert.True((bool?)request.Body["stream_options"]?["include_usage"]);
    }

    [Fact]
    public async Task OPInference_honors_scoped_usage_override_and_redacts_stream_errors()
    {
        await using var host = await Start(_ => FixtureHost.Sse($$$"""{"error":{"message":"Unavailable: {{{FixtureKey}}}"}}""", "[DONE]"));
        var body = GatewayTests.Request(Chat, "opinference/vendor/Model", true);
        body["opinference"] = JsonNode.Parse("""{"stream_options":{"include_usage":false,"native":null}}""");
        using var response = await host.PostAsync(Chat, body.ToJsonString(), Key("opinference"));
        var wire = await response.Content.ReadAsStringAsync();
        Assert.Contains("error", wire, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(FixtureKey, wire);
        var request = Assert.Single(host.Requests);
        Assert.Equal(false, (bool?)request.Body!["stream_options"]!["include_usage"]);
        Assert.True(request.Body["stream_options"]!.AsObject().ContainsKey("native"));
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Messages)]
    [InlineData(Vercel)]
    public async Task OPInference_preserves_exact_native_generation_options_without_overriding_gateway_controls(string route)
    {
        await using var host = await Start(FixtureHost.Reply);
        var body = GatewayTests.Request(route, "opinference/vendor/Model", true);
        var native = JsonNode.Parse("""
            {"opinference":{"temperature":null,"stream_options":{"include_usage":false,"future":null},"model":"spoof","messages":[],"stream":false,"tools":[]}}
            """);
        body[route == Vercel ? "providerMetadata" : "providerOptions"] = native;
        using var response = await host.PostAsync(route, body.ToJsonString(), Key("opinference"));
        Assert.Contains("hello", await GatewayTests.Success(response));
        var request = Assert.Single(host.Requests);
        Assert.Equal("vendor/Model", (string?)request.Body!["model"]);
        Assert.Equal("hello", (string?)request.Body["messages"]![0]!["content"]);
        Assert.True((bool?)request.Body["stream"]);
        Assert.True(request.Body["tools"] is null or JsonArray { Count: 0 });
        Assert.True(request.Body.AsObject().ContainsKey("temperature"));
        Assert.Null(request.Body["temperature"]);
        Assert.False((bool?)request.Body["stream_options"]!["include_usage"]);
        Assert.True(request.Body["stream_options"]!.AsObject().ContainsKey("future"));
    }

    [Fact]
    public async Task Discovery_uses_provider_credentials_and_preserves_native_model_information()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.openference.com" => FixtureHost.Json("""{"data":[{"id":"vendor/Model","context_length":262144,"max_output_tokens":4096,"pricing":{"prompt":"0.000002","completion":"0.000004","cache_read":"0.000001"}}]}"""),
            "api.opinference.com" => FixtureHost.Json("""
                {"data":[
                  {"id":"vendor/Model","modality":"text","active":true,"name":"Model Name","owned_by":"vendor","description":"Native model","created":32,
                   "context_length":32768,"max_output_tokens":4096,"pricing":{"rules":[
                     {"unit":"input_tokens","usd":"2","per":1000000},
                     {"unit":"output_tokens","usd":"4","per":1000000},
                     {"unit":"cached_input_tokens","usd":"0.5","per":1000000}
                   ]}},
                  {"id":"vendor/vector","modality":"embeddings","active":true},
                  {"id":"vendor/retired","modality":"text","active":false},
                  {"id":"vendor/image","modality":"image","active":true}
                ]}
                """),
            "api.parel.sh" => FixtureHost.Json("""[{"name":"helper","description":"Native agent"}]"""),
            _ => throw new InvalidOperationException()
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("openference/", await GatewayTests.Success(anonymous));
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Key("openference"), Key("opinference"), Key("parel"));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        var openference = models["openference/vendor/Model"]!;
        Assert.Equal(262144, (int?)openference["context_window"]);
        Assert.Contains("4096", openference.ToJsonString());
        Assert.NotNull(openference["pricing"]);
        var opinference = models["opinference/vendor/Model"]!;
        Assert.Equal("language", (string?)opinference["type"]);
        Assert.Equal("Model Name", (string?)opinference["name"]);
        Assert.Equal("vendor", (string?)opinference["owned_by"]);
        Assert.Equal("Native model", (string?)opinference["description"]);
        Assert.Equal(32, (int?)opinference["created"]);
        Assert.Equal(32768, (int?)opinference["context_window"]);
        Assert.Equal(4096, (int?)opinference["max_tokens"]);
        Assert.Equal(0.000002m, (decimal?)opinference["pricing"]?["input"]);
        Assert.Equal(0.000004m, (decimal?)opinference["pricing"]?["output"]);
        Assert.Equal(0.0000005m, (decimal?)opinference["pricing"]?["input_cache_read"]);
        Assert.Equal("embedding", (string?)models["opinference/vendor/vector"]!["type"]);
        Assert.DoesNotContain("opinference/vendor/retired", models.Keys);
        Assert.DoesNotContain("opinference/vendor/image", models.Keys);
        Assert.Equal("Native agent", (string?)models["parel/helper"]!["description"]);
        var requests = host.Requests.ToArray();
        Assert.Equal(3, requests.Length);
        Assert.All(requests, request => Check(request, request.Host, request.Host == "api.parel.sh" ? "/agents" : "/v1/models"));
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task Parel_projects_command_results_and_redacted_receipts_on_all_chat_surfaces(string route, bool stream)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/sessions" => FixtureHost.Json($$"""{"id":"session-1","agentId":"agent-1","api_key":"{{FixtureKey}}","future":{{Raw}}}"""),
            SessionMessages + "?view=chat" => FixtureHost.Json("[]"),
            SessionMessages => FixtureHost.Json("""{"status":"executed","result":{"ok":true,"reply":"command reply"}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        var body = GatewayTests.Request(route, "parel/helper", stream);
        var options = JsonNode.Parse($$"""{"session":{"future":{{Raw}},"agent":"wrong"},"message":{"content":[{"type":"native","data":[0,null]}],"hints":{{Raw}}},"idempotency_key":"port-request"}""");
        if (route == Vercel) body["providerMetadata"] = new JsonObject { ["parel"] = options };
        else body["providerOptions"] = new JsonObject { ["parel"] = options };
        using var response = await host.PostAsync(route, body.ToJsonString(), Key("parel"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("command reply", wire);
        Assert.Contains("session-1", wire);
        Assert.DoesNotContain(FixtureKey, wire);
        Assert.DoesNotContain("api_key", wire);
        if (route == Vercel)
        {
            var parts = GatewayTests.StreamParts(wire).ToArray();
            Assert.Single(parts, part => (string?)part["type"] == "tool-input-available");
            Assert.Single(parts, part => (string?)part["type"] == "tool-output-available" && (bool?)part["preliminary"] == true);
            var done = Assert.Single(parts, part => (string?)part["type"] == "tool-output-available" && (bool?)part["preliminary"] != true);
            Assert.True((bool?)done["providerExecuted"]);
            Assert.Equal("session-1", (string?)done["output"]!["session_id"]);
        }
        var requests = host.Requests.ToArray();
        Assert.Equal(3, requests.Length);
        Assert.All(requests, request => Check(request, "api.parel.sh", request.Path));
        Assert.Equal("helper", (string?)requests[0].Body!["agent"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), requests[0].Body!["future"]));
        Assert.Equal("port-request", requests[2].Headers["Idempotency-Key"]);
        Assert.Equal("native", (string?)requests[2].Body!["content"]![0]!["type"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), requests[2].Body!["hints"]));
    }

    [Fact]
    public async Task Parel_replays_a_vercel_receipt_without_resending_history_and_matches_the_queued_turn()
    {
        var reads = 0;
        var submits = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/sessions" => FixtureHost.Json("""{"id":"session-1","agentId":"agent-1"}"""),
            "/sessions/session-1" => FixtureHost.Json("""{"id":"session-1","agentId":"agent-1"}"""),
            "/agents/helper" => FixtureHost.Json("""{"id":"agent-1"}"""),
            SessionMessages + "?view=chat" when Interlocked.Increment(ref reads) <= 2 => FixtureHost.Json("[]"),
            SessionMessages + "?view=chat" => FixtureHost.Json("""[{"role":"assistant","turnId":"other","content":"wrong reply"},{"role":"assistant","turnId":"turn-2","parts":[{"type":"text","text":"matched reply"}],"future":[null,0]}]"""),
            SessionMessages when Interlocked.Increment(ref submits) == 1 => FixtureHost.Json("""{"status":"executed","result":{"ok":true,"reply":"initial reply"}}"""),
            SessionMessages => FixtureHost.Json("""{"status":"queued"}"""),
            "/sessions/session-1/turns?by_idempotency_key=queued-replay" => FixtureHost.Json("""{"turnId":"turn-2"}"""),
            "/turns/turn-2" => FixtureHost.Json("""{"id":"turn-2","status":"completed","future":null}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        var body = GatewayTests.Request(Vercel, "parel/helper", true);
        using var first = await host.PostAsync(Vercel, body.ToJsonString(), Key("parel"));
        var output = GatewayTests.StreamParts(await GatewayTests.Success(first)).Last(part => (string?)part["type"] == "tool-output-available");
        body["messages"]!.AsArray().Add(new JsonObject { ["id"] = "assistant_1", ["role"] = "assistant", ["parts"] = new JsonArray(new JsonObject
        {
            ["type"] = "dynamic-tool", ["toolCallId"] = (string?)output["toolCallId"], ["toolName"] = "parel_session", ["state"] = "output-available",
            ["output"] = output["output"]!.DeepClone(), ["providerExecuted"] = true
        }) });
        body["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"user_2","role":"user","parts":[{"type":"text","text":"next turn"}]}"""));
        body["providerMetadata"] = JsonNode.Parse("""{"parel":{"idempotency_key":"queued-replay"}}""");
        using var second = await host.PostAsync(Vercel, body.ToJsonString(), Key("parel"));
        var parts = GatewayTests.StreamParts(await GatewayTests.Success(second)).ToArray();
        var delta = Assert.Single(parts, part => (string?)part["type"] == "text-delta");
        Assert.Equal("matched reply", (string?)delta["delta"]);
        var raw = parts.Last(part => (string?)part["type"] == "tool-output-available")["output"]!;
        Assert.Equal("turn-2", (string?)raw["turn_id"]);
        Assert.True(raw["turn"]!.AsObject().ContainsKey("future"));
        Assert.Single(host.Requests, request => request.Path == "/sessions");
        Assert.Equal("next turn", (string?)host.Requests.Last(request => request.Path == SessionMessages).Body!["content"]);
        Assert.Equal(2, submits);
    }

    [Fact]
    public async Task Parel_checks_session_ownership_before_submitting_a_message()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/sessions/session-1" => FixtureHost.Json("""{"id":"session-1","agentId":"wrong-agent"}"""),
            "/agents/helper" => FixtureHost.Json("""{"id":"agent-1"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Responses,
            """{"model":"parel/helper","input":"hello","parel":{"session_id":"session-1"}}""", Key("parel"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("different agent", await response.Content.ReadAsStringAsync());
        Assert.Equal(2, host.Requests.Count());
        Assert.All(host.Requests, request => Assert.Equal("GET", request.Method));
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Messages)]
    [InlineData(Responses)]
    public async Task Parel_replays_native_receipts_without_creating_another_session(string route)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/sessions" or "/sessions/session-1" => FixtureHost.Json("""{"id":"session-1","agentId":"agent-1"}"""),
            "/agents/helper" => FixtureHost.Json("""{"id":"agent-1"}"""),
            SessionMessages + "?view=chat" => FixtureHost.Json("[]"),
            SessionMessages => FixtureHost.Json("""{"status":"executed","result":{"ok":true,"reply":"command reply"}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        var body = GatewayTests.Request(route, "parel/helper", false);
        using var first = await host.PostAsync(route, body.ToJsonString(), Key("parel"));
        var result = await Body(first);
        switch (route)
        {
            case Chat:
                body["providerMetadata"] = result["metadata"]!.DeepClone();
                body["messages"]!.AsArray().Add(JsonNode.Parse("""{"role":"assistant","content":"first reply"}"""));
                body["messages"]!.AsArray().Add(JsonNode.Parse("""{"role":"user","content":"follow-up"}"""));
                break;
            case Messages:
                body["messages"]!.AsArray().Add(new JsonObject { ["role"] = "assistant", ["content"] = result["content"]!.DeepClone() });
                body["messages"]!.AsArray().Add(JsonNode.Parse("""{"role":"user","content":"follow-up"}"""));
                break;
            default:
                body["input"] = new JsonArray([JsonNode.Parse("""{"role":"user","content":"hello"}"""),
                    .. result["output"]!.AsArray().Select(item => item!.DeepClone()), JsonNode.Parse("""{"role":"user","content":"follow-up"}""")]);
                break;
        }
        using var second = await host.PostAsync(route, body.ToJsonString(), Key("parel"));
        Assert.Contains("command reply", await GatewayTests.Success(second));
        Assert.Single(host.Requests, request => request.Path == "/sessions");
        Assert.Single(host.Requests, request => request.Path == "/agents/helper");
        var messages = host.Requests.Where(request => request.Path == SessionMessages).ToArray();
        Assert.Equal(2, messages.Length);
        Assert.Equal("follow-up", (string?)messages[1].Body!["content"]);
    }

    [Fact]
    public async Task Parel_does_not_return_another_turns_reply_when_a_queued_reply_is_missing()
    {
        var reads = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/sessions" => FixtureHost.Json("""{"id":"session-1","agentId":"agent-1"}"""),
            SessionMessages + "?view=chat" when Interlocked.Increment(ref reads) == 1 => FixtureHost.Json("[]"),
            SessionMessages => FixtureHost.Json("""{"status":"queued","turnId":"expected"}"""),
            "/turns/expected" => FixtureHost.Json("""{"status":"completed"}"""),
            SessionMessages + "?view=chat" => FixtureHost.Json("""[{"role":"assistant","turnId":"other","content":"wrong reply"}]"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Responses, """{"model":"parel/helper","input":"hello"}""", Key("parel"));
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain("wrong reply", await response.Content.ReadAsStringAsync());
        Assert.Equal(2, reads);
    }

    private static void SetOptions(JsonObject body, string route, string provider)
    {
        var options = JsonNode.Parse($$"""{"native_option":{{Raw}},"model":"wrong","authorization":"wrong"}""");
        if (route == Vercel) body["providerMetadata"] = new JsonObject { [provider] = options };
        else if (provider == "opinference" && route != Chat) body["providerOptions"] = new JsonObject { [provider] = options };
        else body[provider] = options;
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddOpenference().AddOPInference().AddParel(),
            additionalHttpClients: ["openference", "opinference", "parel"]);

    private static (string Name, string Value) Key(string id) => ($"X-{id}-Key", FixtureKey);

    private static void Check(FixtureHost.UpstreamRequest request, string host, string path)
    {
        Assert.Equal(host, request.Host);
        Assert.Equal(path, request.Path);
        Assert.Equal("Bearer " + FixtureKey, request.Headers["Authorization"]);
        Assert.DoesNotContain(request.Headers.Keys, name => name.EndsWith("-Key", StringComparison.OrdinalIgnoreCase) && name != "Idempotency-Key");
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
