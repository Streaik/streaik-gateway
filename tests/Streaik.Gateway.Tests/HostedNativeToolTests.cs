using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Tools;
using Streaik.Vercel.Security;

namespace Streaik.Gateway.Tests;

public sealed class HostedNativeToolTests
{
    private const string Chat = "/v1/chat/completions";
    private const string GroqChat = "/openai/v1/chat/completions";
    private const string Messages = "/v1/messages";
    private const string Responses = "/v1/responses";
    private const string Endpoint = "https://inventory.example.test/mcp";
    private static readonly (string, string)[] Headers =
        [("X-OpenAI-Key", "openai-fixture"), ("X-Anthropic-Key", "anthropic-fixture"), ("Anthropic-Version", "2023-06-01"), ("X-Groq-Key", "groq-fixture")];

    [Theory]
    [InlineData(Chat, "openai/test", null)]
    [InlineData(Chat, "openai/test", true)]
    [InlineData(Messages, "anthropic/test", null)]
    [InlineData(Messages, "anthropic/test", true)]
    public async Task Date_time_is_a_standalone_gateway_tool(string path, string model, bool? defer)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            var history = request.Body!["messages"]!.ToJsonString();
            if (history.Contains("internal-call", StringComparison.Ordinal))
            {
                Assert.Contains("utcNow", history);
                Assert.DoesNotContain("localNow", history);
                return FixtureHost.Reply(request);
            }
            var tool = Assert.Single(request.Body["tools"]!.AsArray())!;
            var declaration = path == Chat ? tool["function"]! : tool;
            Assert.Equal(HostedToolTurn.CurrentDateTime, (string?)declaration["name"]);
            Assert.Equal(defer, (bool?)declaration["defer_loading"]);
            Assert.DoesNotContain("\"date_time\"", tool.ToJsonString());
            return HostedCall(request, HostedToolTurn.CurrentDateTime);
        }, services => services.AddStreaikHostedTools());
        var options = new JsonObject { ["require_approval"] = "always" };
        if (defer is { } value) options["defer_loading"] = value;
        var turn = Turn(path, model, false, null,
            Tool(path, "date_time", new JsonObject { ["type"] = "object", ["date_time"] = options }));
        using var response = await host.PostAsync(path, turn.ToJsonString(), Headers);
        Assert.Contains("hello", await GatewayTests.Success(response));
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData(Chat, "openai/test", Chat, false)]
    [InlineData(Chat, "openai/test", Chat, true)]
    [InlineData(Messages, "anthropic/test", Messages, false)]
    [InlineData(Messages, "anthropic/test", Messages, true)]
    [InlineData(Chat, "anthropic/test", Messages, false)]
    [InlineData(Chat, "anthropic/test", Messages, true)]
    [InlineData(Messages, "openai/test", Responses, false)]
    [InlineData(Messages, "openai/test", Responses, true)]
    [InlineData(Messages, "groq/test", GroqChat, false)]
    [InlineData(Messages, "groq/test", GroqChat, true)]
    public async Task Hosted_call_stays_internal_and_preserves_client_tool_and_native_framing(string path, string model, string upstream, bool stream)
    {
        var invocations = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(upstream, request.Path);
            if (request.Path == GroqChat) request = request with { Path = Chat };
            var tools = request.Body!["tools"]!.AsArray();
            var definitions = tools.Select(tool => request.Path == Chat ? tool!["function"]! : tool!).ToArray();
            var hosted = Assert.Single(definitions, tool => ((string?)tool["name"]) == "lookup");
            Assert.Contains(definitions, definition => (string?)definition["name"] == "mcp");
            Assert.Contains(definitions, definition => (string?)definition["name"] == "client_tool_search");
            Assert.Contains(definitions, definition => (string?)definition["name"] == "search_resources");
            Assert.DoesNotContain("private-mcp-token", tools.ToJsonString());
            Assert.DoesNotContain(Endpoint, tools.ToJsonString());
            var history = request.Body[request.Path == Responses ? "input" : "messages"]!.AsArray().ToJsonString();
            var choice = (string?)(request.Path == Messages ? request.Body["tool_choice"]!["type"] : request.Body["tool_choice"]);
            if (history.Contains("Found", StringComparison.Ordinal))
            {
                Assert.Equal("auto", choice);
                Assert.Contains("internal-call", history);
                if (upstream == Messages) Assert.Contains("signed-reasoning", history);
                if (request.Path == Chat) Assert.Contains("reasoning_content", history);
                return FixtureHost.Reply(request);
            }
            Assert.Equal(request.Path == Messages ? "any" : "required", choice);
            Assert.DoesNotContain("internal-call", history);
            return HostedCall(request, (string)hosted["name"]!);
        }, services => EnableMcp(services, () => Interlocked.Increment(ref invocations)), compatibleChat: true);
        var turn = Turn(path, model, stream, Mcp("never"), Tool(path, "mcp", new JsonObject { ["type"] = "object" }),
            Tool(path, "tool_search", new JsonObject { ["type"] = "object", ["tool_search"] = new JsonObject() }),
            Tool(path, "resource_search", new JsonObject { ["type"] = "object", ["resource_search"] = new JsonObject() }),
            Tool(path, "resource_read", new JsonObject { ["type"] = "object", ["resource_read"] = new JsonObject() }));
        turn["tool_choice"] = path == Chat ? JsonValue.Create("required") : new JsonObject { ["type"] = "any" };
        using var response = await host.PostAsync(path, turn.ToJsonString(), Headers);
        var wire = await GatewayTests.Success(response);
        Assert.Equal(1, invocations);
        Assert.Equal(2, host.Requests.Count);
        Assert.Contains("hello", wire);
        Assert.DoesNotContain("internal-call", wire);
        Assert.DoesNotContain("mcp_lookup_", wire);
        if (stream)
        {
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains(path == Chat ? "[DONE]" : "event: message_stop", wire);
        }
        else Assert.Equal(path == Chat ? "chat.completion" : "message", (string?)JsonNode.Parse(wire)![path == Chat ? "object" : "type"]);
    }

    [Theory]
    [InlineData(Chat, "openai/test", false)]
    [InlineData(Chat, "openai/test", true)]
    [InlineData(Messages, "anthropic/test", false)]
    [InlineData(Messages, "anthropic/test", true)]
    public async Task Approval_required_call_is_not_invoked_even_when_streaming(string path, string model, bool stream)
    {
        var invocations = 0;
        await using var host = await FixtureHost.StartAsync(request => HostedCall(request, ((string?)(request.Path == Chat
            ? request.Body!["tools"]![0]!["function"]!["name"] : request.Body!["tools"]![0]!["name"]))!),
            services => EnableMcp(services, () => Interlocked.Increment(ref invocations)));
        using var response = await host.PostAsync(path, Turn(path, model, stream, Mcp("always")).ToJsonString(), Headers);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("/v1/responses", wire);
        Assert.DoesNotContain("internal-call", wire);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(0, invocations);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, "openai/test")]
    [InlineData(Messages, "anthropic/test")]
    public async Task Caller_cannot_override_host_approval_policy(string path, string model)
    {
        var invocations = 0;
        await using var host = await FixtureHost.StartAsync(request => HostedCall(request, ((string?)(request.Path == Chat
            ? request.Body!["tools"]![0]!["function"]!["name"] : request.Body!["tools"]![0]!["name"]))!),
            services => EnableMcp(services, () => Interlocked.Increment(ref invocations), allowUnreviewed: false));
        using var response = await host.PostAsync(path, Turn(path, model, false, Mcp("never")).ToJsonString(), Headers);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("/v1/responses", await response.Content.ReadAsStringAsync());
        Assert.Equal(0, invocations);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, "openai/test", Responses)]
    [InlineData(Messages, "openai/test", Responses)]
    [InlineData(Chat, "anthropic/test", Messages)]
    [InlineData(Messages, "anthropic/test", Messages)]
    public async Task Provider_execution_uses_only_the_native_connector(string path, string model, string upstream)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(upstream, request.Path);
            if (upstream == Responses)
            {
                var descriptor = Assert.Single(request.Body!["tools"]!.AsArray())!;
                Assert.Equal("mcp", (string?)descriptor["type"]);
                Assert.Null(descriptor["execution"]);
                Assert.Equal("Bearer private-mcp-token", (string?)descriptor["headers"]!["Authorization"]);
            }
            else
            {
                var descriptor = Assert.Single(request.Body!["mcp_servers"]!.AsArray())!;
                Assert.Equal("private-mcp-token", (string?)descriptor["authorization_token"]);
                Assert.Equal("mcp_toolset", (string?)Assert.Single(request.Body["tools"]!.AsArray())!["type"]);
                Assert.Contains("mcp-client-2026-11-21", request.Headers["anthropic-beta"]);
            }
            return FixtureHost.Reply(request);
        }, services => services.AddSingleton(new HostedToolAccess((_, _, _, _) => throw new InvalidOperationException("Must not open a hosted session."))));
        var options = Mcp("never");
        options["execution"] = "server";
        using var response = await host.PostAsync(path, Turn(path, model, false, options).ToJsonString(), Headers);
        Assert.Contains("hello", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Messages)]
    public async Task Provider_approval_items_are_rejected_without_continuation(string path)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(Responses, request.Path);
            return FixtureHost.Json(ResponseOutput("{\"type\":\"mcp_approval_request\",\"id\":\"review\",\"server_label\":\"inventory\",\"name\":\"lookup\",\"arguments\":\"{}\"}"));
        });
        var options = Mcp(null);
        options["execution"] = "server";
        using var response = await host.PostAsync(path, Turn(path, "openai/test", false, options).ToJsonString(), Headers);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("/v1/responses", await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Messages)]
    public async Task Provider_execution_is_not_downgraded_to_gateway_execution(string path)
    {
        await using var host = await FixtureHost.StartAsync(configure: services => services.AddSingleton(
            new HostedToolAccess((_, _, _, _) => throw new InvalidOperationException("Must not open a hosted session."))), compatibleChat: true);
        var options = Mcp("never");
        options["execution"] = "server";
        using var response = await host.PostAsync(path, Turn(path, "groq/test", false, options).ToJsonString(), Headers);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("cannot forward provider-executed MCP", await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(Chat, "openai/test")]
    [InlineData(Messages, "anthropic/test")]
    public async Task Unmarked_tool_with_hosted_name_remains_an_ordinary_native_tool(string path, string model)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            var tool = Assert.Single(request.Body!["tools"]!.AsArray())!;
            var schema = path == Chat ? tool["function"]!["parameters"] : tool["input_schema"];
            Assert.Equal("mcp", (string?)(path == Chat ? tool["function"]!["name"] : tool["name"]));
            Assert.Equal("string", (string?)schema!["properties"]!["mcp"]!["type"]);
            return FixtureHost.Reply(request);
        });
        var turn = Turn(path, model, false, null, Tool(path, "mcp", JsonNode.Parse("""{"type":"object","properties":{"mcp":{"type":"string"}}}""")!.AsObject()));
        using var response = await host.PostAsync(path, turn.ToJsonString(), Headers);
        Assert.Contains("hello", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, "openai/test")]
    [InlineData(Chat, "anthropic/test")]
    [InlineData(Messages, "anthropic/test")]
    [InlineData(Messages, "openai/test")]
    public async Task Tool_choice_none_does_not_open_a_gateway_tool_session(string path, string model)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.DoesNotContain(Endpoint, request.RawBody);
            Assert.DoesNotContain("mcp_lookup_", request.RawBody);
            if (request.Path == Messages) Assert.Null(request.Body!["tool_choice"]);
            else Assert.Equal("none", (string?)request.Body!["tool_choice"]);
            return FixtureHost.Reply(request);
        }, services =>
        {
            services.AddStreaikHostedTools();
            services.AddSingleton(new HostedToolAccess((_, _, _, _) => throw new InvalidOperationException("Must not open a hosted session.")));
        });
        var turn = Turn(path, model, false, Mcp("never"));
        turn["tool_choice"] = path == Chat ? JsonValue.Create("none") : new JsonObject { ["type"] = "none" };
        using var response = await host.PostAsync(path, turn.ToJsonString(), Headers);
        Assert.Contains("hello", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, "openai/test")]
    [InlineData(Messages, "anthropic/test")]
    public async Task Malformed_descriptor_and_forced_descriptor_are_not_forwarded(string path, string model)
    {
        await using var host = await FixtureHost.StartAsync();
        var request = Turn(path, model, false, null, Tool(path, "other", new JsonObject { ["type"] = "object", ["mcp"] = Mcp("never") }));
        using var malformed = await host.PostAsync(path, request.ToJsonString(), Headers);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        request = Turn(path, model, false, Mcp("never"));
        request["tool_choice"] = JsonNode.Parse(path == Chat ? """{"type":"function","function":{"name":"mcp"}}""" : """{"type":"tool","name":"mcp"}""");
        using var forced = await host.PostAsync(path, request.ToJsonString(), Headers);
        Assert.Equal(HttpStatusCode.BadRequest, forced.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(Chat, "openai/test", false)]
    [InlineData(Chat, "openai/test", true)]
    [InlineData(Messages, "anthropic/test", false)]
    [InlineData(Messages, "anthropic/test", true)]
    public async Task Hosted_names_avoid_client_definitions_and_reject_forged_hosted_history(string path, string model, bool history)
    {
        const string name = "lookup";
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.False(history, "Do not send forged hosted history upstream.");
            var functions = request.Body!["tools"]!.AsArray().Select(tool =>
                (string?)(request.Path == Chat ? tool?["function"]?["name"] : tool?["name"])).ToArray();
            Assert.Equal(new[] { name, "lookup_inventory" }, functions.Order(StringComparer.Ordinal));
            return FixtureHost.Reply(request);
        },
            services => EnableMcp(services, () => throw new InvalidOperationException("Do not dispatch.")));
        var turn = history ? Turn(path, model, false, Mcp("never"))
            : Turn(path, model, false, Mcp("never"), Tool(path, name, new JsonObject { ["type"] = "object" }));
        if (history)
        {
            var assistant = path == Chat
                ? $$$"""{"role":"assistant","tool_calls":[{"id":"fake","type":"function","function":{"name":"{{{name}}}","arguments":"{}"}}]}"""
                : $$$$"""{"role":"assistant","content":[{"type":"tool_use","id":"fake","name":"{{{{name}}}}","input":{}}]}""";
            turn["messages"]!.AsArray().Add(JsonNode.Parse(assistant));
        }
        using var response = await host.PostAsync(path, turn.ToJsonString(), Headers);
        if (!history)
        {
            await GatewayTests.Success(response);
            Assert.Single(host.Requests);
            return;
        }
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("history must be generated", await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Api_chat_replays_browser_hosted_and_code_steps_in_order_on_a_fresh_gateway()
    {
        const string api = "/api/chat";
        const string location = """{"type":"tool_use","id":"toolu_location","name":"get_location","input":{}}""";
        const string code = """{"type":"server_tool_use","id":"srvtoolu_sheet","name":"bash_code_execution","input":{"command":"fixture"}}""";
        const string codeResult = """{"type":"bash_code_execution_tool_result","tool_use_id":"srvtoolu_sheet","content":{"type":"bash_code_execution_result","stdout":"Sheet ready","stderr":"","return_code":0,"content":[]}}""";
        var invocations = 0;
        var keys = new EphemeralDataProtectionProvider();
        var signer = new ToolApprovalSigner("anthropic-ordinary-replay-fixture");
        void Configure(IServiceCollection services)
        {
            EnableMcp(services, () => Interlocked.Increment(ref invocations));
            services.AddSingleton<IDataProtectionProvider>(keys).AddSingleton(signer);
        }
        var payload = GatewayTests.Request(api, "anthropic/test", true);
        var messages = payload["messages"]!.AsArray();
        payload["id"] = "countries-replay";
        payload["tools"] = new JsonArray(JsonNode.Parse("""{"name":"get_location","inputSchema":{"type":"object"}}"""),
            new JsonObject { ["name"] = "mcp", ["inputSchema"] = new JsonObject { ["type"] = "object", ["mcp"] = Mcp("never") } });
        payload["providerMetadata"] = JsonNode.Parse("""{"anthropic":{"tools":[{"type":"code_execution_20250825","name":"code_execution"}]}}""");

        await using (var first = await FixtureHost.StartAsync(request => request.Body!["messages"]!.AsArray().Count switch
        {
            1 => MessagesTurn(true, "msg_location", "tool_use", location),
            3 => HostedLookup(request),
            5 => MessagesTurn(true, "msg_borders", "end_turn", TextBlock("Belgium and Germany")),
            _ => throw new InvalidOperationException("Unexpected replay on the initial turn.")
        }, Configure))
        {
            using var approve = await first.PostAsync(api, payload.ToJsonString(), Headers);
            var pending = await GatewayTests.Success(approve);
            var decision = GatewayTests.Part(pending, "tool-approval-request");
            var parts = AddAssistant(messages, "a1");
            parts.Add(new JsonObject { ["type"] = "dynamic-tool", ["toolCallId"] = "toolu_location", ["toolName"] = "get_location",
                ["input"] = new JsonObject(), ["output"] = new JsonObject { ["structuredContent"] = new JsonObject { ["country"] = "NL" } },
                ["providerExecuted"] = false, ["state"] = "output-available",
                ["approval"] = new JsonObject { ["id"] = decision["approvalId"]!.DeepClone(), ["approved"] = true,
                    ["signature"] = decision["signature"]!.DeepClone() } });
            using var answer = await first.PostAsync(api, payload.ToJsonString(), Headers);
            var wire = await GatewayTests.Success(answer);
            parts.Add(new JsonObject { ["type"] = "step-start" });
            var card = Assert.Single(GatewayTests.StreamParts(wire), part => (string?)part["type"] == "tool-input-available"
                && (string?)part["toolCallId"] == "toolu_borders");
            parts.Add(new JsonObject { ["type"] = "dynamic-tool", ["state"] = "output-available", ["providerExecuted"] = true,
                ["toolName"] = card["toolName"]!.DeepClone(), ["toolCallId"] = "toolu_borders", ["input"] = card["input"]!.DeepClone(),
                ["output"] = GatewayTests.LastToolOutput(wire, "toolu_borders")["output"]!.DeepClone(),
                ["toolMetadata"] = card["toolMetadata"]!.DeepClone() });
            parts.Add(JsonNode.Parse(TextBlock("Belgium and Germany")));
            parts.Add(SavedSnapshot(wire, hosted: true));
            Assert.Equal(1, invocations);
        }

        messages.Add(User("u2", "Put it in a spreadsheet"));
        await using (var second = await FixtureHost.StartAsync(request =>
        {
            AssertLookupHistory(request, lastIndex: 6, "Put it in a spreadsheet");
            return MessagesTurn(true, "msg_sheet", "end_turn", code, codeResult, TextBlock("Made the spreadsheet"));
        }, Configure))
        {
            using var answer = await second.PostAsync(api, payload.ToJsonString(), Headers);
            var wire = await GatewayTests.Success(answer);
            var parts = AddAssistant(messages, "a2");
            parts.Add(JsonNode.Parse(TextBlock("Made the spreadsheet")));
            parts.Add(SavedSnapshot(wire));
            parts.Add(JsonNode.Parse("""{"type":"dynamic-tool","toolName":"download_file","toolCallId":"streaik_download_fixture","state":"output-available","providerExecuted":true,"input":{},"output":{"content":[]}}"""));
        }

        messages.Add(User("u3", "Thanks"));
        await using var third = await FixtureHost.StartAsync(request =>
        {
            AssertLookupHistory(request, lastIndex: 8, "Thanks");
            var sheet = request.Body!["messages"]![7]!["content"]!.AsArray();
            Assert.Equal(new[] { "server_tool_use", "bash_code_execution_tool_result", "text" }, sheet.Select(block => (string?)block!["type"]));
            Assert.Equal("srvtoolu_sheet", (string?)sheet[1]!["tool_use_id"]);
            Assert.DoesNotContain("streaik_download_fixture", request.Body["messages"]!.ToJsonString());
            return MessagesTurn(true, "msg_thanks", "end_turn", TextBlock("You're welcome"));
        }, Configure);
        using var followup = await third.PostAsync(api, payload.ToJsonString(), Headers);
        Assert.Equal("You're welcome", (string?)GatewayTests.Part(await GatewayTests.Success(followup), "text-delta")["delta"]);
        Assert.Equal(1, invocations);

        var native = GatewayTests.Request(Messages, "anthropic/test", false);
        var upstreamHistory = Assert.Single(third.Requests).Body!["messages"]!;
        native["messages"] = upstreamHistory.DeepClone();
        await using var control = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(Messages, request.Path);
            Assert.True(JsonNode.DeepEquals(upstreamHistory, request.Body!["messages"]));
            return MessagesTurn(false, "msg_control", "end_turn", TextBlock("Native control"));
        });
        using var raw = await control.PostAsync(Messages, native.ToJsonString(), Headers);
        Assert.Contains("Native control", await GatewayTests.Success(raw));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Responses_restores_hosted_native_round_before_the_public_answer(bool stream)
    {
        var invocations = 0;
        var keys = new EphemeralDataProtectionProvider();
        void Configure(IServiceCollection services)
        {
            EnableMcp(services, () => Interlocked.Increment(ref invocations));
            services.AddSingleton<IDataProtectionProvider>(keys);
        }
        var payload = GatewayTests.Request(Responses, "anthropic/test", stream);
        payload["input"] = JsonNode.Parse("""[{"role":"user","content":"Find neighbors"},{"type":"function_call","call_id":"toolu_location","name":"get_location","arguments":"{}"},{"type":"function_call_output","call_id":"toolu_location","output":"NL"}]""");
        var tool = Mcp("never");
        tool["type"] = "mcp";
        tool["name"] = "mcp";
        payload["tools"] = new JsonArray(tool);
        await using (var first = await FixtureHost.StartAsync(request => request.Body!["messages"]!.AsArray().Count == 3
            ? HostedLookup(request) : MessagesTurn(stream, "msg_borders", "end_turn", TextBlock("Belgium and Germany")), Configure))
        {
            using var answer = await first.PostAsync(Responses, payload.ToJsonString(), Headers);
            var wire = await GatewayTests.Success(answer);
            var completed = stream ? GatewayTests.Part(wire, "response.completed")["response"]! : JsonNode.Parse(wire)!;
            var output = completed["output"]!.AsArray();
            Assert.Equal(new[] { "mcp_call", "message" }, output.Select(item => (string?)item!["type"]));
            Assert.DoesNotContain("fixture-signed-thinking", wire);
            payload["streaik_mcp_history"] = completed["metadata"]!["streaik_mcp_history"]!.DeepClone();
            foreach (var item in output) payload["input"]!.AsArray().Add(item!.DeepClone());
        }

        if (!stream) payload.Remove("tools"); // A historical receipt is not a new tool authorization.
        payload["input"]!.AsArray().Add(JsonNode.Parse("""{"role":"user","content":"Put it in a spreadsheet"}"""));
        await using var next = await FixtureHost.StartAsync(request =>
        {
            AssertLookupHistory(request, lastIndex: 6, "Put it in a spreadsheet");
            return MessagesTurn(stream, "msg_sheet", "end_turn", TextBlock("Made the spreadsheet"));
        }, Configure);
        using var followup = await next.PostAsync(Responses, payload.ToJsonString(), Headers);
        Assert.Contains("Made the spreadsheet", await GatewayTests.Success(followup));
        Assert.Equal(1, invocations);
        Assert.Single(next.Requests);
    }

    [Fact]
    public async Task Chat_completions_preserves_ordinary_tool_call_and_result_before_the_followup()
    {
        var payload = GatewayTests.Request(Chat, "anthropic/test", false);
        payload["messages"] = JsonNode.Parse("""
            [{"role":"user","content":"Find neighbors"},{"role":"assistant","content":null,"tool_calls":[
              {"type":"function","id":"toolu_location","function":{"name":"get_location","arguments":"{}"}}]},
             {"role":"tool","tool_call_id":"toolu_location","content":"NL"},
             {"role":"assistant","content":"Belgium and Germany"},{"role":"user","content":"Thanks"}]
            """);
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(Messages, request.Path);
            var messages = request.Body!["messages"]!.AsArray();
            Assert.Equal(new[] { "user", "assistant", "user", "assistant", "user" }, messages.Select(item => (string?)item!["role"]));
            Assert.Equal("toolu_location", (string?)messages[1]!["content"]![0]!["id"]);
            Assert.Equal("toolu_location", (string?)messages[2]!["content"]![0]!["tool_use_id"]);
            return MessagesTurn(false, "msg_thanks", "end_turn", TextBlock("You're welcome"));
        });
        using var response = await host.PostAsync(Chat, payload.ToJsonString(), Headers);
        Assert.Contains("You're welcome", await GatewayTests.Success(response));
    }

    private static JsonArray AddAssistant(JsonArray history, string id)
    {
        var parts = new JsonArray(new JsonObject { ["type"] = "step-start" });
        history.Add(new JsonObject { ["id"] = id, ["role"] = "assistant", ["parts"] = parts });
        return parts;
    }

    private static JsonObject User(string id, string text) => new() { ["id"] = id, ["role"] = "user", ["parts"] = new JsonArray(JsonNode.Parse(TextBlock(text))) };

    private static JsonObject SavedSnapshot(string wire, bool hosted = false)
    {
        var part = Assert.Single(GatewayTests.StreamParts(wire), item => item["providerMetadata"]?["anthropic"]?["nativeMessagesStep"] is not null);
        var provider = part["providerMetadata"]!;
        Assert.Equal(hosted, provider["anthropic"]!["nativeMessagesStep"]!["hostedProof"] is not null);
        return new JsonObject { ["type"] = "reasoning", ["text"] = "", ["providerMetadata"] = provider.DeepClone() };
    }

    private static HttpResponseMessage HostedLookup(FixtureHost.UpstreamRequest request)
    {
        var name = (string)Assert.Single(request.Body!["tools"]!.AsArray(), tool => (string?)tool!["name"] == "lookup")!["name"]!;
        return MessagesTurn(request.Stream, "msg_lookup", "tool_use",
            """{"type":"thinking","signature":"fixture-signed-thinking","thinking":""}""",
            JsonSerializer.Serialize(new { type = "tool_use", id = "toolu_borders", name, input = new { cca = "NL" } }));
    }

    private static void AssertLookupHistory(FixtureHost.UpstreamRequest request, int lastIndex, string lastText)
    {
        Assert.Equal(Messages, request.Path);
        var history = request.Body!["messages"]!.AsArray();
        Assert.Equal(lastIndex + 1, history.Count);
        Assert.Equal("toolu_location", (string?)history[1]!["content"]![0]!["id"]);
        Assert.Equal("toolu_location", (string?)history[2]!["content"]![0]!["tool_use_id"]);
        Assert.Equal("fixture-signed-thinking", (string?)history[3]!["content"]![0]!["signature"]);
        Assert.Equal("toolu_borders", (string?)history[3]!["content"]![1]!["id"]);
        Assert.Equal("toolu_borders", (string?)history[4]!["content"]![0]!["tool_use_id"]);
        Assert.Contains("Found", history[4]!["content"]!.ToJsonString());
        Assert.Equal("Belgium and Germany", (string?)history[5]!["content"]![0]!["text"]);
        Assert.Equal(lastText, (string?)history[lastIndex]!["content"]![0]!["text"]);
    }

    private static string TextBlock(string text) => JsonSerializer.Serialize(new { type = "text", text });

    private static HttpResponseMessage MessagesTurn(bool stream, string id, string stop, params string[] blocks)
    {
        var result = new JsonObject { ["type"] = "message", ["id"] = id, ["model"] = "test", ["role"] = "assistant",
            ["content"] = new JsonArray(blocks.Select(block => JsonNode.Parse(block)).ToArray()), ["stop_reason"] = stop,
            ["usage"] = new JsonObject { ["input_tokens"] = 10, ["output_tokens"] = 5 } };
        if (!stream) return FixtureHost.Json(result.ToJsonString());
        result["content"] = new JsonArray();
        result["stop_reason"] = null;
        var events = new List<string> { new JsonObject { ["type"] = "message_start", ["message"] = result }.ToJsonString() };
        for (var index = 0; index < blocks.Length; index++)
        {
            events.Add(new JsonObject { ["type"] = "content_block_start", ["index"] = index, ["content_block"] = JsonNode.Parse(blocks[index]) }.ToJsonString());
            events.Add(new JsonObject { ["type"] = "content_block_stop", ["index"] = index }.ToJsonString());
        }
        events.Add(new JsonObject { ["type"] = "message_delta", ["delta"] = new JsonObject { ["stop_reason"] = stop } }.ToJsonString());
        events.Add(FixtureHost.MessageStop);
        return FixtureHost.Sse(events.ToArray());
    }

    private static void EnableMcp(IServiceCollection services, Action invoke, bool allowUnreviewed = true)
    {
        services.AddStreaikHostedTools();
        services.AddSingleton(new HostedToolAccess((label, url, _, _) => ValueTask.FromResult<McpEndpointAccess?>(label == "inventory" && url == new Uri(Endpoint)
            ? new() { ToolNames = new HashSet<string> { "lookup" }, AllowUnreviewedResults = allowUnreviewed,
                AllowedRequestHeaders = new HashSet<string> { "Authorization" } } : null),
            CreateMcpHandler: _ => new HostedToolTests.McpFixture(invoke)));
    }

    private static JsonObject Mcp(string? approval) => new()
    {
        ["server_label"] = "inventory", ["server_url"] = Endpoint, ["allowed_tools"] = new JsonArray("lookup"),
        ["headers"] = new JsonObject { ["Authorization"] = "Bearer private-mcp-token" }, ["require_approval"] = approval
    };

    private static JsonObject Turn(string path, string model, bool stream, JsonObject? mcp, params JsonNode[] other)
    {
        var tools = new JsonArray(other);
        if (mcp is not null) tools.Insert(0, Tool(path, "mcp", new JsonObject { ["type"] = "object", ["mcp"] = mcp }));
        return new() { ["model"] = model, ["max_tokens"] = 64, ["stream"] = stream, ["tools"] = tools,
            ["messages"] = JsonNode.Parse("""[{"role":"user","content":"Look up the item"}]""") };
    }

    private static JsonObject Tool(string path, string name, JsonObject schema) => path == Chat
        ? new() { ["type"] = "function", ["function"] = new JsonObject { ["name"] = name, ["parameters"] = schema } }
        : new() { ["name"] = name, ["input_schema"] = schema };

    private static HttpResponseMessage HostedCall(FixtureHost.UpstreamRequest request, string function) => request.Path switch
    {
        Chat when request.Stream => FixtureHost.Sse($$$"""
            {"id":"internal-chat","model":"test","choices":[{"index":0,"delta":{"reasoning_content":"reasoning","tool_calls":[{"index":0,"id":"internal-call","type":"function","function":{"name":"{{{function}}}","arguments":"{"}}]}}]}
            """, """
            {"id":"internal-chat","model":"test","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"}"}}]},"finish_reason":"tool_calls"}]}
            """, "[DONE]"),
        Chat => FixtureHost.Json($$$"""
            {"id":"internal-chat","model":"test","choices":[{"index":0,"message":{"role":"assistant","reasoning_content":"reasoning","tool_calls":[{"id":"internal-call","type":"function","function":{"name":"{{{function}}}","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}
            """),
        Messages when request.Stream => FixtureHost.Sse(FixtureHost.MessageStart,
            """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"reasoning","signature":""}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"signed-reasoning"}}""",
            """{"type":"content_block_stop","index":0}""",
            $$$$"""{"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"internal-call","name":"{{{{function}}}}","input":{}}}""",
            """{"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{}"}}""",
            """{"type":"content_block_stop","index":1}""",
            """{"type":"message_delta","delta":{"stop_reason":"tool_use"}}""", FixtureHost.MessageStop),
        Messages => FixtureHost.Json($$$"""
            {"type":"message","id":"internal-message","model":"test","role":"assistant","content":[{"type":"thinking","thinking":"reasoning","signature":"signed-reasoning"},{"type":"tool_use","id":"internal-call","name":"{{{function}}}","input":{}}],"stop_reason":"tool_use"}
            """),
        Responses => HostedResponsesCall(request, function),
        _ => throw new InvalidOperationException(request.Path)
    };

    private static HttpResponseMessage HostedResponsesCall(FixtureHost.UpstreamRequest request, string function)
    {
        var result = ResponseOutput($$"""{"type":"function_call","id":"fc_fixture","call_id":"internal-call","name":"{{function}}","arguments":"{}"}""");
        return request.Stream ? FixtureHost.Sse($$"""{"type":"response.completed","sequence_number":0,"response":{{result}}}""") : FixtureHost.Json(result);
    }

    private static string ResponseOutput(string item) => $$"""{"id":"resp_fixture","object":"response","model":"test","status":"completed","created_at":1,"output":[{{item}}]}""";
}
