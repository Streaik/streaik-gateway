using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Tools;

namespace Streaik.Gateway.Tests;

public sealed class AnthropicProgrammaticTests
{
    private const string Messages = "/v1/messages";
    private const string Chat = "/api/chat";
    private const string Model = "anthropic/test";
    private const string Code = """{"type":"code_execution_20260521","name":"code_execution"}""";
    private const string Parent = """{"type":"server_tool_use","id":"srvtoolu_run","name":"code_execution","input":{"code":"# sample"}}""";
    private const string Lookup = """{"name":"lookup","input_schema":{"type":"object"},"allowed_callers":["direct","programmatic"],"defer_loading":true,"extra_fixture":"opaque"}""";
    private const string Container = "container_fixture";
    private const string SkillContainer = """{"skills":[{"type":"anthropic","skill_id":"docx","version":"latest"}],"future_field":{"value":false}}""";
    private const string Mcp = """{"name":"mcp","input_schema":{"type":"object","mcp":{"server_label":"countries","server_url":"https://mcp.example/countries","allowed_callers":["programmatic"],"require_approval":"never","allowed_tools":{"read_only":true,"tool_names":["lookup"]}}}}""";
    private const string Completion = """{"type":"code_execution_tool_result","tool_use_id":"srvtoolu_run","content":{"type":"code_execution_result","stdout":"done","stderr":"","return_code":0,"content":[]}}""";
    private const string HostedLookup = "lookup_countries";
    private static readonly (string, string)[] Headers = [("x-anthropic-key", "fixture-key"), ("anthropic-version", "2026-10-21")];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_alias_and_pause_use_only_Anthropic_wire_fields(bool stream)
    {
        await using var first = await FixtureHost.StartAsync(_ => Reply(stream, "tool_use", "msg_pause", Parent, Call("one")));
        var request = GatewayTests.Request(Messages, Model, stream);
        request["tools"] = JsonNode.Parse($$"""[{{Code}},{{Lookup}}]""");
        using var response = await first.PostAsync(Messages, request.ToJsonString(), Headers);
        var wire = await GatewayTests.Success(response);
        var sent = Assert.Single(first.Requests).Body!;
        Assert.Equal("code_execution_20260521", (string?)sent["tools"]![1]!["allowed_callers"]![1]);
        Assert.Equal("opaque", (string?)sent["tools"]![1]!["extra_fixture"]);
        Assert.Contains("code_execution_20260120", wire);
        Assert.Contains(Container, wire);
        Assert.DoesNotContain("nativeMessagesStep", wire);

        await using var fresh = await FixtureHost.StartAsync(_ => Reply(stream, "end_turn", "msg_end"));
        request["messages"]!.AsArray().Add(JsonNode.Parse($$"""{"role":"assistant","content":[{{Parent}},{{Call("one")}}]}"""));
        request["messages"]!.AsArray().Add(JsonNode.Parse("""{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_one","content":"found"}]}"""));
        request["container"] = Container;
        using var followup = await fresh.PostAsync(Messages, request.ToJsonString(), Headers);
        await GatewayTests.Success(followup);
        var replay = Assert.Single(fresh.Requests).Body!;
        Assert.Equal(Container, (string?)replay["container"]);
        Assert.True(JsonNode.DeepEquals(sent["tools"], replay["tools"]));
        Assert.Equal("srvtoolu_run", (string?)replay["messages"]![1]!["content"]![1]!["caller"]!["tool_id"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("""{"type":"code_execution_20250825","name":"code_execution"},""")]
    public async Task Alias_requires_a_compatible_declared_code_tool(string earlierTool)
    {
        await using var host = await FixtureHost.StartAsync(_ => throw new InvalidOperationException("Unexpected upstream request."));
        var request = GatewayTests.Request(Messages, Model, false);
        request["tools"] = JsonNode.Parse($$"""[{{earlierTool}}{{Lookup}}]""");
        using var response = await host.PostAsync(Messages, request.ToJsonString(), Headers);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Api_chat_replays_an_ordered_search_program_and_parallel_results_on_a_fresh_gateway()
    {
        const string search = """{"type":"server_tool_use","id":"srvtoolu_find","name":"tool_search_tool_regex","input":{"pattern":"lookup"}}""";
        const string references = """{"type":"tool_search_tool_result","tool_use_id":"srvtoolu_find","content":{"type":"tool_search_tool_search_result","tool_references":[{"type":"tool_reference","tool_name":"lookup"}]}}""";
        const string text = """{"type":"text","text":"lookup found"}""";
        var expected = new[] { search, references, text, Parent, Call("one"), Call("two") };
        await using var first = await FixtureHost.StartAsync(_ => Reply(true, "tool_use", "msg_pause", expected));
        var request = GatewayTests.Request(Chat, Model, true);
        request["providerMetadata"] = JsonNode.Parse($$$"""{"anthropic":{"max_tokens":128,"tools":[{{{Code}}},{"name":"tool_search_tool_regex","type":"tool_search_tool_regex_20251119"}]}}""");
        request["tools"] = JsonNode.Parse("""[{"name":"lookup","inputSchema":{"type":"object"},"allowed_callers":["programmatic"],"defer_loading":true}]""");
        using var response = await first.PostAsync(Chat, request.ToJsonString(), Headers);
        var events = GatewayTests.StreamParts(await GatewayTests.Success(response)).ToArray();
        Assert.DoesNotContain(events, part => (string?)part["type"] == "error");
        var snapshot = Assert.Single(events, part => part["providerMetadata"]?["anthropic"]?["nativeMessagesStep"] is not null);
        var parts = new JsonArray(new JsonObject { ["type"] = "step-start" });
        foreach (var tool in events.Where(part => (string?)part["type"] == "tool-input-available" && (bool?)part["providerExecuted"] != true))
        {
            var id = (string)tool["toolCallId"]!;
            var approval = Assert.Single(events, part => (string?)part["type"] == "tool-approval-request" && (string?)part["toolCallId"] == id);
            parts.Add(new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "lookup", ["toolCallId"] = id,
                ["state"] = "output-available", ["input"] = tool["input"]!.DeepClone(), ["output"] = id,
                ["callProviderMetadata"] = tool["providerMetadata"]!.DeepClone(),
                ["approval"] = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = true } });
        }
        Assert.Equal(3, parts.Count);
        parts.Add(new JsonObject { ["type"] = "reasoning", ["text"] = "", ["providerMetadata"] = snapshot["providerMetadata"]!.DeepClone() });
        request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = parts });

        var completion = """{"type":"code_execution_tool_result","tool_use_id":"srvtoolu_run","content":{"type":"code_execution_result","stdout":"done","stderr":"","return_code":0,"content":[]}}""";
        await using var fresh = await FixtureHost.StartAsync(_ => Reply(true, "end_turn", "msg_complete", completion));
        using var followup = await fresh.PostAsync(Chat, request.ToJsonString(), Headers);
        var completed = GatewayTests.StreamParts(await GatewayTests.Success(followup)).ToArray();
        Assert.Contains(completed, part => (string?)part["type"] == "tool-output-available" && (bool?)part["providerExecuted"] == true);
        var replay = Assert.Single(fresh.Requests).Body!;
        Assert.Equal(Container, (string?)replay["container"]);
        Assert.True(JsonNode.DeepEquals(Assert.Single(first.Requests).Body!["tools"], replay["tools"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse($"[{string.Join(',', expected)}]"), replay["messages"]![1]!["content"]));
        var results = replay["messages"]![2]!["content"]!.AsArray();
        Assert.Equal(new[] { "toolu_one", "toolu_two" }, results.Select(part => (string?)part?["tool_use_id"]));
        Assert.All(results, result => Assert.Equal("tool_result", (string?)result?["type"]));
        Assert.Equal("toolu_two", (string?)results[1]?["content"]);

        request["providerMetadata"]!["anthropic"]!["container"] = "container_other";
        using var mismatch = await fresh.PostAsync(Chat, request.ToJsonString(), Headers);
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
        Assert.Contains("does not match the paused program", await mismatch.Content.ReadAsStringAsync());
        request["providerMetadata"]!["anthropic"]!.AsObject().Remove("container");
        parts.RemoveAt(2);
        using var incomplete = await fresh.PostAsync(Chat, request.ToJsonString(), Headers);
        Assert.Equal(HttpStatusCode.BadRequest, incomplete.StatusCode);
        Assert.Single(fresh.Requests);
    }

    [Theory]
    [InlineData(Messages, false, false, false)]
    [InlineData(Messages, true, false, false)]
    [InlineData(Chat, true, false, false)]
    [InlineData(Messages, false, true, false)]
    [InlineData(Messages, true, false, true)]
    [InlineData(Chat, true, false, true)]
    public async Task Hosted_program_keeps_its_whole_batch_in_one_request(string route, bool stream, bool mixed, bool skills)
    {
        const string clock = """{"name":"date_time","input_schema":{"type":"object","date_time":{"allowed_callers":["programmatic"],"require_approval":"never"}}}""";
        var rounds = 0;
        var configuredContainer = skills ? JsonNode.Parse(SkillContainer) : null;
        var expectedContainer = ContainerWithId(skills, Container);
        await using var host = await FixtureHost.StartAsync(request =>
        {
            var body = request.Body!;
            Assert.Null(body["tool_choice"]?["disable_parallel_tool_use"]);
            Assert.Equal("code_execution_20260521", (string?)body["tools"]!.AsArray().Single(tool => (string?)tool?["name"] == "get_current_date_time")!["allowed_callers"]![0]);
            if (++rounds == 1)
            {
                Assert.True(JsonNode.DeepEquals(configuredContainer, body["container"]));
                return Reply(stream, "tool_use", "msg_hosted_pause", Parent, Call("one", "get_current_date_time"),
                    Call("two", mixed ? "lookup" : "get_current_date_time"));
            }
            Assert.False(mixed);
            Assert.True(JsonNode.DeepEquals(expectedContainer, body["container"]));
            Assert.Equal("srvtoolu_run", (string?)body["messages"]![1]!["content"]![2]!["caller"]!["tool_id"]);
            var results = body["messages"]![2]!["content"]!.AsArray();
            Assert.Equal(new[] { "toolu_one", "toolu_two" }, results.Select(part => (string?)part?["tool_use_id"]));
            Assert.All(results, result => Assert.Contains("utcNow", (string?)result?["content"]));
            return Reply(stream, "end_turn", "msg_hosted_done", """{"type":"text","text":"clock lookup finished"}""");
        }, services => services.AddStreaikHostedTools());
        var payload = GatewayTests.Request(route, Model, stream);
        if (route == Chat)
        {
            payload["tools"] = JsonNode.Parse(clock.Replace("input_schema", "inputSchema", StringComparison.Ordinal)) is { } descriptor
                ? new JsonArray(descriptor) : throw new InvalidOperationException("Missing test descriptor.");
            payload["providerMetadata"] = JsonNode.Parse($$$"""{"anthropic":{"max_tokens":128,"tools":[{{{Code}}}]}}""");
        }
        else payload["tools"] = JsonNode.Parse($$"""[{{Code}},{{clock}},{{Lookup}}]""");
        if (configuredContainer is not null)
            (route == Chat ? payload["providerMetadata"]!["anthropic"]! : payload)["container"] = configuredContainer.DeepClone();
        using var response = await host.PostAsync(route, payload.ToJsonString(), Headers);
        if (mixed)
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Equal(1, rounds);
            return;
        }
        Assert.Contains("clock lookup finished", await GatewayTests.Success(response));
        Assert.Equal(2, rounds);
    }

    [Theory]
    [InlineData(Messages, false, false)]
    [InlineData(Messages, true, false)]
    [InlineData(Chat, true, false)]
    [InlineData(Messages, false, true)]
    [InlineData(Messages, true, true)]
    [InlineData(Chat, true, true)]
    public async Task Hosted_MCP_accepts_a_call_for_the_program_from_the_preceding_HTTP_request(string route, bool stream, bool skills)
    {
        var invoked = 0;
        var payload = ProgramRequest(route, stream);
        var expectedContainer = ContainerWithId(skills, Container);
        if (route == Messages)
        {
            payload["container"] = expectedContainer.DeepClone();
            payload["messages"]!.AsArray().Add(JsonNode.Parse($$"""{"role":"assistant","content":[{{Parent}},{{Call("client")}}]}"""));
            payload["messages"]!.AsArray().Add(JsonNode.Parse("""{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_client","content":"PL"}]}"""));
        }
        else
        {
            if (skills) payload["providerMetadata"]!["anthropic"]!["container"] = JsonNode.Parse(SkillContainer);
            await using var first = await FixtureHost.StartAsync(_ => Reply(true, "tool_use", "msg_client_pause", Parent, Call("client")),
                s => ConfigureMcp(s, () => invoked++));
            using var reply = await first.PostAsync(Chat, payload.ToJsonString(), Headers);
            SaveClientResult(payload, GatewayTests.StreamParts(await GatewayTests.Success(reply)).ToArray());
        }

        var rounds = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            var body = request.Body!;
            Assert.True(JsonNode.DeepEquals(expectedContainer, body["container"]));
            Assert.Equal("code_execution_20260521", (string?)body["tools"]!.AsArray().Single(tool => (string?)tool?["name"] == HostedLookup)!["allowed_callers"]![0]);
            if (++rounds == 1) return Reply(stream, "tool_use", "msg_host_pause", Call("host", HostedLookup));
            var result = Assert.Single(body["messages"]!.AsArray()[^1]!["content"]!.AsArray());
            Assert.Equal("toolu_host", (string?)result!["tool_use_id"]);
            Assert.Contains("Warsaw", (string?)result["content"]);
            return Reply(stream, "end_turn", "msg_done", Completion, """{"type":"text","text":"finished with MCP"}""");
        }, s => ConfigureMcp(s, () => invoked++));
        using var response = await host.PostAsync(route, payload.ToJsonString(), Headers);
        Assert.Contains("finished with MCP", await GatewayTests.Success(response));
        Assert.Equal(2, rounds);
        Assert.Equal(1, invoked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mixed_chat_handoff_replays_on_a_fresh_gateway_without_reinvoking_hosted_MCP(bool earlierHostedRound)
    {
        var keys = new EphemeralDataProtectionProvider();
        var invoked = 0;
        void Configure(IServiceCollection services) => ConfigureMcp(services, () => invoked++).AddSingleton<IDataProtectionProvider>(keys);
        var payload = ProgramRequest(Chat, true);
        var firstRounds = 0;
        await using (var first = await FixtureHost.StartAsync(_ =>
        {
            if (!earlierHostedRound) return Reply(true, "tool_use", "msg_mixed", Parent, Call("host", HostedLookup), Call("client"));
            return ++firstRounds == 1 ? Reply(true, "tool_use", "msg_hosted", Parent, Call("host", HostedLookup))
                : Reply(true, "tool_use", "msg_mixed", Call("client"));
        }, Configure))
        {
            using var response = await first.PostAsync(Chat, payload.ToJsonString(), Headers);
            var events = GatewayTests.StreamParts(await GatewayTests.Success(response)).ToArray();
            Assert.Contains(events, part => (string?)part["type"] == "tool-output-available" && (string?)part["toolCallId"] == "toolu_host"
                && (bool?)part["providerExecuted"] == true);
            Assert.DoesNotContain(events, part => (string?)part["type"] == "tool-approval-request" && (string?)part["toolCallId"] == "toolu_host");
            SaveClientResult(payload, events);
        }
        Assert.Equal(1, invoked);

        var rounds = 0;
        await using var fresh = await FixtureHost.StartAsync(request =>
        {
            var body = request.Body!;
            Assert.Equal(Container, (string?)body["container"]);
            var messages = body["messages"]!.AsArray();
            if (++rounds == 1)
            {
                Assert.Equal(earlierHostedRound ? 5 : 3, messages.Count);
                var hostResults = messages[2]!["content"]!.AsArray();
                Assert.Equal("toolu_host", (string?)hostResults[0]!["tool_use_id"]);
                Assert.Contains("Warsaw", (string?)hostResults[0]!["content"]);
                var clientResults = messages[^1]!["content"]!.AsArray();
                Assert.Equal(earlierHostedRound ? 1 : 2, clientResults.Count);
                Assert.Equal("toolu_client", (string?)clientResults[^1]!["tool_use_id"]);
                Assert.Equal("PL", (string?)clientResults[^1]!["content"]);
                // Anthropic can continue the same program without repeating its parent block.
                return Reply(true, "tool_use", "msg_hosted_2", Call("host2", HostedLookup));
            }
            Assert.Equal("toolu_host2", (string?)messages[^1]!["content"]![0]!["tool_use_id"]);
            return Reply(true, "end_turn", "msg_done", Completion, """{"type":"text","text":"finished mixed"}""");
        }, Configure);

        var tampered = payload.DeepClone();
        var parts = tampered["messages"]!.AsArray()[^1]!["parts"]!.AsArray();
        var hosted = parts[^1]!["providerMetadata"]!["anthropic"]!["nativeMessagesStep"]!["hosted"]!;
        if (earlierHostedRound) hosted["prefix"]![1]!["content"]![0]!["content"] = "fabricated";
        else hosted["results"]![0]!["content"] = "fabricated";
        using var rejected = await fresh.PostAsync(Chat, tampered.ToJsonString(), Headers);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);

        var incomplete = payload.DeepClone();
        incomplete["messages"]!.AsArray()[^1]!["parts"]!.AsArray().RemoveAt(1);
        using var missing = await fresh.PostAsync(Chat, incomplete.ToJsonString(), Headers);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Empty(fresh.Requests);
        Assert.Equal(1, invoked);

        using var continued = await fresh.PostAsync(Chat, payload.ToJsonString(), Headers);
        Assert.Contains("finished mixed", await GatewayTests.Success(continued));
        Assert.Equal(2, rounds);
        Assert.Equal(2, invoked);
    }

    [Theory]
    [InlineData("parent")]
    [InlineData("duplicate")]
    [InlineData("client")]
    [InlineData("approval")]
    [InlineData("read-only")]
    public async Task Invalid_or_disallowed_mixed_pause_does_not_dispatch_hosted_MCP(string problem)
    {
        var invoked = 0;
        var invalid = problem switch
        {
            "parent" => Call("client").Replace("srvtoolu_run", "srvtoolu_missing"),
            "duplicate" => Call("host"),
            "client" => Call("client", "undeclared"),
            _ => Call("client")
        };
        await using var host = await FixtureHost.StartAsync(_ => Reply(true, "tool_use", "msg_invalid", Parent, Call("host", HostedLookup), invalid),
            s => ConfigureMcp(s, () => invoked++, allow: problem != "approval", readOnly: problem != "read-only"));
        using var response = await host.PostAsync(Chat, ProgramRequest(Chat, true).ToJsonString(), Headers);
        Assert.Equal(problem == "approval" ? HttpStatusCode.Forbidden : HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(0, invoked);
    }

    [Fact]
    public async Task Expired_mixed_pause_cannot_resume_even_with_authentic_history()
    {
        var keys = new EphemeralDataProtectionProvider();
        var invoked = 0;
        void Configure(IServiceCollection services) => ConfigureMcp(services, () => invoked++).AddSingleton<IDataProtectionProvider>(keys);
        var payload = ProgramRequest(Chat, true);
        await using var first = await FixtureHost.StartAsync(_ => ReplyWithExpiry(true, "tool_use", "msg_expired", "2001-01-01T00:00:00Z",
            Parent, Call("host", HostedLookup), Call("client")), Configure);
        using var response = await first.PostAsync(Chat, payload.ToJsonString(), Headers);
        SaveClientResult(payload, GatewayTests.StreamParts(await GatewayTests.Success(response)).ToArray());
        await using var fresh = await FixtureHost.StartAsync(_ => throw new InvalidOperationException("Expired history must not reach Anthropic."), Configure);
        using var replay = await fresh.PostAsync(Chat, payload.ToJsonString(), Headers);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, replay.StatusCode);
        Assert.Contains("container has expired", await replay.Content.ReadAsStringAsync());
        Assert.Empty(fresh.Requests);
        Assert.Equal(1, invoked);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_resumed_native_program_does_not_accept_a_reused_call_id_or_a_parent_from_another_container(bool wrongContainer, bool skills)
    {
        var invoked = 0;
        var payload = ProgramRequest(Messages, false);
        payload["container"] = ContainerWithId(skills, wrongContainer ? "previous_container" : Container);
        payload["messages"]!.AsArray().Add(JsonNode.Parse($$"""{"role":"assistant","content":[{{Parent}},{{Call("prior")}}]}"""));
        payload["messages"]!.AsArray().Add(JsonNode.Parse("""{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_prior","content":"PL"}]}"""));
        await using var host = await FixtureHost.StartAsync(_ => Reply(false, "tool_use", "msg_invalid_continuation",
            Call(wrongContainer ? "new" : "prior", HostedLookup)), s => ConfigureMcp(s, () => invoked++));
        using var response = await host.PostAsync(Messages, payload.ToJsonString(), Headers);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(0, invoked);
        Assert.Single(host.Requests);
    }

    private static JsonNode ContainerWithId(bool skills, string id)
    {
        if (!skills) return JsonValue.Create(id)!;
        var container = JsonNode.Parse(SkillContainer)!;
        container["id"] = id;
        return container;
    }

    private static JsonObject ProgramRequest(string route, bool stream)
    {
        var request = GatewayTests.Request(route, Model, stream);
        if (route == Messages) request["tools"] = JsonNode.Parse($$"""[{{Code}},{{Mcp}},{{Lookup}}]""");
        else
        {
            request["tools"] = JsonNode.Parse($$"""[{{Mcp.Replace("input_schema", "inputSchema")}},{{Lookup.Replace("input_schema", "inputSchema")}}]""");
            request["providerMetadata"] = JsonNode.Parse($$$"""{"anthropic":{"max_tokens":128,"tools":[{{{Code}}}]}}""");
        }
        return request;
    }

    private static IServiceCollection ConfigureMcp(IServiceCollection services, Action invoke, bool allow = true, bool readOnly = true)
    {
        services.AddStreaikHostedTools();
        return services.AddSingleton(new HostedToolAccess((_, _, caller, _) => ValueTask.FromResult<McpEndpointAccess?>(
            caller == ToolCaller.Programmatic ? new() { ToolNames = new HashSet<string>(StringComparer.Ordinal) { "lookup" }, AllowUnreviewedResults = allow } : null),
            CreateMcpHandler: _ => new HostedToolTests.McpFixture(invoke,
                toolResult: """{"structuredContent":{"capital":"Warsaw"},"content":[{"type":"text","text":"Warsaw"}]}""",
                toolList: $$$"""{"tools":[{"name":"lookup","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":{{{(readOnly ? "true" : "false")}}}}}]}""")));
    }

    private static void SaveClientResult(JsonObject payload, JsonNode[] events)
    {
        var tool = Assert.Single(events, part => (string?)part["type"] == "tool-input-available" && (bool?)part["providerExecuted"] != true);
        var approval = Assert.Single(events, part => (string?)part["type"] == "tool-approval-request");
        var snapshot = Assert.Single(events, part => part["providerMetadata"]?["anthropic"]?["nativeMessagesStep"] is not null);
        payload["messages"]!.AsArray().Add(new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = new JsonArray(
            new JsonObject { ["type"] = "step-start" },
            new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "lookup", ["toolCallId"] = tool["toolCallId"]!.DeepClone(),
                ["state"] = "output-available", ["input"] = tool["input"]!.DeepClone(), ["output"] = "PL",
                ["callProviderMetadata"] = tool["providerMetadata"]!.DeepClone(),
                ["approval"] = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = true } },
            new JsonObject { ["type"] = "reasoning", ["text"] = "", ["providerMetadata"] = snapshot["providerMetadata"]!.DeepClone() }) });
    }

    private static string Call(string id, string name = "lookup") => JsonSerializer.Serialize(new { type = "tool_use", id = $"toolu_{id}", name,
        input = new { }, caller = new { type = "code_execution_20260120", tool_id = "srvtoolu_run" } });

    private static HttpResponseMessage Reply(bool stream, string stop, string id, params string[] blocks) =>
        ReplyWithExpiry(stream, stop, id, "2099-12-08T09:00:00Z", blocks);

    private static HttpResponseMessage ReplyWithExpiry(bool stream, string stop, string id, string expiry, params string[] blocks)
    {
        var container = new { id = Container, expires_at = expiry };
        var usage = new { input_tokens = 12, output_tokens = 10 };
        var content = blocks.Select(block => JsonNode.Parse(block)).ToArray();
        if (!stream) return FixtureHost.Json(JsonSerializer.Serialize(new { id, type = "message", role = "assistant", model = "test", usage,
            content, stop_reason = stop, container }));
        var frames = new List<string> { JsonSerializer.Serialize(new { type = "message_start", message = new
            { id, type = "message", role = "assistant", model = "test", usage, content = Array.Empty<object>(), stop_reason = (string?)null } }) };
        for (var index = 0; index < blocks.Length; index++)
        {
            frames.Add($$"""{"type":"content_block_start","index":{{index}},"content_block":{{blocks[index]}}}""");
            frames.Add($$"""{"type":"content_block_stop","index":{{index}}}""");
        }
        frames.Add(JsonSerializer.Serialize(new { type = "message_delta", delta = new { stop_reason = stop, container }, usage }));
        frames.Add("""{"type":"message_stop"}""");
        return FixtureHost.Sse(frames.ToArray());
    }
}
