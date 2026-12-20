using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Vercel.Security;

namespace Streaik.Gateway.Tests;

public sealed class MemoryToolTests
{
    private const string Route = "/api/chat";
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jvWkAAAAASUVORK5CYII=";

    [Theory]
    [InlineData("anthropic", "image")]
    [InlineData("anthropic", "failed")]
    [InlineData("anthropic", "denied")]
    [InlineData("openai", "image")]
    public async Task Api_chat_preserves_the_approved_memory_result(string provider, string outcome)
    {
        var anthropic = provider == "anthropic";
        var name = anthropic ? "memory" : "local_memory_view";
        var key = anthropic ? ("X-Anthropic-Key", "fixture-key") : ("X-OpenAI-Key", "fixture-key");
        var request = GatewayTests.Request(Route, $"{provider}/test", true);
        if (anthropic) request["providerMetadata"] = JsonNode.Parse("""{"anthropic":{"tools":[{"type":"memory_20250818","name":"memory"}]}}""");
        else request["tools"] = JsonNode.Parse("""[{"name":"local_memory_view","inputSchema":{"type":"object"}}]""");
        var count = 0;
        await using var host = await FixtureHost.StartAsync(upstream => Interlocked.Increment(ref count) != 1 ? FixtureHost.Reply(upstream)
            : anthropic ? FixtureHost.Sse(FixtureHost.MessageStart,
                """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"memory_1","name":"memory","input":{}}}""",
                """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"command\":\"view\",\"path\":\"/memories/pixel.png\"}"}}""",
                """{"type":"content_block_stop","index":0}""", FixtureHost.MessageDelta, FixtureHost.MessageStop)
            : FixtureHost.Sse("""{"type":"response.completed","response":{"id":"resp_memory","model":"native","status":"completed","created_at":1700000000,"output":[{"type":"function_call","id":"fc_memory","call_id":"memory_1","name":"local_memory_view","arguments":"{\"path\":\"/memories/pixel.png\"}"}]}}"""),
            services => services.AddSingleton(new ToolApprovalSigner("memory-integration-test-signer")));
        using var first = await host.PostAsync(Route, request.ToJsonString(), key, GatewayTests.AnthropicVersion);
        var stream = await GatewayTests.Success(first);
        var call = GatewayTests.Part(stream, "tool-input-available");
        var approval = GatewayTests.Part(stream, "tool-approval-request");
        Assert.Equal(name, (string?)call["toolName"]);
        Assert.Equal("memory_1", (string?)approval["toolCallId"]);
        if (anthropic)
        {
            var definition = Assert.Single(host.Requests.First().Body!["tools"]!.AsArray());
            Assert.Equal("memory_20250818", (string?)definition!["type"]);
            Assert.Null(definition["input_schema"]);
        }
        var decision = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = outcome != "denied",
            ["signature"] = approval["signature"]!.DeepClone() };
        var result = new JsonObject { ["type"] = "dynamic-tool", ["toolCallId"] = "memory_1", ["toolName"] = name,
            ["input"] = call["input"]!.DeepClone(), ["providerExecuted"] = false, ["approval"] = decision,
            ["state"] = outcome switch { "denied" => "approval-responded", "failed" => "output-error", _ => "output-available" } };
        if (outcome == "failed") result["errorText"] = "The memory file does not exist.";
        else result["output"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = Png }) };
        request["messages"]!.AsArray().Add(new JsonObject { ["role"] = "assistant", ["id"] = "reply", ["parts"] = new JsonArray(result) });
        using var resumed = await host.PostAsync(Route, request.ToJsonString(), key, GatewayTests.AnthropicVersion);
        await GatewayTests.Success(resumed);
        Assert.Equal(2, host.Requests.Count);
        var wire = host.Requests.Last().Body!;
        if (anthropic)
        {
            var saved = Assert.Single(wire["messages"]!.AsArray().SelectMany(message => message!["content"]!.AsArray()),
                block => (string?)block?["type"] == "tool_result")!;
            Assert.Equal("memory_1", (string?)saved["tool_use_id"]);
            Assert.Equal(outcome != "image", (bool?)saved["is_error"] ?? false);
            if (outcome == "image")
            {
                var block = Assert.Single(saved["content"]!.AsArray())!;
                Assert.Equal("image", (string?)block["type"]);
                Assert.Equal("image/png", (string?)block["source"]?["media_type"]);
                Assert.Equal(Png, (string?)block["source"]?["data"]);
            }
            else Assert.Contains(outcome == "failed" ? "does not exist" : "declined", (string?)saved["content"]);
        }
        else
        {
            var saved = Assert.Single(wire["input"]!.AsArray(), item => (string?)item?["type"] == "function_call_output")!;
            Assert.Equal("memory_1", (string?)saved["call_id"]);
            var block = Assert.Single(saved["output"]!.AsArray())!;
            Assert.Equal("input_image", (string?)block["type"]);
            Assert.Equal($"data:image/png;base64,{Png}", (string?)block["image_url"]);
        }
    }

    [Fact]
    public async Task Native_messages_forwards_image_tool_results_without_reencoding_them_as_text()
    {
        await using var host = await FixtureHost.StartAsync();
        const string input = $$$"""
            {"model":"anthropic/test","stream":true,"max_tokens":256,"tools":[{"type":"memory_20250818","name":"memory"}],"messages":[
              {"role":"user","content":"Read memory."},
              {"role":"assistant","content":[{"type":"tool_use","id":"memory_1","name":"memory","input":{"command":"view","path":"/memories/pixel.png"}}]},
              {"role":"user","content":[{"type":"tool_result","tool_use_id":"memory_1","content":[{"type":"image","source":{"type":"base64","media_type":"image/png","data":"{{{Png}}}"}}]}]}]}
            """;
        using var response = await host.PostAsync("/v1/messages", input, ("X-Anthropic-Key", "fixture-key"), GatewayTests.AnthropicVersion);
        await GatewayTests.Success(response);
        var body = Assert.Single(host.Requests).Body!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(input)!["messages"]![2]!["content"], body["messages"]![2]!["content"]));
    }
}
