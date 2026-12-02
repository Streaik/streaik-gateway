using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public class ManagedAgentsTests
{
    private const string Model = "anthropic/agent/agent_test/env_main";
    private const string SessionResource = "/v1/sessions/sesn_test";
    private const string Session = SessionResource + "/events";
    private const string Item = "streaik_anthropic_tool";
    private const string Options = "streaik_anthropic_managed_agents";
    private const string Tools = "streaik_anthropic_tools";
    private const string SessionTool = "create_managed_agent_session";

    [Fact]
    public async Task DiscoversAgentEnvironmentPairsUsingWorkspaceAndBetaWithoutChangingClaudeListing()
    {
        await using var host = await FixtureHost.StartAsync(r => r.Path switch
        {
            "/v1/agents?limit=100" => FixtureHost.Json("""{"data":[{"id":"agent_test","name":"Test","created_at":"2026-04-01T00:00:00Z"}],"next_page":"a/b +"}"""),
            "/v1/agents?limit=100&page=a%2Fb%20%2B" => FixtureHost.Json("""{"data":[{"id":"agent_archived","archived_at":"2026-05-01T00:00:00Z"}]}"""),
            "/v1/environments?limit=100" => FixtureHost.Json("""{"data":[{"id":"env_main","name":"Environment","created_at":"2026-04-02T00:00:00Z"}]}"""),
            _ => FixtureHost.Reply(r)
        });
        host.Client.DefaultRequestHeaders.Add("x-anthropic-key", "fixture-key");
        host.Client.DefaultRequestHeaders.Add("anthropic-workspace-id", "wrkspc_test");
        host.Client.DefaultRequestHeaders.Add("anthropic-beta", "extra-beta");
        var body = await host.Client.GetFromJsonAsync<JsonNode>("/v1/models");
        var models = body!["data"]!.AsArray();
        var agent = Assert.Single(models, x => (string?)x!["id"] == Model)!;
        Assert.Equal("Test @ Environment", (string?)agent["name"]);
        Assert.Equal("agent", (string?)agent["tags"]![0]);
        Assert.Contains(agent["tags"]!.AsArray(), tag => (string?)tag == "steering");
        Assert.Contains(models, x => (string?)x!["id"] == "anthropic/vendor/Model");
        Assert.DoesNotContain(models, x => ((string?)x!["id"])?.Contains("archived") == true);
        foreach (var r in host.Requests.Where(r => r.Path.StartsWith("/v1/agents") || r.Path.StartsWith("/v1/environments")))
        {
            Assert.Equal("fixture-key", r.Headers["x-api-key"]);
            Assert.Equal("wrkspc_test", r.Headers["anthropic-workspace-id"]);
            Assert.Equal("extra-beta,managed-agents-2026-04-01", r.Headers["anthropic-beta"]);
        }
    }

    [Fact]
    public async Task Running_session_accepts_user_message_and_interrupt_without_another_subscription()
    {
        var fixture = new ManagedFixture();
        await using var host = await FixtureHost.StartAsync(r => r.Path == SessionResource
            ? FixtureHost.Json("""{"id":"sesn_test","status":"running"}""") : fixture.Reply(r), configure: services => services.AddStreaikReferences());
        host.Client.DefaultRequestHeaders.Add("x-anthropic-key", "fixture-key");
        const string route = "/v1/messages";
        var start = await PostAsync(host, route, Request(route, false, [User(route, "start")]), false);
        var request = Request(route, false, []);
        request[Options] = new JsonObject { ["session_reference"] = FindHandoff(route, false, start)["output"]!["session_reference"]!.DeepClone() };
        foreach (var cancel in new[] { false, true })
        {
            var input = new JsonObject { ["submission_id"] = Guid.NewGuid().ToString() };
            if (cancel) input["cancel"] = true;
            else input["text"] = "Use the revised numbers";
            request[Options]!["session_input"] = input;
            using var response = await host.Client.PostAsJsonAsync(route, request);
            response.EnsureSuccessStatusCode();
            Assert.True((bool)(await response.Content.ReadFromJsonAsync<JsonNode>())!["accepted"]!);
        }
        Assert.Single(host.Requests, r => r.Path == Session + "/stream");
        var events = host.Requests.Where(r => r.Path == Session && r.Method == "POST").Skip(1)
            .Select(r => Assert.Single(r.Body!["events"]!.AsArray())!).ToArray();
        Assert.Equal(new[] { "user.message", "user.interrupt" }, events.Select(e => (string?)e["type"]));
        Assert.Equal("Use the revised numbers", (string?)events[0]["content"]![0]!["text"]);
    }

    [Fact]
    public async Task BetaDiscoveryFailureDoesNotHideClaudeModels()
    {
        await using var host = await FixtureHost.StartAsync(r => r.Path.StartsWith("/v1/agents")
            ? FixtureHost.Json("{}", HttpStatusCode.Forbidden) : FixtureHost.Reply(r));
        host.Client.DefaultRequestHeaders.Add("x-anthropic-key", "fixture-key");
        var body = await host.Client.GetFromJsonAsync<JsonNode>("/v1/models");
        Assert.Contains(body!["data"]!.AsArray(), x => (string?)x!["id"] == "anthropic/vendor/Model");
    }

    [Theory]
    [InlineData("/api/chat", true)]
    [InlineData("/v1/chat/completions", false)]
    [InlineData("/v1/chat/completions", true)]
    [InlineData("/v1/messages", false)]
    [InlineData("/v1/messages", true)]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/responses", true)]
    public async Task SessionToolAndCustomToolRoundTripWithoutResendingHistory(string route, bool stream)
    {
        var fixture = new ManagedFixture(pricing: true);
        await using var host = await StartAsync(fixture);
        var first = Request(route, stream, [User(route, "first")]);
        first["tools"] = ClientTools(route);
        var firstParts = await PostAsync(host, route, first, stream);
        var activity = FindHandoff(route, stream, firstParts);
        Assert.Equal("sesn_test", (string?)activity["output"]!["session_id"]);
        Assert.Equal("passthrough", (string?)activity["output"]!["session"]!["metadata"]!["arbitrary"]);
        Assert.Equal(0, (int?)activity["output"]!["session"]!["usage"]!["input_tokens"]);
        AssertCost(route, stream, firstParts, 0.125m); // The final snapshot wins over the older streamed total.
        Assert.Equal(400, (int?)FinishMetadata(route, stream, firstParts)["anthropic"]!["session_usage"]!["usage"]!["input_tokens"]);
        Assert.Contains(firstParts, p => p.ToJsonString().Contains("sevt_client"));
        Assert.Contains(firstParts, p => p.ToJsonString().Contains("tool-calls") || p.ToJsonString().Contains("tool_calls")
            || p.ToJsonString().Contains("tool_use") || p.ToJsonString().Contains("function_call"));
        var custom = Request(route, stream, [User(route, "first"), .. Replay(route, activity, withToolResult: true)]);
        var next = await PostAsync(host, route, custom, stream);
        Assert.Contains(next, p => p.ToJsonString().Contains("continuation works"));
        Assert.DoesNotContain(next, p => p.ToJsonString().Contains(SessionTool));
        AssertCost(route, stream, next, 0.0775m); // The snapshot GET fails; use (20.25 - 12.5) cents from the stream.
        var resumed = await PostAsync(host, route, Request(route, stream, [User(route, "first"), .. Replay(route, activity), User(route, "new prompt")]), stream);
        AssertCost(route, stream, resumed, null); // No reliable baseline; do not charge the streamed session total.

        var creation = Assert.Single(host.Requests, r => r.Path == "/v1/sessions");
        var tools = creation.Body!["agent"]!["tools"]!.AsArray();
        Assert.Equal(3, (int?)creation.Body["agent"]!["version"]);
        Assert.Equal("agent_toolset_20260401", (string?)tools[0]!["type"]);
        Assert.Equal("always_ask", (string?)tools[0]!["default_config"]!["permission_policy"]!["type"]);
        Assert.Equal("custom", (string?)tools[1]!["type"]);
        Assert.Equal("look_up_order", (string?)tools[1]!["name"]);

        var sent = host.Requests.Where(r => r.Path == Session && r.Method == "POST").ToList();
        Assert.Equal(3, sent.Count);
        Assert.Equal("first", (string?)Assert.Single(sent[0].Body!["events"]!.AsArray())!["content"]![0]!["text"]);
        var toolResult = Assert.Single(sent[1].Body!["events"]!.AsArray())!;
        Assert.Equal("sevt_client", (string?)toolResult["custom_tool_use_id"]);
        Assert.Equal("user.custom_tool_result", (string?)toolResult["type"]);
        Assert.Equal("result", (string?)toolResult["content"]![0]!["text"]);
        Assert.Equal("new prompt", (string?)Assert.Single(sent[2].Body!["events"]!.AsArray())!["content"]![0]!["text"]);
        Assert.All(host.Requests, r => Assert.Contains(r.Method, new[] { "GET", "POST" }));
        Assert.Equal(new[] { "POST", "GET", "GET", "POST", "GET", "GET", "POST" },
            host.Requests.Where(r => r.Path == SessionResource || r.Path == Session && r.Method == "POST").Select(r => r.Method));
        Assert.All(host.Requests.Where(r => r.Path == SessionResource), r =>
        {
            Assert.Equal("fixture-key", r.Headers["x-api-key"]);
            Assert.Equal("wrkspc_test", r.Headers["anthropic-workspace-id"]);
            Assert.Equal("managed-agents-2026-04-01", r.Headers["anthropic-beta"]);
        });
    }

    [Fact]
    public async Task InterruptedStreamRecoversFromCurrentEventBoundaryWithoutRepostingOrRepeatingText()
    {
        var fixture = new ManagedFixture(recover: true);
        await using var host = await StartAsync(fixture);
        var chunks = await PostAsync(host, "/api/chat", Request("/api/chat", true, [User("/api/chat", "first")]), true);
        Assert.Single(chunks, p => (string?)p["type"] == "text-delta" && (string?)p["delta"] == "live text");
        Assert.Single(chunks, p => (string?)p["type"] == "text-delta" && (string?)p["delta"] == "recovered text");
        Assert.DoesNotContain(chunks, p => p.ToJsonString().Contains("old text"));
        Assert.Single(host.Requests, r => r.Path == Session && r.Method == "POST");
        Assert.Single(host.Requests, r => r.Path.StartsWith(Session + "?order=asc"));
    }

    [Fact]
    public async Task ServerToolRemainsProviderExecutedAndRequiresExplicitConfirmation()
    {
        var fixture = new ManagedFixture(serverTool: true);
        await using var host = await StartAsync(fixture);
        const string route = "/api/chat";
        var first = await PostAsync(host, route, Request(route, true, [User(route, "first")]), true);
        var tool = Assert.Single(first, p => (string?)p["toolName"] == "read");
        Assert.True((bool?)tool["providerExecuted"]);
        Assert.Equal("ask", (string?)tool["providerMetadata"]!["anthropic"]!["event"]!["evaluated_permission"]);
        Assert.DoesNotContain(first, p => (string?)p["type"] == "tool-approval-request");
        var finish = Assert.Single(first, p => (string?)p["type"] == "finish")["messageMetadata"]!;
        Assert.Equal("sevt_read", (string?)finish["providerMetadata"]!["anthropic"]!["terminal_event"]!["stop_reason"]!["event_ids"]![0]);
        Assert.Equal(7, (int?)finish["usage"]!["promptTokens"]);
        Assert.Equal(400, (int?)finish["providerMetadata"]!["anthropic"]!["session_usage"]!["usage"]!["input_tokens"]);
        Assert.Single(host.Requests, r => r.Path == Session);

        var activity = FindHandoff(route, true, first);
        var followup = Request(route, true, []);
        followup["providerMetadata"] = new JsonObject { ["anthropic"] = new JsonObject { ["managed_agents"] = new JsonObject
        {
            ["session_reference"] = activity["output"]!["session_reference"]!.DeepClone(),
            ["tool_confirmations"] = JsonNode.Parse("""[{"tool_use_id":"sevt_read","result":"deny","deny_message":"Not needed"}]""")
        } } };
        await PostAsync(host, route, followup, true);
        var result = host.Requests.Last(r => r.Path == Session).Body!["events"]![0]!;
        Assert.Equal("user.tool_confirmation", (string?)result["type"]);
        Assert.Equal("deny", (string?)result["result"]);
        Assert.Equal("Not needed", (string?)result["deny_message"]);
    }

    [Theory]
    [InlineData("key")]
    [InlineData("target")]
    [InlineData("workspace")]
    [InlineData("tampered")]
    public async Task RejectsReferenceOutsideOriginalBindingBeforeContactingAnthropic(string change)
    {
        var fixture = new ManagedFixture();
        await using var host = await StartAsync(fixture);
        const string route = "/v1/messages";
        var first = await PostAsync(host, route, Request(route, false, [User(route, "first")]), false);
        var output = FindHandoff(route, false, first)["output"]!;
        var token = (string)output["session_reference"]!;
        var request = Request(route, false, [User(route, "next")]);
        request[Options] = new JsonObject { ["session_reference"] = change == "tampered" ? "invalid" : token };
        if (change == "key") { host.Client.DefaultRequestHeaders.Remove("x-anthropic-key"); host.Client.DefaultRequestHeaders.Add("x-anthropic-key", "other-key"); }
        if (change == "target") request["model"] = Model.Replace("env_main", "env_other");
        if (change == "workspace") { host.Client.DefaultRequestHeaders.Remove("anthropic-workspace-id"); host.Client.DefaultRequestHeaders.Add("anthropic-workspace-id", "wrkspc_other"); }
        var count = host.Requests.Count;
        using var response = await host.Client.PostAsJsonAsync(route, request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(count, host.Requests.Count);
    }

    private static async Task<FixtureHost> StartAsync(ManagedFixture fixture)
    {
        var host = await FixtureHost.StartAsync(fixture.Reply, configure: services => services.AddStreaikReferences());
        host.Client.DefaultRequestHeaders.Add("x-anthropic-key", "fixture-key");
        host.Client.DefaultRequestHeaders.Add("anthropic-workspace-id", "wrkspc_test");
        return host;
    }

    private static JsonObject Request(string route, bool stream, JsonNode[] items) => new()
    {
        ["model"] = Model, ["stream"] = stream,
        [route == "/v1/responses" ? "input" : "messages"] = new JsonArray(items),
        ["max_tokens"] = 200
    };

    private static JsonNode User(string route, string text) => route == "/api/chat"
        ? new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) }
        : new JsonObject { ["role"] = "user", ["content"] = text };

    private static JsonArray ClientTools(string route)
    {
        var tool = new JsonObject { ["name"] = "look_up_order", ["description"] = "Look up the order", [route switch
            { "/api/chat" => "inputSchema", "/v1/messages" => "input_schema", _ => "parameters" }] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() } };
        if (route == "/v1/chat/completions") tool = new JsonObject { ["type"] = "function", ["function"] = tool };
        if (route == "/v1/responses") tool["type"] = "function";
        return new JsonArray(tool);
    }

    private static JsonNode[] Replay(string route, JsonNode activity, bool withToolResult = false)
    {
        var item = activity.DeepClone();
        return route switch
        {
            "/api/chat" => [new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = withToolResult
                ? new JsonArray(item, JsonNode.Parse("""{"type":"dynamic-tool","toolName":"look_up_order","toolCallId":"sevt_client","state":"output-available","input":{},"output":"result"}"""))
                : new JsonArray(item) }],
            "/v1/responses" => withToolResult ? [item, JsonNode.Parse("""{"type":"function_call_output","call_id":"sevt_client","output":"result"}""")!] : [item],
            "/v1/messages" => withToolResult ? [new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray(item) },
                JsonNode.Parse("""{"role":"user","content":[{"type":"tool_result","tool_use_id":"sevt_client","content":"result"}]}""")!]
                : [new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray(item) }],
            _ => withToolResult ? [new JsonObject { ["role"] = "assistant", [Tools] = new JsonArray(item) },
                JsonNode.Parse("""{"role":"tool","tool_call_id":"sevt_client","content":"result"}""")!]
                : [new JsonObject { ["role"] = "assistant", [Tools] = new JsonArray(item) }]
        };
    }

    private static JsonNode FindHandoff(string route, bool stream, JsonNode[] parts)
    {
        if (route == "/api/chat")
        {
            var invocation = Assert.Single(parts, p => (string?)p["toolName"] == SessionTool);
            var result = Assert.Single(parts, p => (string?)p["type"] == "tool-output-available" && (string?)p["toolCallId"] == (string?)invocation["toolCallId"]);
            return new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = SessionTool, ["toolCallId"] = (string?)invocation["toolCallId"],
                ["state"] = "output-available", ["input"] = invocation["input"]!.DeepClone(), ["output"] = result["output"]!.DeepClone(), ["providerExecuted"] = true };
        }
        IEnumerable<JsonNode?> items = (route, stream) switch
        {
            ("/v1/messages", true) => parts.Select(p => p["content_block"]),
            ("/v1/messages", false) => parts.Single()["content"]!.AsArray(),
            ("/v1/responses", true) => parts.Where(p => (string?)p["type"] == "response.output_item.done").Select(p => p["item"]),
            ("/v1/responses", false) => parts.Single()["output"]!.AsArray(),
            (_, true) => parts.SelectMany(p => p["choices"]?[0]?["delta"]?[Tools]?.AsArray().AsEnumerable() ?? []),
            _ => parts.Single()["choices"]![0]!["message"]![Tools]!.AsArray()
        };
        return Assert.Single(items, i => (string?)i?["type"] == Item && (string?)i?["name"] == SessionTool)!;
    }

    private static async Task<JsonNode[]> PostAsync(FixtureHost host, string route, JsonObject request, bool stream)
    {
        using var response = await host.Client.PostAsJsonAsync(route, request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode} {text}");
        return stream ? text.Split('\n').Where(s => s.StartsWith("data: {")).Select(s => JsonNode.Parse(s[6..])!).ToArray() : [JsonNode.Parse(text)!];
    }

    private static JsonNode FinishMetadata(string route, bool stream, JsonNode[] parts) => (route, stream) switch
    {
        ("/api/chat", _) => Assert.Single(parts, p => (string?)p["type"] == "finish")["messageMetadata"]!["providerMetadata"]!,
        ("/v1/responses", true) => parts[^1]["response"]!["metadata"]!,
        _ => parts[^1]["metadata"]!
    };

    private static void AssertCost(string route, bool stream, JsonNode[] parts, decimal? expected)
    {
        var gateway = FinishMetadata(route, stream, parts)["gateway"];
        if (expected is { } amount)
        {
            var cost = gateway!["cost"]!;
            Assert.Equal(JsonValueKind.Number, cost.GetValueKind());
            Assert.Equal(amount, cost.GetValue<decimal>());
            if (route != "/api/chat") Assert.Single(gateway.AsObject());
        }
        else Assert.Null(gateway?["cost"]);

        Assert.DoesNotContain(parts, p => p.ToJsonString().Contains("\"list_cost\""));
        Assert.DoesNotContain(parts, p => p.ToJsonString().Contains("\"currency\""));
    }

    private sealed class ManagedFixture(bool recover = false, bool serverTool = false, bool pricing = false)
    {
        private int runs;
        private const string Idle = """{"type":"session.status_idle","id":"idle","stop_reason":{"type":"end_turn"}}""";
        private const string Live = """{"type":"agent.message","id":"live","content":[{"type":"text","text":"live text"}]}""";
        private const string Recovered = """{"type":"agent.message","id":"recovered","content":[{"type":"text","text":"recovered text"}]}""";
        public HttpResponseMessage Reply(FixtureHost.UpstreamRequest request) => request.Path switch
        {
            "/v1/agents/agent_test" => FixtureHost.Json("""{"id":"agent_test","version":3,"tools":[{"type":"agent_toolset_20260401","configs":[],"default_config":{"enabled":true,"permission_policy":{"type":"always_ask"}}}]}"""),
            "/v1/sessions" when pricing => FixtureHost.Json("""{"id":"sesn_test","metadata":{"arbitrary":"passthrough"},"usage":{"input_tokens":0,"list_cost":{"currency":"USD","amount":0}}}"""),
            "/v1/sessions" => FixtureHost.Json("""{"id":"sesn_test","metadata":{"arbitrary":"passthrough"}}"""),
            SessionResource when pricing && runs == 1 => FixtureHost.Json("""{"id":"sesn_test","usage":{"list_cost":{"currency":"USD","amount":"12.5"}}}"""),
            SessionResource when pricing => FixtureHost.Json("{}", HttpStatusCode.ServiceUnavailable),
            SessionResource => FixtureHost.Json("""{"id":"sesn_test"}"""),
            Session + "/stream" => Stream(Interlocked.Increment(ref runs)),
            Session when request.Method == "POST" => FixtureHost.Json($$"""{"data":[{"id":"input_{{runs}}"}]}"""),
            Session + "?order=asc&limit=100" when recover => FixtureHost.Json($$"""{"data":[{"type":"agent.message","id":"old","content":[{"type":"text","text":"old text"}]},{{Marker(1)}},{{Live}},{{Recovered}},{{Idle}}]}"""),
            _ => FixtureHost.Reply(request)
        };
        private HttpResponseMessage Stream(int round) => recover ? FixtureHost.Sse(Idle, Marker(round), Live)
            : round == 1 && serverTool ? FixtureHost.Sse(Idle, Marker(round),
                """{"type":"agent.tool_use","id":"sevt_read","name":"read","input":{"path":"notes.txt"},"evaluated_permission":"ask"}""",
                """{"type":"span.model_request_end","id":"usage_turn","model_usage":{"input_tokens":5,"output_tokens":1,"cache_read_input_tokens":2}}""",
                """{"type":"session.usage","id":"usage_total","usage":{"input_tokens":400,"output_tokens":300}}""",
                """{"type":"session.status_idle","id":"waiting","stop_reason":{"type":"requires_action","event_ids":["sevt_read"]}}""")
            : round == 1 ? FixtureHost.Sse(Idle, Marker(round),
                """{"type":"agent.custom_tool_use","id":"sevt_client","name":"look_up_order","input":{"number":123}}""",
                SessionUsage(11m),
                """{"type":"session.status_idle","id":"waiting","stop_reason":{"type":"requires_action","event_ids":["sevt_client"]}}""")
            : FixtureHost.Sse(Idle, Marker(round), """{"type":"agent.message","id":"answer","content":[{"type":"text","text":"continuation works"}]}""",
                SessionUsage(round == 2 ? 20.25m : 50m), Idle);
        private static string SessionUsage(decimal amount) => JsonSerializer.Serialize(new
        {
            type = "session.usage", id = "usage_total", usage = new { input_tokens = 400, list_cost = new { currency = "USD", amount } }
        });
        private static string Marker(int n) => $$"""{"type":"user.message","id":"input_{{n}}"}""";
    }
}
