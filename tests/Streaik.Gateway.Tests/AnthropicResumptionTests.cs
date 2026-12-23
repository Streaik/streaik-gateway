using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class AnthropicResumptionTests
{
    private const string Betas = "resumption-2026-10-08,thinking-token-count-2026-05-13";
    private static readonly (string, string)[] Headers = [("X-Anthropic-Key", "fixture"), GatewayTests.AnthropicVersion, ("anthropic-beta", Betas)];

    [Theory]
    [InlineData("/v1/messages")]
    [InlineData("/api/chat")]
    public async Task Resumption_passes_through_independent_requests_with_complete_blocks_only(string route)
    {
        const string signed = """{"type":"thinking","thinking":"","signature":"opaque"}""";
        const string redacted = """{"type":"redacted_thinking","data":"redacted-data"}""";
        var compatibility = route == "/api/chat";
        var request = compatibility ? JsonNode.Parse("""
            {"model":"anthropic/fixture","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}],
             "providerMetadata":{"anthropic":{"max_tokens":24,"resumption":{"type":"enabled"}}}}
            """)! : GatewayTests.Request(route, "anthropic/fixture", true);
        var options = compatibility ? request["providerMetadata"]!["anthropic"]! : request;
        options["resumption"] = new JsonObject { ["type"] = "enabled" };
        await using (var first = await FixtureHost.StartAsync(upstream =>
        {
            Assert.Equal(Betas, upstream.Headers["anthropic-beta"]);
            Assert.Null(upstream.Body!["resumption"]!["token"]);
            return FixtureHost.Sse(FixtureHost.MessageStart,
                $$"""{"type":"content_block_start","index":0,"content_block":{{signed}} }""",
                """{"type":"content_block_stop","index":0}""",
                $$"""{"type":"content_block_start","index":1,"content_block":{{redacted}} }""",
                """{"type":"content_block_delta","index":1,"delta":{"type":"thinking_delta","thinking":"","estimated_tokens":150}}""",
                """{"type":"content_block_stop","index":1}""",
                """{"type":"content_block_start","index":2,"content_block":{"type":"text","text":""}}""",
                """{"type":"content_block_delta","index":2,"replayed":false,"delta":{"type":"text_delta","text":"partial"}}""",
                """{"type":"content_block_stop","index":2,"incomplete":true}""",
                """{"type":"message_delta","delta":{"stop_reason":"max_tokens","container":{"id":"box"},"stop_details":{"type":"max_tokens","resumption":{"type":"available","token":"next"}}},"usage":{"output_tokens":2}}""",
                FixtureHost.MessageStop);
        }))
        {
            using var paused = await first.PostAsync(route, request.ToJsonString(), Headers);
            var wire = await GatewayTests.Success(paused);
            Assert.Contains("next", wire);
            Assert.Contains(compatibility ? "estimatedThinkingTokens" : "estimated_tokens", wire);
            Assert.Contains("incomplete", wire);
            Assert.Single(first.Requests);
        }

        options["resumption"]!["token"] = "next";
        options["container"] = "box";
        var complete = new JsonArray(JsonNode.Parse(signed), JsonNode.Parse(redacted));
        var assistant = compatibility ? JsonNode.Parse("""
            {"id":"anthropic-resumption","role":"assistant","parts":[{"type":"reasoning","text":"","providerMetadata":{"anthropic":{}}}]}
            """)! : new JsonObject { ["role"] = "assistant" };
        if (compatibility) assistant["parts"]![0]!["providerMetadata"]!["anthropic"]!["resumptionContent"] = complete;
        else assistant["content"] = complete;
        request["messages"]!.AsArray().Add(assistant);
        await using var second = await FixtureHost.StartAsync(_ =>
        {
            return FixtureHost.Sse(FixtureHost.MessageStart,
                """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
                """{"type":"content_block_delta","index":0,"replayed":true,"delta":{"type":"text_delta","text":"partial"}}""",
                """{"type":"content_block_stop","index":0}""",
                """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}""", FixtureHost.MessageStop);
        });
        using var resumed = await second.PostAsync(route, request.ToJsonString(), Headers);
        var sent = Assert.Single(second.Requests);
        Assert.Equal("next", (string?)sent.Body!["resumption"]!["token"]);
        Assert.Equal("box", (string?)sent.Body!["container"]);
        var observed = sent.Body["messages"]!.AsArray().Last()!["content"]!;
        Assert.True(JsonNode.DeepEquals(complete, observed), observed.ToJsonString());
        var final = await GatewayTests.Success(resumed);
        Assert.Contains("replayed", final);
        Assert.DoesNotContain("\"type\":\"error\"", final);
    }
}
