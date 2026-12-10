using System.Text.Json;
using System.Text.Json.Nodes;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Tools;
using Streaik.Vercel.Security;

namespace Streaik.Gateway.Tests;

public sealed class AsyncToolTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Api_chat_infers_client_wait_from_tool_definitions_and_requires_signed_approval_on_replay(bool anthropic)
    {
        var provider = anthropic ? "anthropic" : "openai";
        var dialect = anthropic ? "messages" : "responses";
        var model = $"{provider}/test";
        var rounds = 0;
        var arguments = anthropic ? "{}" : "{\"task_handle\":\"lookup_1\"}";
        var call = anthropic ? JsonNode.Parse("""{"type":"tool_use","id":"call_1","name":"lookup","input":{}}""")!
            : JsonSerializer.SerializeToNode(new { type = "function_call", id = "fc_1", call_id = "call_1", name = "lookup", arguments, @async = true, status = "completed" })!;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            var body = request.Body!;
            var tools = body["tools"]!.AsArray();
            var lookup = Assert.Single(tools, tool => (string?)tool?["name"] == "lookup")!;
            Assert.False(body.AsObject().ContainsKey("clientAsync"));
            if (anthropic)
            {
                Assert.Null(lookup["async"]);
                Assert.Contains(tools, tool => (string?)tool?["type"] == "wait_20261101");
            }
            else
            {
                Assert.True((bool?)lookup["async"]);
                Assert.False((bool?)body["store"]);
                Assert.Null(body["previous_response_id"]);
            }
            var first = ++rounds == 1;
            if (!first)
            {
                var input = body[anthropic ? "messages" : "input"]!.AsArray();
                var result = anthropic ? input[^1]!["content"]![0] : input[^1];
                Assert.Equal("call_1", (string?)result![anthropic ? "tool_use_id" : "call_id"]);
                Assert.Equal(anthropic ? "running" : null, (string?)result["status"]);
            }
            if (!anthropic)
                return FixtureHost.Sse(JsonSerializer.Serialize(new { type = "response.completed", sequence_number = 0,
                    response = new { id = $"resp_{rounds}", status = "completed", model = "test", output = first ? new[] { call } : [] } }));
            return FixtureHost.Sse(
                """{"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"test","content":[],"usage":{"input_tokens":2,"output_tokens":0}}}""",
                JsonSerializer.Serialize(new { type = "content_block_start", index = 0, content_block = first ? call : JsonNode.Parse("""{"type":"text","text":"Done."}""") }),
                """{"type":"content_block_stop","index":0}""",
                JsonSerializer.Serialize(new { type = "message_delta", delta = new { stop_reason = first ? "tool_use" : "end_turn" }, usage = new { output_tokens = 2 } }),
                """{"type":"message_stop"}""");
        }, services => services.AddSingleton(new ToolApprovalSigner("async-tool-fixture-only")));

        var request = JsonNode.Parse($$$"""
            {"id":"async","model":"{{{model}}}","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Look it up"}]}],
             "tools":[{"name":"lookup","inputSchema":{"type":"object"}}]}
            """)!.AsObject();
        if (anthropic) request["providerMetadata"] = JsonNode.Parse("""{"anthropic":{"max_tokens":1024,"tools":[{"type":"wait_20261101","name":"wait"}]}}""");
        else
        {
            request["tools"]![0]!["async"] = true;
            request["tools"]!.AsArray().Add(JsonNode.Parse("""
                {"name":"wait_for_tasks","inputSchema":{"type":"object","properties":{"task_handles":{"type":"array","items":{"type":"string"}}},"required":["task_handles"]}}
                """));
        }
        var headers = new[] { ($"x-{provider}-key", "fixture-key"), ("anthropic-version", "2026-10-21") };
        using var firstReply = await host.PostAsync("/api/chat", request.ToJsonString(), headers);
        var wire = await GatewayTests.Success(firstReply);
        var inputPart = GatewayTests.Part(wire, "tool-input-available");
        var ticket = GatewayTests.Part(wire, "tool-approval-request");
        var captured = GatewayTests.Part(wire, "message-metadata")["messageMetadata"]!["streaikNativeAsyncTurn"]!["items"]!;
        var replay = anthropic ? new JsonArray(new JsonObject { ["role"] = "assistant", ["content"] = captured.DeepClone() },
            JsonNode.Parse("""{"role":"user","content":[{"type":"tool_result","tool_use_id":"call_1","status":"running","content":"Working."}]}"""))
            : new JsonArray(captured[0]!.DeepClone(), JsonNode.Parse("""{"type":"function_call_output","call_id":"call_1","output":"Found it."}"""));
        var approval = new JsonObject { ["id"] = ticket["approvalId"]!.DeepClone(), ["approved"] = true };
        request["messages"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "a", ["role"] = "assistant",
            ["metadata"] = new JsonObject { ["streaikNativeAsyncReplay"] = new JsonObject { ["model"] = model, ["dialect"] = dialect, ["items"] = replay } },
            ["parts"] = new JsonArray(new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "lookup", ["toolCallId"] = "call_1",
                ["state"] = "approval-responded", ["input"] = inputPart["input"]!.DeepClone(), ["approval"] = approval })
        });
        using var unsigned = await host.PostAsync("/api/chat", request.ToJsonString(), headers);
        Assert.Contains(unsigned.StatusCode, new[] { HttpStatusCode.BadRequest, HttpStatusCode.Forbidden, HttpStatusCode.UnprocessableEntity });
        Assert.Equal(1, rounds);
        approval["signature"] = ticket["signature"]!.DeepClone();
        using var continued = await host.PostAsync("/api/chat", request.ToJsonString(), headers);
        await GatewayTests.Success(continued);
        Assert.Equal(2, rounds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Responses_hosted_wait_replays_native_items_and_original_call_id_without_storage(bool stream)
    {
        var round = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            var body = request.Body!;
            Assert.False((bool?)body["store"]);
            Assert.Null(body["previous_response_id"]);
            var tools = body["tools"]!.AsArray();
            var clock = Assert.Single(tools, tool => (string?)tool?["name"] == "get_current_date_time")!;
            Assert.True((bool?)clock["async"]);
            var wait = Assert.Single(tools, tool => (string?)tool?["name"] == "wait_for_tasks")!;
            Assert.Null(wait["async"]);
            if (++round == 1)
                return Complete(
                    new { type = "reasoning", id = "rs_1", encrypted_content = "opaque", summary = Array.Empty<object>() },
                    new { type = "function_call", id = "fc_clock", call_id = "call_clock", name = "get_current_date_time", arguments = "{\"task_handle\":\"clock_1\"}", status = "completed", @async = true },
                    new { type = "function_call", id = "fc_wait", call_id = "call_wait", name = "wait_for_tasks", arguments = "{\"task_handles\":[\"clock_1\"]}", status = "completed" });
            Assert.Equal(2, round);
            var input = body["input"]!.AsArray();
            Assert.Equal("opaque", (string?)input[1]?["encrypted_content"]);
            Assert.True((bool?)input[2]?["async"]);
            Assert.Equal("call_clock", (string?)input[4]?["call_id"]);
            Assert.Contains("utcNow", (string?)input[4]?["output"]);
            Assert.Equal("call_wait", (string?)input[5]?["call_id"]);
            return Complete(new { type = "message", id = "msg_final", role = "assistant", status = "completed", content = new[] { new { type = "output_text", text = "Done." } } });
        }, services => services.AddStreaikHostedTools());
        var body = $$"""
            {"model":"openai/test","input":"What time is it?","stream":{{stream.ToString().ToLowerInvariant()}},"tools":[
                {"type":"date_time","name":"date_time","require_approval":"never","async":true},{"type":"wait","name":"wait"}]}
            """;
        using var response = await host.PostAsync("/v1/responses", body, ("x-openai-key", "fixture-key"));
        Assert.Contains("Done.", await GatewayTests.Success(response));
        Assert.Equal(2, round);

        HttpResponseMessage Complete(params object[] output)
        {
            var json = JsonSerializer.Serialize(new { id = $"resp_{round}", @object = "response", model = "test", status = "completed", output });
            return stream ? FixtureHost.Sse($$"""{"type":"response.completed","sequence_number":0,"response":{{json}}}""") : FixtureHost.Json(json);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Responses_async_mcp_batch_requires_both_decisions_and_waits_only_for_approved_work(bool stream)
    {
        var rounds = 0;
        var executions = 0;
        var keys = new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider();
        HttpResponseMessage Handle(FixtureHost.UpstreamRequest upstream)
        {
            var body = upstream.Body!;
            var tools = body["tools"]!.AsArray();
            var lookup = Assert.Single(tools, tool => ((string?)tool?["name"])?.StartsWith("mcp_lookup_", StringComparison.Ordinal) == true)!;
            Assert.True((bool?)lookup["async"]);
            Assert.Null(body["streaik_mcp_approvals"]);
            var round = ++rounds;
            var input = body["input"]!.AsArray();
            if (round == 1)
                return Complete(new { type = "reasoning", id = "rs_lookup", encrypted_content = "opaque", summary = Array.Empty<object>() },
                    new { type = "function_call", id = "fc_a", call_id = "call_a", name = (string?)lookup["name"], arguments = "{\"country\":\"PL\",\"task_handle\":\"a\"}", @async = true },
                    new { type = "function_call", id = "fc_b", call_id = "call_b", name = (string?)lookup["name"], arguments = "{\"country\":\"NL\",\"task_handle\":\"b\"}", @async = true },
                    new { type = "function_call", id = "fc_wait", call_id = "call_wait", name = "wait_for_tasks", arguments = "{\"task_handles\":[\"a\",\"b\"]}" });

            Assert.Equal(1, executions);
            Assert.Equal("opaque", (string?)Assert.Single(input, item => (string?)item?["type"] == "reasoning")!["encrypted_content"]);
            var calls = input.Where(item => (string?)item?["type"] == "function_call").ToArray();
            Assert.Equal(new[] { "call_a", "call_b", "call_wait" }, calls.Select(item => (string?)item?["call_id"]));
            Assert.True((bool?)calls[0]!["async"]);
            var outputs = input.Where(item => (string?)item?["type"] == "function_call_output").ToArray();
            Assert.Equal(3, outputs.Length);
            var approved = Assert.Single(outputs, item => (string?)item?["call_id"] == "call_a");
            var denied = Assert.Single(outputs, item => (string?)item?["call_id"] == "call_b");
            Assert.Contains("Warsaw", (string?)approved!["output"]);
            Assert.Contains("declined", (string?)denied!["output"]);
            Assert.Equal("call_wait", (string?)outputs[^1]!["call_id"]);
            Assert.Equal("completed", (string?)JsonNode.Parse((string)outputs[^1]!["output"]!)!["status"]);
            return Complete(new { type = "message", id = "msg_answer", role = "assistant", status = "completed",
                content = new[] { new { type = "output_text", text = "Done." } } });
        }

        void Configure(IServiceCollection services)
        {
            ConfigureMcp(services, () => Interlocked.Increment(ref executions));
            services.AddSingleton<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(keys);
        }

        await using var host = await FixtureHost.StartAsync(Handle, Configure);
        await using var replica = await FixtureHost.StartAsync(Handle, Configure);

        var request = JsonNode.Parse("""
            {"model":"openai/test","input":[{"role":"user","content":"Look up two countries"}],"tools":[
                {"type":"mcp","name":"mcp","server_label":"inventory","server_url":"https://inventory.example.test/mcp","require_approval":"always","async":true},
                {"type":"wait","name":"wait"}]}
            """)!;
        request["stream"] = stream;
        var key = ("x-openai-key", "fixture-key");
        using var paused = await host.PostAsync("/v1/responses", request.ToJsonString(), key);
        var envelope = await Read(paused);
        var proposed = envelope["output"]!.AsArray();
        Assert.Equal(2, proposed.Count);
        Assert.All(proposed, item => Assert.Equal("mcp_approval_request", (string?)item?["type"]));
        Assert.All(proposed, item => Assert.DoesNotContain("task_handle", (string?)item?["arguments"]));
        Assert.Equal(0, executions);

        request["streaik_mcp_approvals"] = envelope["metadata"]!["streaik_mcp_approvals"]!.DeepClone();
        AddDecision(proposed[0]!, true);
        using var partial = await replica.PostAsync("/v1/responses", request.ToJsonString(), key);
        Assert.Equal(HttpStatusCode.Forbidden, partial.StatusCode);
        Assert.Equal(0, executions);
        AddDecision(proposed[1]!, false);
        using var resumed = await replica.PostAsync("/v1/responses", request.ToJsonString(), key,
            (HostedToolActivity.ResponsesHeader, "1"));
        var result = await Read(resumed);
        var completed = result["output"]!.AsArray().Where(item => (string?)item?["type"] == "mcp_call").ToArray();
        Assert.Equal(2, completed.Length);
        Assert.Contains(completed, item => (string?)item?["status"] == "completed");
        Assert.Contains(completed, item => (string?)item?["status"] == "failed");
        Assert.Equal(1, executions);
        Assert.Equal(2, rounds);
        request.AsObject().Remove("streaik_mcp_approvals");
        request["streaik_mcp_history"] = result["metadata"]!["streaik_mcp_history"]!.DeepClone();
        var history = request["input"]!.AsArray();
        while (history.Count > 1) history.RemoveAt(history.Count - 1);
        foreach (var item in result["output"]!.AsArray()) history.Add(item!.DeepClone());
        history.Add(JsonNode.Parse("""{"role":"user","content":"Which city was it?"}"""));
        using var followup = await host.PostAsync("/v1/responses", request.ToJsonString(), key);
        await Read(followup);
        Assert.Equal(3, rounds);
        Assert.Equal(1, executions);

        void AddDecision(JsonNode proposal, bool approve)
        {
            request["input"]!.AsArray().Add(proposal.DeepClone());
            request["input"]!.AsArray().Add(new JsonObject { ["type"] = "mcp_approval_response", ["approval_request_id"] = proposal["id"]!.DeepClone(), ["approve"] = approve });
        }

        async Task<JsonNode> Read(HttpResponseMessage response)
        {
            var wire = await GatewayTests.Success(response);
            return stream ? GatewayTests.Part(wire, "response.completed")["response"]! : JsonNode.Parse(wire)!;
        }

        HttpResponseMessage Complete(params object[] output)
        {
            var json = JsonSerializer.Serialize(new { id = $"resp_{rounds}", @object = "response", model = "test", status = "completed", output });
            return stream ? FixtureHost.Sse($$"""{"type":"response.completed","sequence_number":0,"response":{{json}}}""") : FixtureHost.Json(json);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Api_chat_async_mcp_produces_replayable_provider_executed_activity(bool requiresApproval)
    {
        var rounds = 0;
        var executions = 0;
        await using var host = await FixtureHost.StartAsync(upstream =>
        {
            var body = upstream.Body!;
            var name = body["tools"]!.AsArray().Select(tool => (string?)tool?["name"]).Single(name => name!.StartsWith("mcp_lookup_"));
            if (++rounds == 1)
                return Complete(new { type = "function_call", id = "fc_lookup", call_id = "call_lookup", name,
                    arguments = "{\"country\":\"PL\",\"task_handle\":\"lookup\"}", @async = true },
                    new { type = "function_call", id = "fc_wait", call_id = "call_wait", name = "wait_for_tasks", arguments = "{\"task_handles\":[\"lookup\"]}" });
            var input = body["input"]!.AsArray();
            Assert.Equal(new[] { "call_lookup", "call_wait" }, input.Where(item => (string?)item?["type"] == "function_call_output")
                .Select(item => (string?)item?["call_id"]));
            Assert.Equal(1, executions);
            return Complete(new { type = "message", id = $"msg_{rounds}", role = "assistant", status = "completed",
                content = new[] { new { type = "output_text", text = "Done." } } });
        }, services =>
        {
            ConfigureMcp(services, () => Interlocked.Increment(ref executions));
            services.AddSingleton(new ToolApprovalSigner("hosted-async-test-key"));
        });

        var request = JsonNode.Parse("""
            {"id":"async","model":"openai/test","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Look it up"}]}],"tools":[
                {"name":"mcp","inputSchema":{"type":"object","mcp":{"server_label":"inventory","server_url":"https://inventory.example.test/mcp","require_approval":"always","async":true}}},
                {"name":"wait","inputSchema":{"type":"object","wait":{}}}]}
            """)!;
        var key = ("x-openai-key", "fixture-key");
        var messages = request["messages"]!.AsArray();
        if (requiresApproval)
        {
            using var paused = await host.PostAsync("/api/chat", request.ToJsonString(), key);
            var pause = await GatewayTests.Success(paused);
            var proposal = GatewayTests.Part(pause, "tool-input-available");
            var approval = GatewayTests.Part(pause, "tool-approval-request");
            Assert.Equal(0, executions);
            messages.Add(new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = new JsonArray(new JsonObject
            {
                ["type"] = "dynamic-tool", ["toolName"] = proposal["toolName"]!.DeepClone(), ["toolCallId"] = proposal["toolCallId"]!.DeepClone(),
                ["state"] = "approval-responded", ["providerExecuted"] = true, ["input"] = proposal["input"]!.DeepClone(),
                ["toolMetadata"] = proposal["toolMetadata"]!.DeepClone(), ["approval"] = new JsonObject
                { ["id"] = approval["approvalId"]!.DeepClone(), ["signature"] = approval["signature"]!.DeepClone(), ["approved"] = true }
            }) });
        }
        else
        {
            request["tools"]![0]!["inputSchema"]!["mcp"]!["require_approval"] = "never";
        }
        using var resumed = await host.PostAsync("/api/chat", request.ToJsonString(), key);
        var wire = await GatewayTests.Success(resumed);
        var start = GatewayTests.Part(wire, "tool-input-available");
        var result = GatewayTests.LastToolOutput(wire, start["toolCallId"]!.GetValue<string>());
        Assert.True((bool?)start["providerExecuted"]);
        Assert.True((bool?)result["providerExecuted"]);
        Assert.DoesNotContain("task_handle", start["input"]!.ToJsonString());
        Assert.Contains("Warsaw", result["output"]!.ToJsonString());
        Assert.NotNull(result["providerMetadata"]?["openai"]?["streaik_mcp_history"]);
        if (!requiresApproval) messages.Add(new JsonObject { ["id"] = "a", ["role"] = "assistant" });
        messages[^1]!["parts"] = new JsonArray(new JsonObject
        {
            ["type"] = "dynamic-tool", ["toolName"] = start["toolName"]!.DeepClone(), ["toolCallId"] = start["toolCallId"]!.DeepClone(),
            ["state"] = "output-available", ["providerExecuted"] = true, ["input"] = start["input"]!.DeepClone(),
            ["output"] = result["output"]!.DeepClone(), ["toolMetadata"] = start["toolMetadata"]!.DeepClone(),
            ["resultProviderMetadata"] = result["providerMetadata"]!.DeepClone()
        });
        messages.Add(JsonNode.Parse("""{"id":"u2","role":"user","parts":[{"type":"text","text":"What was the result?"}]}"""));
        using var replay = await host.PostAsync("/api/chat", request.ToJsonString(), key);
        await GatewayTests.Success(replay);
        Assert.Equal(1, executions);
        Assert.Equal(3, rounds);

        HttpResponseMessage Complete(params object[] output) => FixtureHost.Sse(JsonSerializer.Serialize(new { type = "response.completed",
            sequence_number = 0, response = new { id = $"resp_{rounds}", @object = "response", model = "test", status = "completed", output } }));
    }

    private static void ConfigureMcp(IServiceCollection services, Action dispatch)
    {
        services.AddStreaikHostedTools().AddStreaikReferences();
        services.AddSingleton(new HostedToolAccess((_, _, _, _) => ValueTask.FromResult<McpEndpointAccess?>(new()
        {
            ToolNames = new HashSet<string> { "lookup" }, AllowUnreviewedResults = true
        }), CreateMcpHandler: _ => new HostedToolTests.McpFixture(dispatch, beforeResult: token => Task.Delay(20, token),
            toolResult: """{"content":[{"type":"text","text":"Warsaw"}]}""",
            observeCall: parameters => Assert.Equal("PL", parameters.GetProperty("arguments").GetProperty("country").GetString()))));
    }

    [Fact]
    public async Task Anthropic_via_Responses_resumes_approval_without_merging_running_and_late_results()
    {
        var rounds = 0;
        var executions = 0;
        await using var host = await FixtureHost.StartAsync(upstream =>
        {
            var body = upstream.Body!;
            var tools = body["tools"]!.AsArray();
            var lookup = tools.Select(tool => (string?)tool?["name"]).Single(name => name!.StartsWith("mcp_lookup_"));
            Assert.Contains(tools, tool => (string?)tool?["type"] == "wait_20261101");
            var messages = body["messages"]!.AsArray();
            if (++rounds == 1)
                return Complete("tool_use", new { type = "tool_use", name = lookup, id = "toolu_lookup", input = new { country = "PL" } },
                    new { type = "tool_use", name = "wait", id = "toolu_wait1", input = new { } });
            if (rounds == 2)
            {
                var results = messages[^1]!["content"]!.AsArray();
                Assert.Equal(2, results.Count);
                var run = Assert.Single(results, item => (string?)item?["tool_use_id"] == "toolu_lookup");
                Assert.Equal("running", (string?)run!["status"]);
                Assert.Null(run["is_error"]);
                return Complete("tool_use", new { type = "tool_use", name = "wait", id = "toolu_wait2", input = new { } });
            }
            Assert.Equal(1, executions);
            Assert.Equal("assistant", (string?)messages[3]!["role"]);
            var lateResults = messages[4]!["content"]!.AsArray();
            Assert.Equal("toolu_wait2", (string?)lateResults[0]!["tool_use_id"]);
            Assert.Equal("toolu_lookup", (string?)lateResults[1]!["tool_use_id"]);
            Assert.Contains("Warsaw", lateResults[1]!.ToJsonString());
            return Complete("end_turn", new { type = "text", text = "Done." });
        }, services => ConfigureMcp(services, () => Interlocked.Increment(ref executions)));

        var request = JsonNode.Parse("""
            {"model":"anthropic/test","max_output_tokens":1024,"input":[{"role":"user","content":"Look up Poland"}],"tools":[
                {"type":"mcp","name":"mcp","server_label":"inventory","server_url":"https://inventory.example.test/mcp","require_approval":"always","async":true},
                {"type":"wait","name":"wait"}]}
            """)!;
        var headers = new[] { ("x-anthropic-key", "fixture-key"), ("anthropic-version", "2026-10-21") };
        using var paused = await host.PostAsync("/v1/responses", request.ToJsonString(), headers);
        var envelope = JsonNode.Parse(await GatewayTests.Success(paused))!;
        var proposal = Assert.Single(envelope["output"]!.AsArray())!;
        Assert.Equal("mcp_approval_request", (string?)proposal["type"]);
        Assert.Equal(0, executions);
        var input = request["input"]!.AsArray();
        input.Add(proposal.DeepClone());
        input.Add(new JsonObject { ["type"] = "mcp_approval_response", ["approval_request_id"] = proposal["id"]!.DeepClone(), ["approve"] = true });
        request["streaik_mcp_approvals"] = envelope["metadata"]!["streaik_mcp_approvals"]!.DeepClone();
        using var resumed = await host.PostAsync("/v1/responses", request.ToJsonString(), headers);
        var result = JsonNode.Parse(await GatewayTests.Success(resumed))!;
        Assert.Equal(3, rounds);
        Assert.Equal(1, executions);

        while (input.Count > 1) input.RemoveAt(input.Count - 1);
        request.AsObject().Remove("streaik_mcp_approvals");
        request["streaik_mcp_history"] = result["metadata"]!["streaik_mcp_history"]!.DeepClone();
        foreach (var item in result["output"]!.AsArray()) input.Add(item!.DeepClone());
        input.Add(JsonNode.Parse("""{"role":"user","content":"Remind me of the result"}"""));
        using var followup = await host.PostAsync("/v1/responses", request.ToJsonString(), headers);
        await GatewayTests.Success(followup);
        Assert.Equal(4, rounds);
        Assert.Equal(1, executions);

        HttpResponseMessage Complete(string stop, params object[] content) => FixtureHost.Json(JsonSerializer.Serialize(new
        { id = $"msg_{rounds}", type = "message", role = "assistant", model = "test", stop_reason = stop, content, usage = new { input_tokens = 2, output_tokens = 3 } }));
    }

    [Fact]
    public async Task Messages_hosted_wait_delivers_a_running_result_then_a_late_result()
    {
        var round = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            var body = request.Body!;
            var tools = body["tools"]!.AsArray();
            var clock = Assert.Single(tools, tool => (string?)tool?["name"] == "get_current_date_time")!;
            Assert.Null(clock["async"]);
            var wait = Assert.Single(tools, tool => (string?)tool?["name"] == "wait")!;
            Assert.Equal("wait_20261101", (string?)wait["type"]);
            var messages = body["messages"]!.AsArray();
            switch (++round)
            {
                case 1: return Complete("tool_use", new { type = "tool_use", id = "toolu_clock", name = "get_current_date_time", input = new { } });
                case 2:
                    var running = Assert.Single(messages[^1]!["content"]!.AsArray())!;
                    Assert.Equal("running", (string?)running["status"]);
                    Assert.Null(running["is_error"]);
                    return Complete("tool_use", new { type = "tool_use", id = "toolu_wait", name = "wait", input = new { timeout_seconds = 1 } });
                case 3:
                    Assert.Equal("assistant", (string?)messages[^2]!["role"]);
                    var results = messages[^1]!["content"]!.AsArray();
                    Assert.Equal("toolu_wait", (string?)results[0]?["tool_use_id"]);
                    Assert.Equal("A result arrived.", (string?)results[0]?["content"]);
                    Assert.Equal("toolu_clock", (string?)results[1]?["tool_use_id"]);
                    Assert.Contains("utcNow", (string?)results[1]?["content"]);
                    return Complete("end_turn", new { type = "text", text = "Done." });
                default: throw new InvalidOperationException("Unexpected continuation.");
            }
        }, services => services.AddStreaikHostedTools());
        using var response = await host.PostAsync("/v1/messages", """
            {"model":"anthropic/test","max_tokens":1024,"messages":[{"role":"user","content":"What time is it?"}],"tools":[
              {"name":"date_time","input_schema":{"type":"object","date_time":{"async":true,"require_approval":"never"}}},
              {"name":"wait","input_schema":{"type":"object","wait":{}}}]}
            """, ("x-anthropic-key", "fixture-key"), ("anthropic-version", "2026-10-21"));
        Assert.Contains("Done.", await GatewayTests.Success(response));
        Assert.Equal(3, round);

        HttpResponseMessage Complete(string stop, params object[] content) => FixtureHost.Json(JsonSerializer.Serialize(new
        { id = $"msg_{round}", type = "message", role = "assistant", model = "test", stop_reason = stop, content, usage = new { input_tokens = 2, output_tokens = 3 } }));
    }
}
