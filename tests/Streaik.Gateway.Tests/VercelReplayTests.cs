using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Vercel.Security;

namespace Streaik.Gateway.Tests;

public sealed class VercelReplayTests
{
    private const string Route = "/api/chat";

    [Fact]
    public async Task Deferred_mcp_history_replays_on_a_fresh_gateway_from_saved_ui_parts()
    {
        const string model = "openai/test";
        var key = ("X-OpenAI-Key", "fixture-key");
        var prior = JsonNode.Parse("""
            [
              {"type":"reasoning","id":"rs_countries","summary":[],"encrypted_content":"opaque-reasoning"},
              {"type":"tool_search_call","id":"tsc_countries","execution":"server","call_id":null,"status":"completed","arguments":{"paths":["countries"]},"created_by":"fixture"},
              {"type":"tool_search_output","id":"tso_countries","execution":"server","call_id":null,"status":"completed","tools":[]},
              {"type":"mcp_list_tools","id":"mcpl_countries","server_label":"countries","tools":[{"name":"lookup","input_schema":{"type":"object"}}]},
              {"type":"mcp_call","id":"mcp_countries","server_label":"countries","name":"lookup","arguments":"{}","output":"NL","status":"completed"},
              {"type":"message","id":"msg_countries","role":"assistant","phase":"final_answer","status":"completed","content":[{"type":"output_text","text":"I found the country tools.","annotations":[]}]}
            ]
            """)!.AsArray();
        var request = GatewayTests.Request(Route, model, true);
        request["providerMetadata"] = JsonNode.Parse("""
            {"openai":{"tools":[{"type":"tool_search"},{"type":"mcp","server_label":"countries","server_url":"https://countries.example.test/mcp",
                "defer_loading":true,"allowed_tools":{"read_only":true},"require_approval":"never"}]}}
            """);
        JsonNode saved;
        await using (var first = await FixtureHost.StartAsync(_ => EndResponse(string.Join(',', prior.Select(item => item!.ToJsonString())))))
        {
            using var response = await first.PostAsync(Route, request.ToJsonString(), key);
            var wire = await GatewayTests.Success(response);
            var frames = wire.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal)).Select(line => JsonNode.Parse(line[6..])!).ToArray();
            var inputs = frames.Where(frame => (string?)frame["type"] == "tool-input-available").ToArray();
            Assert.Equal(new[] { "tool_search", "mcp_list_tools", "lookup" }, inputs.Select(input => (string?)input["toolName"]));
            Assert.DoesNotContain("tool-approval-request", wire);
            var parts = new JsonArray();
            foreach (var input in inputs)
            {
                var result = frames.Last(frame => (string?)frame["type"] == "tool-output-available" && JsonNode.DeepEquals(frame["toolCallId"], input["toolCallId"]));
                parts.Add(new JsonObject { ["type"] = "dynamic-tool", ["state"] = "output-available",
                    ["providerExecuted"] = input["providerExecuted"]!.DeepClone(), ["toolCallId"] = input["toolCallId"]!.DeepClone(),
                    ["toolName"] = input["toolName"]!.DeepClone(), ["input"] = input["input"]!.DeepClone(), ["output"] = result["output"]!.DeepClone(),
                    ["callProviderMetadata"] = input["providerMetadata"]!.DeepClone(), ["resultProviderMetadata"] = result["providerMetadata"]!.DeepClone() });
            }
            parts.Add(JsonNode.Parse("""{"type":"text","text":"I found the country tools."}"""));
            saved = JsonNode.Parse(new JsonObject { ["id"] = "saved", ["role"] = "assistant", ["parts"] = parts }.ToJsonString())!;
        }
        request["messages"]!.AsArray().Add(saved);
        request["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"next","role":"user","parts":[{"type":"text","text":"poland"}]}"""));
        await using var fresh = await FixtureHost.StartAsync();
        using var continuation = await fresh.PostAsync(Route, request.ToJsonString(), key);
        await GatewayTests.Success(continuation);
        var upstream = Assert.Single(fresh.Requests).Body!;
        Assert.False((bool?)upstream["store"]);
        Assert.Null(upstream["previous_response_id"]);
        var history = upstream["input"]!.AsArray();
        Assert.Equal(prior.Count + 2, history.Count);
        for (var i = 0; i < prior.Count; i++)
        {
            Assert.Equal((string?)prior[i]?["id"], (string?)history[i + 1]?["id"]);
            foreach (var field in prior[i]!.AsObject())
                Assert.True(JsonNode.DeepEquals(field.Value, history[i + 1]?[field.Key]), $"Field '{field.Key}' of '{prior[i]?["id"]}' changed.");
        }
        Assert.Equal("poland", (string?)history[^1]?["content"]?[0]?["text"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Hosted_tool_search_is_visible_and_replays_a_paired_native_call_and_output(bool itemEvents)
    {
        const string searchCall = """{"type":"tool_search_call","id":"tsc_1","execution":"server","call_id":null,"status":"completed","arguments":{"paths":["inventory"]}}""";
        const string searchOutput = """{"type":"tool_search_output","id":"tso_1","execution":"server","call_id":null,"status":"completed","tools":[{"type":"function","name":"lookup","defer_loading":true,"parameters":{"type":"object"}}]}""";
        var key = ("X-OpenAI-Key", "fixture-key");
        var request = GatewayTests.Request(Route, "openai/test", true);
        request["tools"] = JsonNode.Parse("""[{"name":"lookup","defer_loading":true,"inputSchema":{"type":"object"}}]""");
        request["providerMetadata"] = JsonNode.Parse("""{"openai":{"tools":[{"type":"tool_search","execution":"server"}]}}""");
        JsonObject saved;
        await using (var first = await FixtureHost.StartAsync(_ => itemEvents ? FixtureHost.Sse(
            $$"""{"type":"response.output_item.done","output_index":0,"item":{{searchCall}}}""",
            $$"""{"type":"response.output_item.done","output_index":1,"item":{{searchOutput}}}""",
            $$$"""{"type":"response.completed","response":{"id":"resp_search","model":"native","status":"completed","output":[{{{searchCall}}},{{{searchOutput}}}]}}""")
            : EndResponse($"{searchCall},{searchOutput}")))
        {
            using var response = await first.PostAsync(Route, request.ToJsonString(), key);
            var wire = await GatewayTests.Success(response);
            var input = GatewayTests.Part(wire, "tool-input-available");
            var output = GatewayTests.LastToolOutput(wire, input["toolCallId"]!.GetValue<string>());
            Assert.Equal("tool_search", (string?)input["toolName"]);
            Assert.Equal("tsc_1", (string?)input["toolCallId"]);
            Assert.Equal("tsc_1", (string?)output["toolCallId"]);
            Assert.True((bool?)input["providerExecuted"]);
            Assert.True((bool?)output["providerExecuted"]);
            Assert.DoesNotContain("tool-approval-request", wire);
            Assert.NotNull(output["providerMetadata"]?["openai"]?["responsesReplay"]?["items"]);
            saved = new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "tool_search", ["toolCallId"] = "tsc_1",
                ["providerExecuted"] = true, ["state"] = "output-available", ["input"] = input["input"]!.DeepClone(),
                ["output"] = output["output"]!.DeepClone(), ["callProviderMetadata"] = input["providerMetadata"]!.DeepClone(),
                ["resultProviderMetadata"] = output["providerMetadata"]!.DeepClone() };
            var tools = Assert.Single(first.Requests).Body!["tools"]!.AsArray();
            Assert.Contains(tools, tool => (string?)tool?["type"] == "tool_search" && (string?)tool?["execution"] == "server");
            Assert.Contains(tools, tool => (string?)tool?["name"] == "lookup" && (bool?)tool?["defer_loading"] == true);
        }

        request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "searched", ["role"] = "assistant", ["parts"] = new JsonArray(saved, saved.DeepClone()) });
        request["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"next","role":"user","parts":[{"type":"text","text":"Continue"}]}"""));
        await using var fresh = await FixtureHost.StartAsync();
        using var continuation = await fresh.PostAsync(Route, request.ToJsonString(), key);
        await GatewayTests.Success(continuation);
        var upstream = Assert.Single(fresh.Requests).Body!;
        Assert.False((bool?)upstream["store"]);
        Assert.Null(upstream["previous_response_id"]);
        var history = upstream["input"]!.AsArray();
        Assert.Equal(new[] { "message", "tool_search_call", "tool_search_output", "message" }, history.Select(item => (string?)item?["type"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(searchCall), history[1]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(searchOutput), history[2]));
    }

    [Fact]
    public async Task Approved_client_tool_search_replays_as_native_items_and_uses_the_request_catalog()
    {
        const string item = """{"type":"tool_search_call","id":"tsc_client","execution":"client","call_id":"call_search","status":"completed","arguments":{"goal":"stock"}}""";
        var key = ("X-OpenAI-Key", "fixture-key");
        var request = GatewayTests.Request(Route, "openai/test", true);
        request["tools"] = JsonNode.Parse("""[{"name":"lookup","defer_loading":true,"inputSchema":{"type":"object"}},{"name":"eager"}]""");
        request["providerMetadata"] = JsonNode.Parse("""{"openai":{"tools":[{"type":"tool_search","execution":"client","description":"Search","parameters":{"type":"object"}}]}}""");
        JsonObject invocation;
        await using (var host = await FixtureHost.StartAsync(_ => EndResponse(item)))
        {
            using var response = await host.PostAsync(Route, request.ToJsonString(), key);
            var wire = await GatewayTests.Success(response);
            var input = GatewayTests.Part(wire, "tool-input-available");
            var approval = GatewayTests.Part(wire, "tool-approval-request");
            Assert.Equal("call_search", (string?)input["toolCallId"]);
            Assert.Equal("call_search", (string?)approval["toolCallId"]);
            Assert.False((bool?)input["providerExecuted"]);
            var tools = Assert.Single(host.Requests).Body!["tools"]!.AsArray();
            Assert.DoesNotContain(tools, tool => (string?)tool?["name"] == "lookup");
            Assert.Contains(tools, tool => (string?)tool?["name"] == "eager");
            invocation = new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "tool_search", ["toolCallId"] = "call_search",
                ["state"] = "output-available", ["input"] = input["input"]!.DeepClone(), ["callProviderMetadata"] = input["providerMetadata"]!.DeepClone(),
                ["approval"] = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = true },
                ["output"] = JsonNode.Parse("""{"tools":[{"name":"lookup","parameters":{"untrusted":true}},{"name":"eager"},{"name":"unknown"}]}""") };
        }

        request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "searched", ["role"] = "assistant", ["parts"] = new JsonArray(invocation) });
        await using var fresh = await FixtureHost.StartAsync();
        using var continuation = await fresh.PostAsync(Route, request.ToJsonString(), key);
        await GatewayTests.Success(continuation);
        var history = Assert.Single(fresh.Requests).Body!["input"]!.AsArray();
        Assert.Equal(new[] { "message", "tool_search_call", "tool_search_output" }, history.Select(entry => (string?)entry?["type"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(item), history[1]));
        var result = history[2]!.AsObject();
        Assert.False(result.ContainsKey("id"));
        Assert.Equal("call_search", (string?)result["call_id"]);
        var loaded = Assert.Single(result["tools"]!.AsArray());
        Assert.Equal("lookup", (string?)loaded?["name"]);
        Assert.Equal("object", (string?)loaded?["parameters"]?["type"]);
        Assert.Null(loaded?["parameters"]?["untrusted"]);
    }

    [Fact]
    public async Task Client_tool_options_namespaces_and_approval_survive_the_Responses_bridge()
    {
        var request = GatewayTests.Request(Route, "openai/test", true);
        request["tools"] = JsonNode.Parse("""[{"name":"ordinary","inputSchema":{"type":"object"},"allowed_callers":["programmatic"],"defer_loading":true}]""");
        request["providerMetadata"] = JsonNode.Parse("""
            {"openai":{"tools":[{"type":"namespace","name":"inventory","description":"Inventory tools",
            "tools":[{"type":"function","name":"lookup","parameters":{"type":"object"},"allowed_callers":["direct"]}]}]}}
            """);
        var key = ("X-OpenAI-Key", "fixture-key");
        JsonNode metadata;
        JsonNode approvalId;
        await using (var host = await FixtureHost.StartAsync(_ => EndResponse("""
            {"type":"function_call","id":"fc_1","call_id":"call_1","name":"lookup","namespace":"inventory","arguments":"{}"}
            """)))
        {
            using var response = await host.PostAsync(Route, request.ToJsonString(), key);
            var wire = await GatewayTests.Success(response);
            var input = GatewayTests.Part(wire, "tool-input-available");
            var approval = GatewayTests.Part(wire, "tool-approval-request");
            Assert.Equal("call_1", (string?)approval["toolCallId"]);
            approvalId = approval["approvalId"]!.DeepClone();
            Assert.Equal("inventory", (string?)input["toolMetadata"]?["namespace"]);
            metadata = input["toolMetadata"]!.DeepClone();
            var tools = Assert.Single(host.Requests).Body!["tools"]!.AsArray();
            Assert.Equal("programmatic", (string?)tools[0]?["allowed_callers"]?[0]);
            Assert.True(tools[0]!["defer_loading"]!.GetValue<bool>());
            Assert.Equal("direct", (string?)tools[1]?["tools"]?[0]?["allowed_callers"]?[0]);
        }

        var invocation = JsonNode.Parse("""
            {"type":"dynamic-tool","toolName":"lookup","toolCallId":"call_1","state":"output-available","input":{},"output":{"ok":true}}
            """)!;
        invocation["toolMetadata"] = metadata;
        invocation["approval"] = new JsonObject { ["id"] = approvalId, ["approved"] = true };
        request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "reply", ["role"] = "assistant", ["parts"] = new JsonArray(invocation) });
        await using var replay = await FixtureHost.StartAsync();
        using var continuation = await replay.PostAsync(Route, request.ToJsonString(), key);
        await GatewayTests.Success(continuation);
        var upstream = Assert.Single(replay.Requests).Body!["input"]!.AsArray();
        var call = Assert.Single(upstream, item => (string?)item?["type"] == "function_call");
        Assert.Equal("inventory", (string?)call?["namespace"]);
        Assert.Equal("call_1", (string?)call?["call_id"]);
        Assert.Contains(upstream, item => (string?)item?["type"] == "function_call_output" && (string?)item?["call_id"] == "call_1");
    }

    [Theory]
    [InlineData(null, """["reasoning.encrypted_content"]""", true)]
    [InlineData("""["file_search_call.results","reasoning.encrypted_content"]""", """["file_search_call.results","reasoning.encrypted_content"]""", true)]
    [InlineData("[]", "[]", false)]
    [InlineData("""["file_search_call.results"]""", """["file_search_call.results"]""", false)]
    [InlineData("null", null, false)]
    public async Task OpenAI_encrypted_reasoning_include_controls_stream_metadata_and_history(string? requested, string? expected, bool enabled)
    {
        var request = GatewayTests.Request(Route, "openai/test", true);
        if (requested is not null)
            request["providerMetadata"] = new JsonObject { ["openai"] = new JsonObject { ["include"] = JsonNode.Parse(requested) } };

        request["messages"]!.AsArray().Add(JsonNode.Parse("""
            {"id":"old_reply","role":"assistant","parts":[{"type":"reasoning","text":"Previous summary",
              "providerMetadata":{"openai":{"nativeItem":{"type":"reasoning","id":"rs_old","summary":[],"encrypted_content":"old_opaque"}}}},
              {"type":"text","text":"Previous reply"}]}
            """));
        request["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"next","role":"user","parts":[{"type":"text","text":"Continue"}]}"""));

        // Even if the provider returns encrypted content unasked, don't retain it while opted out.
        await using var host = await FixtureHost.StartAsync(_ => EndResponse("""
            {"type":"reasoning","id":"rs_new","summary":[{"type":"summary_text","text":"Visible summary"}],"encrypted_content":"new_opaque"}
            """));
        using var response = await host.PostAsync(Route, request.ToJsonString(), ("X-OpenAI-Key", "fixture-key"));
        var wire = await GatewayTests.Success(response);
        Assert.Equal("Visible summary", (string?)GatewayTests.Part(wire, "reasoning-delta")["delta"]);
        var reasoningEnd = GatewayTests.Part(wire, "reasoning-end");
        Assert.Equal(enabled ? "new_opaque" : null, (string?)reasoningEnd["providerMetadata"]?["openai"]?["nativeItem"]?["encrypted_content"]);
        if (!enabled) Assert.DoesNotContain("new_opaque", wire);

        var upstream = Assert.Single(host.Requests).Body!;
        Assert.True(JsonNode.DeepEquals(expected is null ? null : JsonNode.Parse(expected), upstream["include"]));
        Assert.Equal(enabled, upstream["input"]!.AsArray().Any(item => (string?)item?["encrypted_content"] == "old_opaque"));
    }

    [Fact]
    public async Task Ordinary_OpenAI_output_replays_in_order_from_UI_metadata_without_stored_responses()
    {
        const string output = """
            {"type":"message","id":"msg_note","role":"assistant","status":"completed","phase":"commentary","content":[{"type":"output_text","text":"Checking","annotations":[]}]},
            {"type":"reasoning","id":"rs_ordered","summary":[],"encrypted_content":"opaque_ordered"},
            {"type":"message","id":"msg_final","role":"assistant","status":"completed","phase":"final_answer","content":[{"type":"output_text","text":"Done","annotations":[]}]}
            """;
        var request = GatewayTests.Request(Route, "openai/test", true);
        request["reasoning"] = "high";
        request["providerMetadata"] = JsonNode.Parse("""{"openai":{"include":["reasoning.encrypted_content","message.output_text.logprobs"],"reasoning":{"context":"all_turns"}}}""");
        var key = ("X-OpenAI-Key", "fixture-key");
        JsonNode metadata;
        await using (var first = await FixtureHost.StartAsync(_ => EndResponse(output.ReplaceLineEndings(string.Empty))))
        {
            using var response = await first.PostAsync(Route, request.ToJsonString(), key);
            var wire = await GatewayTests.Success(response);
            metadata = GatewayTests.Part(wire, "text-end")["providerMetadata"]!.DeepClone();
            Assert.Equal("commentary", (string?)metadata["openai"]?["nativeItem"]?["phase"]);
            var items = metadata["openai"]?["responsesReplay"]?["items"]!.AsArray();
            Assert.Equal(new[] { "msg_note", "rs_ordered", "msg_final" }, items!.Select(item => (string?)item?["id"]));
        }

        // The browser stores this metadata as JSON and can submit it to a fresh gateway.
        request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "reply", ["role"] = "assistant", ["parts"] = new JsonArray(
            new JsonObject { ["type"] = "text", ["text"] = "Checking", ["providerMetadata"] = metadata }) });
        request["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"next","role":"user","parts":[{"type":"text","text":"Follow up"}]}"""));
        await using var fresh = await FixtureHost.StartAsync();
        using var continuation = await fresh.PostAsync(Route, request.ToJsonString(), key);
        await GatewayTests.Success(continuation);
        var upstream = Assert.Single(fresh.Requests).Body!;
        Assert.False((bool?)upstream["store"]);
        Assert.Null(upstream["previous_response_id"]);
        Assert.Null(upstream["conversation"]);
        Assert.Equal("high", (string?)upstream["reasoning"]?["effort"]);
        Assert.Equal("all_turns", (string?)upstream["reasoning"]?["context"]);
        Assert.Equal("message.output_text.logprobs", (string?)upstream["include"]?[1]);
        var native = upstream["input"]!.AsArray().Where(item => item?["id"] is not null).ToArray();
        Assert.Equal(new[] { "msg_note", "rs_ordered", "msg_final" }, native.Select(item => (string?)item?["id"]));
        Assert.Equal("commentary", (string?)native[0]?["phase"]);
        Assert.Equal("opaque_ordered", (string?)native[1]?["encrypted_content"]);
        Assert.Equal("final_answer", (string?)native[2]?["phase"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenAI_compaction_is_a_saved_provider_activity_and_only_automatic_replay_is_pruned(bool automatic)
    {
        const string older = """{"type":"compaction","id":"cmp_old","encrypted_content":"old-checkpoint"}""";
        const string newest = """{"type":"compaction","id":"cmp_new","encrypted_content":"new-checkpoint","future_marker":true}""";
        const string config = """{"type":"configuration_update","reasoning":{"effort":"high"},"text":{"format":{"type":"text"}},"future_update":0}""";
        const string terminal = $$$"""{"type":"response.completed","response":{"id":"resp_compaction","model":"test","status":"completed","output":[{{{older}}},{{{newest}}},{{{config}}}]}}""";
        var key = ("X-OpenAI-Key", "fixture-key");
        var request = GatewayTests.Request(Route, "openai/test", true);
        if (automatic) request["providerMetadata"] = JsonNode.Parse("""{"openai":{"context_management":[{"type":"compaction","compact_threshold":1000}],"include":[]}}""");
        var messages = request["messages"]!.AsArray();
        messages.Insert(0, JsonNode.Parse("""{"id":"instructions","role":"system","parts":[{"type":"text","text":"Current instructions"}]}"""));

        await using var first = await FixtureHost.StartAsync(_ => FixtureHost.Sse(
            $$$"""{"type":"response.output_item.added","output_index":0,"item":{{{older}}}}""",
            $$$"""{"type":"response.output_item.done","output_index":0,"item":{{{older}}}}""", terminal));
        using var response = await first.PostAsync(Route, request.ToJsonString(), key);
        var wire = await GatewayTests.Success(response);
        var calls = GatewayTests.StreamParts(wire).Where(part => (string?)part["type"] == "tool-input-available").ToArray();
        var results = GatewayTests.StreamParts(wire).Where(part => (string?)part["type"] == "tool-output-available").ToArray();
        Assert.Equal(new[] { "openai-compaction:cmp_old", "openai-compaction:cmp_new" }, calls.Select(part => (string?)part["toolCallId"]));
        Assert.Equal(calls.Select(part => (string?)part["toolCallId"]), results.Select(part => (string?)part["toolCallId"]));
        Assert.All(calls, part => { Assert.True((bool?)part["providerExecuted"]); Assert.Equal("openai_compaction", (string?)part["toolName"]); });
        Assert.All(results, part => { Assert.True((bool?)part["providerExecuted"]); Assert.Equal("completed", (string?)part["output"]?["status"]); });
        var snapshot = results[0]["providerMetadata"]!["openai"]!["responsesReplay"]!;
        Assert.Equal(automatic, (bool?)snapshot["automaticCompaction"] == true);
        Assert.Equal(3, snapshot["items"]!.AsArray().Count);
        Assert.False(wire.Contains("tool-approval-request", StringComparison.Ordinal));

        var storedParts = new JsonArray(calls.Select((call, index) => (JsonNode)new JsonObject
        {
            ["type"] = "dynamic-tool", ["state"] = "output-available", ["providerExecuted"] = true,
            ["toolCallId"] = call["toolCallId"]!.DeepClone(), ["toolName"] = call["toolName"]!.DeepClone(),
            ["input"] = call["input"]!.DeepClone(), ["callProviderMetadata"] = call["providerMetadata"]!.DeepClone(),
            ["output"] = results[index]["output"]!.DeepClone(), ["resultProviderMetadata"] = results[index]["providerMetadata"]?.DeepClone()
        }).ToArray());
        messages.Add(new JsonObject { ["id"] = "saved", ["role"] = "assistant", ["parts"] = storedParts });
        messages.Add(JsonNode.Parse("""{"id":"next","role":"user","parts":[{"type":"text","text":"Continue"}]}"""));
        // Turning automatic compaction off does not invalidate a previously generated checkpoint.
        request.Remove("providerMetadata");
        await using var fresh = await FixtureHost.StartAsync();
        using var followup = await fresh.PostAsync(Route, request.ToJsonString(), key);
        await GatewayTests.Success(followup);
        var input = Assert.Single(fresh.Requests).Body!["input"]!.AsArray();
        Assert.Equal(automatic ? 4 : 6, input.Count);
        Assert.Equal("system", (string?)input[0]!["role"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(newest), input[^3]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(config), input[^2]));
        Assert.Equal("Continue", (string?)input[^1]!["content"]![0]!["text"]);
        Assert.DoesNotContain("function_call", input.ToJsonString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Raw_Responses_preserves_the_native_compaction_contract_and_caller_window(bool stream)
    {
        const string checkpoint = """{"type":"compaction","id":"cmp_native","encrypted_content":"native-checkpoint"}""";
        const string config = """{"type":"configuration_update","reasoning":{"effort":"high"},"future_update":false}""";
        const string output = $$$"""{"id":"resp_compact","model":"test","status":"completed","output":[{{{checkpoint}}},{{{config}}}]}""";
        await using var host = await FixtureHost.StartAsync(_ => stream ? FixtureHost.Sse(
            $$$"""{"type":"response.output_item.done","output_index":0,"item":{{{checkpoint}}}}""",
            $$$"""{"type":"response.completed","response":{{{output}}}}""") : FixtureHost.Json(output));
        using var response = await host.PostAsync("/v1/responses",
            $$$"""{"model":"openai/test","stream":{{{(stream ? "true" : "false")}}},"input":[{"role":"user","content":"retain me"},{{{checkpoint}}},{{{config}}}]}""",
            ("X-OpenAI-Key", "fixture-key"));
        var wire = await GatewayTests.Success(response);
        var result = stream ? GatewayTests.Part(wire, "response.completed")["response"]! : JsonNode.Parse(wire)!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(checkpoint), result["output"]![0]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(config), result["output"]![1]));
        Assert.DoesNotContain("tool-input-available", wire);
        var upstream = Assert.Single(host.Requests).Body!["input"]!.AsArray();
        Assert.Equal(3, upstream.Count);
        Assert.Equal("retain me", (string?)upstream[0]!["content"]);
    }

    [Theory]
    [InlineData("anthropic", "server_tool_use", "srv_1")]
    [InlineData("openai", "file_search_call", "fs_1")]
    public async Task Provider_executed_handles_survive_fresh_host_without_becoming_client_calls(string provider, string type, string id)
    {
        var headers = GatewayTests.ChatHeaders(provider, ($"X-{provider}-Key", "fixture-key"));
        var initial = GatewayTests.Request(Route, $"{provider}/test", true);
        initial["tools"] = JsonNode.Parse("""[{"name":"lookup"}]""");
        JsonNode providerPart;
        await using (var first = await FixtureHost.StartAsync(_ => ToolStream(provider)))
        {
            using var response = await first.PostAsync(Route, initial.ToJsonString(), headers);
            var sse = await GatewayTests.Success(response);
            var input = GatewayTests.Part(sse, "tool-input-available");
            var output = GatewayTests.Part(sse, "tool-output-available");
            Assert.Equal(id, input["toolCallId"]!.GetValue<string>());
            Assert.Equal(id, output["toolCallId"]!.GetValue<string>());
            Assert.True(input["providerExecuted"]!.GetValue<bool>());
            Assert.True(output["providerExecuted"]!.GetValue<bool>());
            Assert.DoesNotContain("tool-approval-request", sse);
            providerPart = new JsonObject { ["type"] = "dynamic-tool", ["toolCallId"] = id,
                ["toolName"] = input["toolName"]!.DeepClone(), ["providerExecuted"] = true, ["state"] = "output-available",
                ["input"] = input["input"]!.DeepClone(), ["output"] = output["output"]!.DeepClone(),
                ["callProviderMetadata"] = input["providerMetadata"]!.DeepClone(), ["resultProviderMetadata"] = output["providerMetadata"]!.DeepClone() };
        }
        initial["messages"]!.AsArray().Add(new JsonObject { ["id"] = "assistant_2", ["role"] = "assistant", ["parts"] = new JsonArray(providerPart,
            JsonNode.Parse("""{"type":"dynamic-tool","toolName":"lookup","toolCallId":"client_1","state":"output-available","input":{"n":5},"output":{"ok":true},"approval":{"id":"review_1","approved":true}}""")) });
        initial["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"user_2","role":"user","parts":[{"type":"text","text":"next"}]}"""));

        await using var fresh = await FixtureHost.StartAsync();
        using var replay = await fresh.PostAsync(Route, initial.ToJsonString(), headers);
        await GatewayTests.Success(replay);
        var actual = Assert.Single(fresh.Requests).Body!;
        var blocks = provider == "openai" ? actual["input"]!.AsArray().OfType<JsonObject>().ToList()
            : actual["messages"]!.AsArray().SelectMany(message => message!["content"]!.AsArray()).OfType<JsonObject>().ToList();
        Assert.Contains(blocks, block => block["type"]?.GetValue<string>() == type && block["id"]?.GetValue<string>() == id);
        Assert.Contains(blocks, block => (block["id"] ?? block["call_id"])?.GetValue<string>() == "client_1");
        Assert.DoesNotContain(blocks, block => block["type"]?.GetValue<string>() is "tool_use" or "function_call"
            && (block["id"] ?? block["call_id"])?.GetValue<string>() == id);

        var other = provider == "openai" ? "anthropic" : "openai";
        initial["model"] = $"{other}/test";
        if (other == "anthropic") initial["maxOutputTokens"] = 500;
        using var switched = await fresh.PostAsync(Route, initial.ToJsonString(), GatewayTests.ChatHeaders(other, ($"X-{other}-Key", "other-key")));
        await GatewayTests.Success(switched);
        Assert.DoesNotContain(id, fresh.Requests.Last().Body!.ToJsonString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provider_execution_consent_is_not_exposed_or_granted_by_api_chat(bool signing)
    {
        const string secret = "integration-test-only-approval-secret";
        var key = ("X-OpenAI-Key", "fixture-key");
        var initial = GatewayTests.Request(Route, "openai/test", true);
        await using var host = await FixtureHost.StartAsync(_ => EndResponse("""
            {"type":"mcp_approval_request","id":"mcpr_1","server_label":"fixture","name":"lookup","arguments":"{\"n\":1}"}
            """), Signing(signing, secret));
        using var response = await host.PostAsync(Route, initial.ToJsonString(), key);
        var sse = await GatewayTests.Success(response);
        Assert.DoesNotContain("tool-approval-request", sse);
        Assert.DoesNotContain("tool-input-available", sse);
        Assert.Contains("provider tool requires execution approval", GatewayTests.Part(sse, "error")["errorText"]!.GetValue<string>());

        initial["messages"]!.AsArray().Add(JsonNode.Parse("""
            {"role":"assistant","id":"reply","parts":[{"type":"dynamic-tool","toolCallId":"mcpr_1","toolName":"lookup",
              "state":"approval-responded","providerExecuted":true,"input":{"n":1},"approval":{"id":"mcpr_1","approved":true}}]}
            """));
        using var replay = await host.PostAsync(Route, initial.ToJsonString(), key);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("openai", true, true)]
    [InlineData("openai", false, true)]
    [InlineData("openai", true, false)]
    [InlineData("openai", false, false)]
    [InlineData("anthropic", true, true)]
    [InlineData("anthropic", false, true)]
    [InlineData("anthropic", true, false)]
    [InlineData("anthropic", false, false)]
    public async Task Client_result_review_only_releases_approved_output_with_or_without_signing(string provider, bool approved, bool signing)
    {
        const string secret = "integration-test-only-client-result-secret";
        const string output = "fixture-private-tool-result";
        var headers = GatewayTests.ChatHeaders(provider, ($"X-{provider}-Key", "fixture-key"));
        var request = ReviewRequest(provider);
        JsonObject reviewed;
        await using (var first = await FixtureHost.StartAsync(_ => ClientToolStream(provider), Signing(signing, secret)))
        {
            using var response = await first.PostAsync(Route, request.ToJsonString(), headers);
            var stream = await GatewayTests.Success(response);
            var call = GatewayTests.Part(stream, "tool-input-available");
            var approval = GatewayTests.Part(stream, "tool-approval-request");
            Assert.Equal(call["toolCallId"]!.GetValue<string>(), approval["toolCallId"]!.GetValue<string>());
            Assert.False(call["providerExecuted"]!.GetValue<bool>());
            var decision = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = approved };
            if (signing)
            {
                Assert.StartsWith("v1.", approval["signature"]!.GetValue<string>());
                decision["signature"] = approval["signature"]!.DeepClone();
            }
            else Assert.Null(approval["signature"]);
            Assert.DoesNotContain("tool-output-available", stream);
            reviewed = new JsonObject { ["type"] = "dynamic-tool", ["toolCallId"] = call["toolCallId"]!.DeepClone(),
                ["toolName"] = call["toolName"]!.DeepClone(), ["input"] = call["input"]!.DeepClone(), ["providerExecuted"] = false,
                ["state"] = approved ? "output-available" : "approval-responded", ["output"] = output,
                ["approval"] = decision };
        }
        request["messages"]!.AsArray().Add(new JsonObject { ["role"] = "assistant", ["id"] = "tool-review", ["parts"] = new JsonArray(reviewed) });
        await using var fresh = await FixtureHost.StartAsync(configure: Signing(signing, secret));
        using var replay = await fresh.PostAsync(Route, request.ToJsonString(), headers);
        await GatewayTests.Success(replay);
        var upstream = Assert.Single(fresh.Requests).Body!.ToJsonString();
        Assert.Contains(provider == "openai" ? "function_call_output" : "tool_result", upstream);
        if (approved) Assert.Contains(output, upstream);
        else
        {
            Assert.DoesNotContain(output, upstream);
            Assert.Contains("The user declined to run this tool.", upstream);
        }

        var decisionForReplay = reviewed["approval"]!.DeepClone();
        reviewed.Remove("approval");
        using var missing = await fresh.PostAsync(Route, request.ToJsonString(), headers);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        reviewed["approval"] = decisionForReplay;
        if (signing)
        {
            reviewed["input"]!["n"] = 2;
            using var tampered = await fresh.PostAsync(Route, request.ToJsonString(), headers);
            Assert.Equal(HttpStatusCode.BadRequest, tampered.StatusCode);
            reviewed["input"]!["n"] = 1;
            ((JsonObject)reviewed["approval"]!).Remove("signature");
            using var unsigned = await fresh.PostAsync(Route, request.ToJsonString(), headers);
            Assert.Equal(HttpStatusCode.BadRequest, unsigned.StatusCode);
        }
        Assert.Single(fresh.Requests);
    }

    [Fact]
    public async Task A_registered_signer_without_a_subject_does_not_downgrade_to_unsigned()
    {
        await using var host = await FixtureHost.StartAsync(configure: s => s.AddScoped<ToolApprovalSigner>(_ => null!));
        using var reply = await host.PostAsync(Route, ReviewRequest("openai").ToJsonString(), ("X-OpenAI-Key", "fixture-key"));
        Assert.Equal(HttpStatusCode.BadRequest, reply.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Anthropic_client_tool_search_replays_only_approved_deferred_references(bool approved)
    {
        const string secret = "integration-test-only-search-review-secret";
        var key = ("X-Anthropic-Key", "fixture-key");
        var request = GatewayTests.Request(Route, "anthropic/test", true);
        request["tools"] = JsonNode.Parse("""[{"name":"client_tool_search"},{"name":"lookup","defer_loading":true},{"name":"eager"}]""");
        request["providerMetadata"] = JsonNode.Parse("""{"anthropic":{"tools":[{"type":"web_fetch_20260318","name":"web_fetch"}]}}""");
        JsonNode reviewed;
        await using (var first = await FixtureHost.StartAsync(_ => FixtureHost.Sse(FixtureHost.MessageStart,
            """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_search","name":"client_tool_search","input":{}}}""",
            """{"type":"content_block_stop","index":0}""", FixtureHost.MessageDelta, FixtureHost.MessageStop), Signing(true, secret)))
        {
            using var response = await first.PostAsync(Route, request.ToJsonString(), key, GatewayTests.AnthropicVersion, ("anthropic-beta", "fixture-beta"));
            var stream = await GatewayTests.Success(response);
            var input = GatewayTests.Part(stream, "tool-input-available");
            var review = GatewayTests.Part(stream, "tool-approval-request");
            Assert.Equal("client_tool_search", (string?)input["toolName"]);
            Assert.Equal("toolu_search", (string?)review["toolCallId"]);
            var sent = Assert.Single(first.Requests);
            Assert.Equal("fixture-beta,advanced-tool-use-2025-11-20", sent.Headers["anthropic-beta"]);
            Assert.Null(sent.Body!["tools"]![0]!["defer_loading"]);
            Assert.True((bool?)sent.Body["tools"]![1]!["defer_loading"]);
            Assert.Equal("web_fetch", (string?)sent.Body["tools"]![3]!["name"]);
            reviewed = new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "client_tool_search", ["toolCallId"] = "toolu_search",
                ["state"] = approved ? "output-available" : "approval-responded", ["providerExecuted"] = false, ["input"] = input["input"]!.DeepClone(),
                ["approval"] = new JsonObject { ["id"] = review["approvalId"]!.DeepClone(), ["approved"] = approved,
                    ["signature"] = review["signature"]!.DeepClone() },
                ["output"] = JsonNode.Parse("""{"structuredContent":{"selectedTools":[{"name":"lookup"},{"name":"lookup"},{"name":"eager"},{"name":"unknown"}]},"content":[]}""") };
        }
        request["messages"]!.AsArray().Add(new JsonObject { ["role"] = "assistant", ["id"] = "replay", ["parts"] = new JsonArray(reviewed) });
        request["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"follow-up","role":"user","parts":[{"type":"text","text":"Continue"}]}"""));
        await using var fresh = await FixtureHost.StartAsync(configure: Signing(true, secret));
        using var replay = await fresh.PostAsync(Route, request.ToJsonString(), key, GatewayTests.AnthropicVersion);
        await GatewayTests.Success(replay);
        var blocks = Assert.Single(fresh.Requests).Body!["messages"]!.AsArray().SelectMany(m => m!["content"]!.AsArray());
        var result = Assert.Single(blocks, part => (string?)part?["type"] == "tool_result");
        Assert.Equal("toolu_search", (string?)result?["tool_use_id"]);
        if (approved)
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""[{"type":"tool_reference","tool_name":"lookup"}]"""), result?["content"]));
        else Assert.Contains("declined", (string?)result?["content"]);
    }

    private static Action<IServiceCollection>? Signing(bool enabled, string secret)
        => enabled ? services => services.AddSingleton(new ToolApprovalSigner(secret)) : null;

    private static JsonObject ReviewRequest(string provider)
    {
        var request = GatewayTests.Request(Route, $"{provider}/test", true);
        request["tools"] = JsonNode.Parse("""[{"name":"lookup","inputSchema":{"type":"object"}}]""");
        return request;
    }

    private static HttpResponseMessage ClientToolStream(string provider) => provider == "openai"
        ? EndResponse("""{"type":"function_call","id":"fc_1","call_id":"client_1","name":"lookup","arguments":"{\"n\":1}"}""")
        : FixtureHost.Sse(FixtureHost.MessageStart,
            """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"client_1","name":"lookup","input":{}}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"n\":1}"}}""",
            """{"type":"content_block_stop","index":0}""", FixtureHost.MessageDelta, FixtureHost.MessageStop);

    private static HttpResponseMessage ToolStream(string provider) => provider == "openai"
        ? EndResponse("""{"type":"file_search_call","id":"fs_1","status":"completed","queries":["test"],"results":[]}""")
        : FixtureHost.Sse(FixtureHost.MessageStart,
            """{"type":"content_block_start","index":0,"content_block":{"type":"server_tool_use","id":"srv_1","name":"web_search","input":{}}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"query\":\"test\"}"}}""",
            """{"type":"content_block_stop","index":0}""",
            """{"type":"content_block_start","index":1,"content_block":{"type":"web_search_tool_result","tool_use_id":"srv_1","content":[]}}""",
            """{"type":"content_block_stop","index":1}""", FixtureHost.MessageDelta, FixtureHost.MessageStop);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Apply_patch_returns_a_native_output_for_the_approved_or_declined_call(bool approved)
    {
        const string item = """{"type":"apply_patch_call","id":"apc_notes","call_id":"call_notes","status":"completed","operation":{"type":"create_file","path":"notes.md","diff":"+Hello"}}""";
        var key = ("X-OpenAI-Key", "fixture-key");
        var request = GatewayTests.Request(Route, "openai/gpt-5.1", true);
        request["providerMetadata"] = JsonNode.Parse("""{"openai":{"tools":[{"type":"apply_patch"}]}}""");
        await using var host = await FixtureHost.StartAsync(upstream => upstream.Body!["input"]!.AsArray().Count == 1
            ? EndResponse(item) : FixtureHost.Reply(upstream));
        using var response = await host.PostAsync(Route, request.ToJsonString(), key);
        var wire = await GatewayTests.Success(response);
        var frames = wire.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal)).Select(line => JsonNode.Parse(line[6..])!).ToArray();
        var call = Assert.Single(frames, frame => (string?)frame["type"] == "tool-input-available");
        Assert.Equal("apply_patch", (string?)call["toolName"]);
        Assert.Equal("call_notes", (string?)call["toolCallId"]);
        Assert.Equal("apc_notes", (string?)call["providerMetadata"]?["openai"]?["itemId"]);
        var approval = Assert.Single(frames, frame => (string?)frame["type"] == "tool-approval-request");
        request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "reply", ["role"] = "assistant", ["parts"] = new JsonArray(new JsonObject {
            ["type"] = "dynamic-tool", ["toolName"] = "apply_patch", ["toolCallId"] = "call_notes", ["providerExecuted"] = false,
            ["state"] = approved ? "output-available" : "approval-responded", ["input"] = call["input"]!.DeepClone(),
            ["callProviderMetadata"] = call["providerMetadata"]!.DeepClone(),
            ["approval"] = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = approved,
                ["signature"] = approval["signature"]?.DeepClone() },
            ["output"] = JsonNode.Parse("""{"status":"completed","output":"Created notes.md."}""") }) });
        using var continuation = await host.PostAsync(Route, request.ToJsonString(), key);
        await GatewayTests.Success(continuation);
        var input = host.Requests.Last().Body!["input"]!.AsArray();
        Assert.Equal(new[] { "message", "apply_patch_call", "apply_patch_call_output" }, input.Select(node => (string?)node?["type"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(item), input[1]));
        Assert.Equal("call_notes", (string?)input[2]?["call_id"]);
        Assert.Equal(approved ? "completed" : "failed", (string?)input[2]?["status"]);
        Assert.Equal(approved ? "Created notes.md." : "The user declined to run this tool.", (string?)input[2]?["output"]);
    }

    private static HttpResponseMessage EndResponse(string item) => FixtureHost.Sse(
        $$$"""{"type":"response.completed","response":{"id":"resp_tools","model":"native","status":"completed","created_at":1700000000,"output":[{{{item}}}]}}""");
}
