using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class AgenticsWorkforceDustTests
{
    private static readonly (string, string) Agentics = ("X-Agentics-Key", "agentics-fixture");
    private static readonly (string, string) Workforce = ("X-AgenticWorkforceME-Key", "workforce-fixture");
    private static readonly (string, string) Dust = ("X-Dust-Key", "dust-fixture");

    [Fact]
    public async Task Discovery_uses_only_configured_provider_keys_and_preserves_native_model_ids()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"vendor/chat","display_name":"Vendor","context_length":4096}]}"""),
            "/v1/images/models" => FixtureHost.Json("""{"data":[{"name":"paint","provider":"studio"}]}"""),
            "/v1/audio/voices" => FixtureHost.Json("""{"defaultVoice":"v1","voices":[{"id":"v1","name":"Voice"}]}"""),
            "/v1/agents?limit=100" => FixtureHost.Json("""{"items":[{"id":"first"}],"next_cursor":"a+b"}"""),
            "/v1/agents?limit=100&cursor=a%2Bb" => FixtureHost.Json("""{"items":[{"id":"second","name":"Second"}]}"""),
            "/api/v1/w/work/assistant/agent_configurations?view=all" => FixtureHost.Json("""{"agentConfigurations":[{"sId":"helper","status":"active"},{"sId":"hidden","status":"archived"}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var unconfigured = await host.GetAsync("/v1/models");
        await GatewayTests.Success(unconfigured);
        Assert.Empty(host.Requests);
        using var configured = await host.GetAsync("/v1/models", Agentics, Workforce, Dust);
        var catalog = (await Body(configured))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal(4096, (int?)catalog["agentics/vendor/chat"]!["context_window"]);
        Assert.Equal("image", (string?)catalog["agentics/paint"]!["type"]);
        Assert.Equal("speech", (string?)catalog["agentics/tts/v1"]!["type"]);
        Assert.Contains("agentics/stt", catalog.Keys);
        Assert.Contains("agentics/embed", catalog.Keys);
        Assert.Contains("agenticworkforceme/second/run", catalog.Keys);
        Assert.Contains("dust/work/helper", catalog.Keys);
        Assert.DoesNotContain("dust/work/hidden", catalog.Keys);
        foreach (var request in host.Requests)
        {
            var key = request.Host switch { "api.agentics.co.za" => Agentics.Item2, "console.agenticworkforce.me" => Workforce.Item2, "dust.tt" => Dust.Item2,
                _ => throw new InvalidOperationException(request.Host) };
            Assert.Equal($"Bearer {key}", request.Headers["Authorization"]);
            if (request.Host == "console.agenticworkforce.me") Assert.Equal("tenant", request.Headers["X-Tenant-Id"]);
        }
    }

    [Theory]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/responses", true)]
    [InlineData("/v1/chat/completions", false)]
    [InlineData("/v1/messages", true)]
    [InlineData("/api/chat", true)]
    public async Task Agentics_agent_routes_and_keeps_raw_options_and_output(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/agent/message", request.Path);
            Assert.Equal("hello", (string?)request.Body!["message"]);
            Assert.Equal(7, (int?)request.Body["future"]!["values"]![1]);
            Assert.False(request.Body.AsObject().ContainsKey("model"));
            return FixtureHost.Json("""{"response":"Agent reply","tokensUsed":8,"native_detail":{"list":[false,0,null]},"authorization":"secret"}""");
        });
        var body = Turn(route, "agentics/agent", stream, "hello");
        body[route == "/api/chat" ? "providerMetadata" : "agentics"] = JsonNode.Parse(route == "/api/chat"
            ? """{"agentics":{"future":{"values":[null,7]},"model":"other"}}""" : """{"future":{"values":[null,7]},"model":"other"}""");
        using var response = await host.PostAsync(route, body.ToJsonString(), Agentics, Dust);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("Agent reply", wire);
        Assert.Contains("native_detail", wire);
        Assert.DoesNotContain("secret", wire);
        Assert.Equal("Bearer " + Agentics.Item2, Assert.Single(host.Requests).Headers["Authorization"]);
    }

    [Fact]
    public async Task Agentics_native_chat_embeddings_and_media_keep_their_own_payloads()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/images/models" => FixtureHost.Json("""{"data":[{"name":"paint"}]}"""),
            "/v1/chat/completions" => Check(request, """{"id":"chat","model":"vendor/chat","choices":[{"index":0,"message":{"role":"assistant","content":"Native chat"},"finish_reason":"stop"}],"unknown":{"enabled":true}}"""),
            "/v1/embeddings" => Check(request, """{"object":"list","model":"embed","data":[{"object":"embedding","embedding":[0.125],"index":0}],"unknown":{"enabled":true}}"""),
            "/v1/images/generations" => Check(request, """{"created":1,"data":[{"b64_json":"AQID"}],"unknown":{"enabled":true}}"""),
            "/v1/audio/tts" => Check(request, """{"audioData":"AQID","format":"wav","unknown":{"enabled":true}}"""),
            "/v1/audio/stt" => FixtureHost.Json("""{"text":"transcribed","durationMs":1250,"unknown":{"enabled":true}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        foreach (var (route, payload, expected) in new[]
        {
            ("/v1/chat/completions", """{"model":"agentics/vendor/chat","messages":[{"role":"user","content":"hi"}],"agentics":{"future":true}}""", "Native chat"),
            ("/v1/embeddings", """{"model":"agentics/embed","input":"hi","agentics":{"future":true}}""", "0.125"),
            ("/api/embeddings", """{"model":"agentics/embed","values":["hi"],"providerOptions":{"agentics":{"future":true}}}""", "0.125"),
            ("/v1/images/generations", """{"model":"agentics/paint","prompt":"draw","size":"512x768","agentics":{"future":true}}""", "AQID"),
            ("/api/speech", """{"model":"agentics/tts/voice-fixture","text":"hi","providerOptions":{"agentics":{"future":true}}}""", "AQID"),
            ("/api/transcriptions", """{"model":"agentics/stt","audio":"AQID","mediaType":"audio/wav","providerOptions":{"agentics":{"language":"nl","future":true}}}""", "transcribed")
        })
        {
            using var response = await host.PostAsync(route, payload, Agentics);
            var wire = await GatewayTests.Success(response);
            Assert.Contains(expected, wire);
            if (route != "/v1/embeddings") Assert.Contains("unknown", wire);
        }
        var image = Assert.Single(host.Requests, request => request.Path == "/v1/images/generations");
        Assert.Equal(768, (int?)image.Body!["height"]);
        Assert.Equal("paint", (string?)image.Body["model"]);
        var speech = Assert.Single(host.Requests, request => request.Path == "/v1/audio/tts");
        Assert.Equal("voice-fixture", (string?)speech.Body!["voice"]);
        var stt = Assert.Single(host.Requests, request => request.Path == "/v1/audio/stt");
        Assert.Contains("nl", stt.RawBody);

        static HttpResponseMessage Check(FixtureHost.UpstreamRequest request, string json)
        {
            Assert.True((bool?)request.Body!["future"]);
            return FixtureHost.Json(json);
        }
    }

    [Fact]
    public async Task Workforce_continues_thread_from_provider_receipt_and_keeps_pending_and_streamed_data()
    {
        var details = 0;
        await using var host = await Start(request =>
        {
            Assert.Equal("Bearer " + Workforce.Item2, request.Headers["Authorization"]);
            Assert.Equal("tenant", request.Headers["X-Tenant-Id"]);
            return request.Path switch
            {
                "/v1/threads" => FixtureHost.Json("""{"id":"thread-1","future":{"value":1}}"""),
                "/v1/threads/thread-1/messages" => FixtureHost.Json((string?)request.Body!["content"] == "again" ? """{"run_id":"run-2"}""" : """{"run_id":"run-1"}"""),
                "/v1/runs/run-1" when ++details == 1 => FixtureHost.Json("""{"run":{"status":"running","agent_id":"first","thread_id":"thread-1"}}"""),
                "/v1/runs/run-1" => FixtureHost.Json("""{"run":{"status":"succeeded","agent_id":"first","thread_id":"thread-1","output":{"text":"hello"},"tokens_in":2,"tokens_out":1}}"""),
                "/v1/runs/run-1/events?since=-1" => FixtureHost.Sse("""{"type":"llm.delta","text":"hello","future":{"values":[null,false]}}""", """{"type":"run.completed"}"""),
                "/v1/runs/run-2" => FixtureHost.Json("""{"run":{"status":"waiting_approval","agent_id":"first","thread_id":"thread-1"},"pending":{"unknown":[null]}}"""),
                "/v1/agents/first/runs" => FixtureHost.Json("""{"run_id":"one-off"}"""),
                "/v1/runs/one-off" => FixtureHost.Json("""{"run":{"status":"succeeded","agent_id":"first","output":"one off"}}"""),
                _ => throw new InvalidOperationException(request.Path)
            };
        });
        using var first = await host.PostAsync("/v1/responses", """
            {"model":"agenticworkforceme/first","input":"hello","agenticworkforceme":{"idempotency_key":"test-id","thread":{"subject":"test"},"body":{"future":{"k":null}}}}
            """, Workforce, Dust);
        var result = await Body(first);
        Assert.Equal("completed", (string?)result["status"]);
        Assert.Equal(3, (int?)result["usage"]!["total_tokens"]);
        Assert.Contains("\"values\":[null,false]", result["providerMetadata"]!.ToJsonString());
        var receipt = result["output"]!.AsArray().Single(item => (string?)item!["type"] == "mcp_call");
        var next = new JsonObject { ["model"] = "agenticworkforceme/first", ["input"] = new JsonArray(receipt!.DeepClone(),
            JsonNode.Parse("""{"role":"user","content":"again"}""")) };
        using var second = await host.PostAsync("/v1/responses", next.ToJsonString(), Workforce);
        var pending = await Body(second);
        Assert.Equal("incomplete", (string?)pending["status"]);
        Assert.Contains("\"pending\"", pending["providerMetadata"]!.ToJsonString());
        Assert.Single(host.Requests, request => request.Path == "/v1/threads");
        Assert.Equal("test-id", host.Requests.First(request => request.Path.EndsWith("/messages", StringComparison.Ordinal)).Headers["Idempotency-Key"]);
        using var one = await host.PostAsync("/v1/responses", """
            {"model":"agenticworkforceme/first/run","input":"start","stream":true,"agenticworkforceme":{"input":{"records":[null,1]}}}
            """, Workforce);
        Assert.Contains("one off", await GatewayTests.Success(one));
        Assert.Equal(1, (int?)Assert.Single(host.Requests, request => request.Path == "/v1/agents/first/runs").Body!["input"]!["records"]![1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dust_approval_round_trips_child_identity_and_resumes_parent_cursor(bool approved)
    {
        const string conversation = "/api/v1/w/work/assistant/conversations";
        await using var host = await Start(request => request.Path switch
        {
            conversation => FixtureHost.Json("""{"conversation":{"sId":"root","content":[[{"sId":"user","type":"user_message"},{"sId":"parent","type":"agent_message","configuration":{"sId":"helper"}}]]}}"""),
            conversation + "/root/messages/parent/events" => DustSse("cursor-1", """
                {"data":{"type":"tool_approve_execution","actionId":"act","conversationId":"child","messageId":"sub","isLastBlockingEventForStep":true,"metadata":{"toolName":"lookup"},"future":{"new":[null,7]}}}
                """),
            conversation + "/child/messages/sub/validate-action" => FixtureHost.Json("""{"success":true}"""),
            conversation + "/root/messages/parent/events?lastEventId=cursor-1" => FixtureHost.Sse("""{"type":"agent_message_success","message":{"content":"Resumed"}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var first = await host.PostAsync("/v1/responses", """
            {"model":"dust/work/helper","input":"start","providerOptions":{"dust":{"future":{"one":true}}}}
            """, Dust, Workforce);
        var initial = await Body(first);
        var output = initial["output"]!.AsArray();
        var review = output.Single(item => (string?)item!["type"] == "mcp_approval_request")!;
        var receipt = output.Single(item => (string?)item!["type"] == "mcp_call")!;
        Assert.Contains("cursor-1", (string?)review["arguments"]);
        Assert.Contains("\"new\":[null,7]", initial["providerMetadata"]!.ToJsonString());
        Assert.True((bool?)host.Requests.First().Body!["future"]!["one"]);
        var next = new JsonObject { ["model"] = "dust/work/helper", ["input"] = new JsonArray(receipt.DeepClone(), review.DeepClone(), new JsonObject
        {
            ["type"] = "mcp_approval_response", ["approval_request_id"] = review["id"]!.DeepClone(), ["approve"] = approved
        }), ["streaik_mcp_approvals"] = initial["metadata"]!["streaik_mcp_approvals"]!.DeepClone() };
        using var second = await host.PostAsync("/v1/responses", next.ToJsonString(), Dust);
        Assert.Contains("Resumed", await GatewayTests.Success(second));
        var decision = Assert.Single(host.Requests, request => request.Path.EndsWith("/validate-action", StringComparison.Ordinal));
        Assert.Equal(approved, (bool?)decision.Body!["approved"]);
        Assert.Equal("act", (string?)decision.Body["actionId"]);
        Assert.All(host.Requests, request => Assert.Equal("Bearer " + Dust.Item2, request.Headers["Authorization"]));
    }

    [Fact]
    public async Task Dust_API_Chat_replays_only_the_protected_approval_and_compact_conversation_receipt()
    {
        const string conversation = "/api/v1/w/work/assistant/conversations";
        await using var host = await Start(request => request.Path switch
        {
            conversation => FixtureHost.Json("""{"conversation":{"sId":"root","content":[[{"sId":"parent","type":"agent_message","configuration":{"sId":"helper"}}]]}}"""),
            conversation + "/root/messages/parent/events" => DustSse("cursor-1", """{"type":"tool_approve_execution","actionId":"act","isLastBlockingEventForStep":true,"metadata":{"toolName":"lookup"}}"""),
            conversation + "/root/messages/parent/validate-action" => FixtureHost.Json("""{"success":true}"""),
            conversation + "/root/messages/parent/events?lastEventId=cursor-1" => FixtureHost.Sse("""{"type":"agent_message_success","message":{"content":"Done"}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        var chat = Turn("/api/chat", "dust/work/helper", true, "hello");
        chat["id"] = "dust-test-chat";
        using var first = await host.PostAsync("/api/chat", chat.ToJsonString(), Dust);
        var wire = await GatewayTests.Success(first);
        var chunks = wire.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal)).Select(line => JsonNode.Parse(line[6..])!).ToList();
        var review = chunks.Single(item => (string?)item["type"] == "tool-approval-request");
        var approvalInput = chunks.Single(item => (string?)item["type"] == "tool-input-available" && JsonNode.DeepEquals(item["toolCallId"], review["toolCallId"]));
        var receipt = chunks.Single(item => (string?)item["type"] == "tool-output-available" && (string?)item["toolCallId"] is { } id && id.StartsWith("dust-conversation-", StringComparison.Ordinal));
        var decision = new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = approvalInput["toolName"]!.DeepClone(), ["state"] = "approval-responded",
            ["providerExecuted"] = true, ["toolCallId"] = review["toolCallId"]!.DeepClone(), ["input"] = approvalInput["input"]!.DeepClone(),
            ["toolMetadata"] = approvalInput["toolMetadata"]!.DeepClone(), ["approval"] = new JsonObject { ["id"] = review["approvalId"]!.DeepClone(), ["approved"] = true } };
        chat["messages"]!.AsArray().Add(new JsonObject { ["role"] = "assistant", ["id"] = "assistant", ["parts"] = new JsonArray(new JsonObject
        {
            ["type"] = "dynamic-tool", ["toolName"] = "create_dust_conversation", ["state"] = "output-available", ["toolCallId"] = receipt["toolCallId"]!.DeepClone(),
            ["providerExecuted"] = true, ["input"] = new JsonObject(), ["output"] = receipt["output"]!.DeepClone(), ["resultProviderMetadata"] = receipt["providerMetadata"]!.DeepClone()
        }, decision) });
        decision["input"]!["actionId"] = "wrong";
        using var tampered = await host.PostAsync("/api/chat", chat.ToJsonString(), Dust);
        Assert.Equal(HttpStatusCode.Forbidden, tampered.StatusCode);
        Assert.DoesNotContain(host.Requests, request => request.Path.EndsWith("/validate-action", StringComparison.Ordinal));
        decision["input"] = approvalInput["input"]!.DeepClone();
        using var resumed = await host.PostAsync("/api/chat", chat.ToJsonString(), Dust);
        Assert.Contains("Done", await GatewayTests.Success(resumed));
        Assert.Single(host.Requests, request => request.Path.EndsWith("/validate-action", StringComparison.Ordinal));
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddAgentics().AddAgenticWorkforceME().AddDust().AddStreaikReferences(),
            configureHost: builder => { builder.Configuration["Providers:agenticworkforceme:TenantId"] = "tenant"; builder.Configuration["Providers:dust:WorkspaceId"] = "work"; },
            additionalHttpClients: ["agentics", "agentics-assets", "agenticworkforceme", "dust"]);

    private static JsonObject Turn(string route, string model, bool stream, string text)
    {
        var body = GatewayTests.Request(route, model, stream);
        if (route == "/api/chat") body["messages"] = new JsonArray(new JsonObject { ["id"] = "user", ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) });
        else if (route == "/v1/responses") body["input"] = text;
        else body["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = text });
        return body;
    }

    private static HttpResponseMessage DustSse(string cursor, string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($"id: {cursor}\ndata: {json}\n\n", Encoding.UTF8, "text/event-stream")
    };

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
