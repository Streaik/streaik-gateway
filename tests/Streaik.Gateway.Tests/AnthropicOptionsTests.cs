using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Streaik.Agents;
using Streaik.Agents.Json;

namespace Streaik.Gateway.Tests;

public sealed class AnthropicOptionsTests
{
    private const string Chat = "/api/chat";
    private static readonly (string, string) Key = ("X-Anthropic-Key", "fixture-key");

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(false, 512)]
    public async Task Bundled_agent_reaches_native_Messages_with_its_configured_options(bool stream, int? overrideLimit)
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path != "/v1/messages" ? FixtureHost.Reply(request)
            : request.Stream ? FixtureHost.Sse(FixtureHost.MessageStart,
                """{"type":"content_block_start","index":0,"content_block":{"type":"server_tool_use","name":"web_search","id":"srvtoolu_test","input":{}}}""",
                """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"query\":"}}""",
                """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"\"test\"}"}}""",
                """{"type":"content_block_stop","index":0}""",
                """{"type":"content_block_start","index":1,"content_block":{"type":"web_search_tool_result","tool_use_id":"srvtoolu_test","content":[]}}""",
                """{"type":"content_block_stop","index":1}""",
                """{"type":"content_block_start","index":2,"content_block":{"type":"text","text":"from Anthropic"}}""",
                """{"type":"content_block_stop","index":2}""", FixtureHost.MessageDelta, FixtureHost.MessageStop)
            : FixtureHost.Json("""
                {"type":"message","id":"msg_1","model":"claude-sonnet-5-5","role":"assistant","content":[
                  {"type":"server_tool_use","name":"web_search","id":"srvtoolu_test","input":{"query":"test"}},
                  {"type":"web_search_tool_result","tool_use_id":"srvtoolu_test","content":[]},
                  {"type":"text","text":"from Anthropic"}],"stop_reason":"end_turn","usage":{"input_tokens":6,"output_tokens":3}}
                """));
        var definition = (await new JsonAgentSource().GetAgentsAsync()).Single(agent => agent.Name == "AnthropicAgent");
        var runtime = new AgentRuntime(host.Client);
        ChatMessage[] input = [new(ChatRole.User, "test")];
        var headers = new Dictionary<string, string> { [Key.Item1] = Key.Item2 };
        var options = new ChatOptions { MaxOutputTokens = overrideLimit };
        if (stream)
        {
            var text = new System.Text.StringBuilder();
            await foreach (var update in runtime.StreamAsync(definition, input, headers, options)) text.Append(update.Text);
            Assert.Equal("from Anthropic", text.ToString());
        }
        else Assert.Equal("from Anthropic", (await runtime.RunAsync(definition, input, headers, options)).Text);

        var sent = Assert.Single(host.Requests, request => request.Path == "/v1/messages");
        var body = sent.Body!.AsObject();
        var configured = definition.Model!.ProviderMetadata!;
        Assert.Equal(overrideLimit ?? 128000, (int?)body["max_tokens"]);
        Assert.Equal("claude-sonnet-5-5", (string?)body["model"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal(definition.Model.ProviderHeaders!["anthropic-version"], sent.Headers["anthropic-version"]);
        Assert.Contains("advisor-tool-2026-03-01", sent.Headers["anthropic-beta"]);
        foreach (var field in new[] { "tools", "thinking", "output_config", "container" })
            Assert.True(JsonElement.DeepEquals(configured[field], JsonSerializer.SerializeToElement(body[field])), field);
        Assert.False(body.ContainsKey("anthropic"));
        Assert.False(body.ContainsKey("max_output_tokens"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bundled_agent_respects_caller_tool_policy(bool disableTools)
    {
        await using var host = await FixtureHost.StartAsync();
        var definition = (await new JsonAgentSource().GetAgentsAsync()).Single(agent => agent.Name == "AnthropicAgent");
        var runtime = new AgentRuntime(host.Client);
        var options = new ChatOptions
        {
            Tools = [AIFunctionFactory.Create(() => "local search", "web_search")],
            ToolMode = disableTools ? ChatToolMode.None : ChatToolMode.Auto,
            AllowMultipleToolCalls = false
        };
        await runtime.RunAsync(definition, [new(ChatRole.User, "test")], new Dictionary<string, string> { [Key.Item1] = Key.Item2 }, options);

        var body = Assert.Single(host.Requests, request => request.Path == "/v1/messages").Body!.AsObject();
        if (disableTools)
        {
            Assert.False(body.ContainsKey("tools"));
            Assert.False(body.ContainsKey("tool_choice"));
            Assert.False(body.ContainsKey("container"));
        }
        else
        {
            var tools = body["tools"]!.AsArray();
            var search = Assert.Single(tools, tool => (string?)tool?["name"] == "web_search")!;
            Assert.NotNull(search["input_schema"]);
            Assert.Null(search["type"]);
            Assert.Contains(tools, tool => (string?)tool?["type"] == "web_fetch_20260318");
            Assert.True((bool?)body["tool_choice"]?["disable_parallel_tool_use"]);
        }
        Assert.Equal("adaptive", (string?)body["thinking"]?["type"]);
    }

    [Theory]
    [InlineData("anthropic/test", "/v1/messages", "tools", """[{"name":"fake","type":"custom"}]""")]
    [InlineData("anthropic/test", "/v1/messages", "previous_response_id", "\"not-supported\"")]
    [InlineData("anthropic/test", "/v1/messages", "mcp_servers", "[]")]
    [InlineData("openai/test", "/v1/messages", "container", "{}")]
    [InlineData("openai/test", "/v1/chat/completions", "tools", """[{"name":"web_search","type":"web_search_20260318"}]""")]
    public async Task Native_agent_rejects_unsupported_options_before_sending(string model, string transport, string name, string value)
    {
        await using var host = await FixtureHost.StartAsync();
        var definition = new Agent
        {
            Name = "UnsupportedOptions",
            Transport = transport,
            Model = new AgentModel { Id = model, ProviderMetadata = new() { [name] = JsonSerializer.Deserialize<JsonElement>(value) } }
        };
        var runtime = new AgentRuntime(host.Client);
        var error = await Assert.ThrowsAsync<AgentRequestException>(() => runtime.RunAsync(definition, [new(ChatRole.User, "test")]));
        Assert.Equal("unsupported_transport_feature", error.Code);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Responses_native_tools_cannot_replace_caller_tools_or_override_tool_policy()
    {
        await using var host = await FixtureHost.StartAsync();
        var request = GatewayTests.Request("/v1/responses", "anthropic/test", false);
        request["tools"] = JsonNode.Parse("""[{"type":"function","name":"web_search","parameters":{"type":"object"}}]""");
        request["anthropic"] = JsonNode.Parse("""{"tools":[{"type":"web_search_20260318","name":"web_search"},{"type":"web_fetch_20260318","name":"web_fetch"}]}""");
        using var merged = await host.PostAsync("/v1/responses", request.ToJsonString(), Key, GatewayTests.AnthropicVersion);
        await GatewayTests.Success(merged);
        var tools = Assert.Single(host.Requests).Body!["tools"]!.AsArray();
        Assert.Equal(2, tools.Count);
        Assert.NotNull(tools[0]!["input_schema"]);
        Assert.Equal("web_fetch", (string?)tools[1]!["name"]);

        request["tool_choice"] = "none";
        using var disabled = await host.PostAsync("/v1/responses", request.ToJsonString(), Key, GatewayTests.AnthropicVersion);
        await GatewayTests.Success(disabled);
        Assert.Null(host.Requests.Last().Body!["tools"]);

        request["anthropic"]!["model"] = "not-the-selected-model";
        using var rejected = await host.PostAsync("/v1/responses", request.ToJsonString(), Key, GatewayTests.AnthropicVersion);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData("/v1/messages", "max_tokens", false)]
    [InlineData("/v1/messages", "max_tokens", true)]
    [InlineData("/v1/responses", "max_output_tokens", false)]
    [InlineData("/v1/responses", "max_output_tokens", true)]
    [InlineData("/v1/chat/completions", "max_completion_tokens", false)]
    [InlineData("/v1/chat/completions", "max_completion_tokens", true)]
    [InlineData(Chat, "maxOutputTokens", true)]
    public async Task Missing_required_inputs_are_rejected_without_upstream_requests(string route, string tokenKey, bool stream)
    {
        await using var host = await FixtureHost.StartAsync();
        var request = GatewayTests.Request(route, "anthropic/test", stream);
        using var noVersion = await host.PostAsync(route, request.ToJsonString(), Key);
        Assert.Equal(HttpStatusCode.BadRequest, noVersion.StatusCode);
        Assert.Contains("anthropic-version", await noVersion.Content.ReadAsStringAsync());

        request.Remove(tokenKey);
        using var noTokens = await host.PostAsync(route, request.ToJsonString(), Key, GatewayTests.AnthropicVersion);
        Assert.Equal(HttpStatusCode.BadRequest, noTokens.StatusCode);
        request[tokenKey] = 0;
        using var zero = await host.PostAsync(route, request.ToJsonString(), Key, GatewayTests.AnthropicVersion);
        Assert.Equal(HttpStatusCode.BadRequest, zero.StatusCode);
        Assert.Contains("max_tokens", await zero.Content.ReadAsStringAsync());
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Selected_native_options_are_forwarded_verbatim_except_for_routing_and_tool_policy()
    {
        await using var host = await FixtureHost.StartAsync();
        var request = GatewayTests.Request(Chat, "anthropic/test", true);
        request.Remove("maxOutputTokens");
        var native = JsonNode.Parse("""
            {"max_tokens":128000,"cache_control":{"type":"ephemeral","ttl":"1h"},
             "output_config":{"task_budget":{"type":"tokens","total":5000},"format":null},
             "thinking":{"type":"adaptive","block_binding":{"prefix_mismatch_behavior":"drop_block"}},
             "container":{"id":"container_1","skills":[{"type":"anthropic","skill_id":"pdf","version":"latest"}]},
             "context_management":{"edits":[{"type":"clear_tool_uses_20250919","clear_tool_inputs":false}]},
             "budget":{"type":"limit","max_list_cost":{"amount":"125","currency":"USD"}},
             "future_option":{"values":[null,0,false,{}]}, "model":"ignored", "stream":false, "messages":[], "metadata":null,
             "anthropic-version":"not-a-header", "headers":{"x-api-key":"not-a-key"},
             "tools":[{"name":"web_fetch","type":"web_fetch_20260318","max_uses":2,"future_field":null}]}
            """)!.AsObject();
        request["tools"] = JsonNode.Parse("""[{"name":"client_tool","inputSchema":{"type":"object"}}]""");
        request["reasoning"] = "medium";
        request["providerMetadata"] = new JsonObject { ["anthropic"] = native, ["openai"] = new JsonObject { ["unselected"] = true } };
        using var response = await host.PostAsync(Chat, request.ToJsonString(), Key, GatewayTests.AnthropicVersion, ("anthropic-beta", "example-beta"));
        await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("2026-10-21", sent.Headers["anthropic-version"]);
        Assert.Equal("example-beta", sent.Headers["anthropic-beta"]);
        using var wire = JsonDocument.Parse(sent.RawBody!);
        Assert.All(wire.RootElement.EnumerateObject().GroupBy(property => property.Name, StringComparer.Ordinal), group => Assert.Single(group));
        Assert.Equal(JsonValueKind.Null, wire.RootElement.GetProperty("metadata").ValueKind);
        var body = sent.Body!.AsObject();
        foreach (var field in new[] { "max_tokens", "cache_control", "output_config", "thinking", "container", "context_management", "budget", "future_option" })
            Assert.True(JsonNode.DeepEquals(native[field], body[field]), field);
        Assert.Equal("test", (string?)body["model"]);
        Assert.True((bool?)body["stream"]);
        Assert.Single(body["messages"]!.AsArray());
        Assert.Equal("client_tool", (string?)body["tools"]![0]!["name"]);
        Assert.True(JsonNode.DeepEquals(native["tools"]![0], body["tools"]![1]));
        foreach (var field in new[] { "providerMetadata", "anthropic", "openai", "headers", "anthropic-version" })
            Assert.False(body.ContainsKey(field));

        request["toolChoice"] = "none";
        using var noTools = await host.PostAsync(Chat, request.ToJsonString(), Key, GatewayTests.AnthropicVersion);
        await GatewayTests.Success(noTools);
        Assert.Null(host.Requests.Last().Body!["tools"]);
    }
}
