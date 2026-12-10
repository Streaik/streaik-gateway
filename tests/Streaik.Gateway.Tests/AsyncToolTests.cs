using System.Text.Json;
using System.Text.Json.Nodes;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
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
